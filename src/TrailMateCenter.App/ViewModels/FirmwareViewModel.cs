using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;
using TrailMateCenter.StateMachine;
using TrailMateCenter.Transport;

namespace TrailMateCenter.ViewModels;

public sealed partial class FirmwareViewModel : ObservableObject
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    { Timeout = TimeSpan.FromSeconds(60) };
    private static LocalizationService Loc => LocalizationService.Instance;
    private readonly HostLinkClient _client;
    private readonly ISerialPortEnumerator _ports;
    private readonly FirmwareCatalog _catalog;
    private readonly FirmwareFlasher _flasher;
    private byte[]? _image;
    private RomDevice? _reviewed;
    private string? _applicationMac;
    private ManagementSession? _boundSession;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _reserved;
    [ObservableProperty] private bool _writing;
    [ObservableProperty] private bool _verified;
    [ObservableProperty] private bool _inspected;
    [ObservableProperty] private bool _bootConsent;
    [ObservableProperty] private bool _flashConsent;
    [ObservableProperty] private string _confirmation = "";
    [ObservableProperty] private string _expected = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _current = "";
    public string ReleaseInfo => Selected is { } value ? $"{value.Length:N0} B · SHA-256 {value.Sha256}" : "";
    [ObservableProperty] private string _rom = "";
    [ObservableProperty] private int _progress;
    [ObservableProperty] private FirmwareAsset? _selected;
    [ObservableProperty] private SerialPortInfo? _port;
    [ObservableProperty] private IReadOnlyList<FirmwareAsset> _assets = [];
    [ObservableProperty] private IReadOnlyList<SerialPortInfo> _availablePorts = [];

    public FirmwareViewModel(HostLinkClient client, ISerialPortEnumerator ports, FirmwareCatalog? catalog = null,
        FirmwareFlasher? flasher = null)
    {
        _client = client;
        _ports = ports;
        _catalog = catalog ?? new FirmwareCatalog(Http);
        _flasher = flasher ?? new FirmwareFlasher();
        UpdateDevice();
    }

    public void UpdateDevice()
    {
        _boundSession = _client.ApplicationPort != null ? _client.Management : null;
        BootConsent = false;
        Current = _client.ConnectionState == ConnectionState.Ready && _client.DeviceInfo is { } info
            ? $"{_client.ApplicationPort} · {info.Model} · {info.FirmwareVersion}" : "—";
        if (_client.ConnectionState == ConnectionState.Ready) ResetReview();
    }

    private void ResetReview()
    {
        Inspected = FlashConsent = false;
        Expected = Confirmation = Rom = "";
        _reviewed = null;
    }

    partial void OnSelectedChanged(FirmwareAsset? value)
    {
        _image = null;
        Progress = 0;
        Verified = BootConsent = false;
        OnPropertyChanged(nameof(ReleaseInfo));
        ResetReview();
    }

    partial void OnPortChanged(SerialPortInfo? value) => ResetReview();

    private async Task Run(Func<Task> action)
    {
        if (Busy) return;
        Busy = true;
        Status = "…";
        try { await action(); }
        catch (Exception ex) { Status = ex.Message; }
        finally { Busy = false; }
    }

    [RelayCommand(IncludeCancelCommand = true)]
    private Task CheckAsync(CancellationToken token) => Run(async () =>
    {
        Selected = null;
        Assets = [];
        Assets = await _catalog.LatestAsync(token);
        Status = Loc.Format("Tools.FwLatest", Assets[0].Tag, Assets.Count);
    });

    [RelayCommand(IncludeCancelCommand = true)]
    private Task DownloadAsync(CancellationToken token) => Run(async () =>
    {
        var asset = Selected ?? throw new InvalidOperationException(Loc.GetString("Tools.FwSelect"));
        Verified = false;
        _image = null;
        ResetReview();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        var data = await _catalog.DownloadAsync(asset, new Progress<int>(n => Progress = n), timeout.Token);
        if (asset != Selected) return;
        _image = data;
        Verified = true;
        Progress = 100;
        Status = Loc.GetString("Tools.FwVerified");
    });

    private static string? UsbMac(SerialPortInfo? port)
    {
        var serial = port?.PnpDeviceId?.Split('\\').Last().Replace(":", "").Replace("-", "");
        return serial?.Length == 12 && serial.All(Uri.IsHexDigit) ? serial.ToUpperInvariant() : null;
    }

    [RelayCommand]
    private Task EnterAsync() => Run(async () =>
    {
        if (!Verified || !BootConsent || _boundSession == null || _client.ApplicationPort == null)
            throw new InvalidOperationException(Loc.GetString("Tools.FwBootHelp"));
        var session = _boundSession;
        var applicationPort = _client.ApplicationPort;
        BootConsent = false;
        ResetReview();
        await _flasher.CheckToolAsync();
        var ports = await _ports.GetPortsAsync(default);
        if (session != _client.Management || session.Lifetime.IsCancellationRequested)
            throw new InvalidOperationException(Loc.GetString("Tools.FwBootHelp"));
        _applicationMac = UsbMac(ports.SingleOrDefault(p => p.PortName == applicationPort));
        Reserved = true;
        try
        {
            await FirmwareFlasher.EnterRomAsync(session, true);
            await _client.DisconnectAsync(default);
        }
        catch
        {
            if (_client.ConnectionState == ConnectionState.Ready) Reserved = false;
            throw;
        }
        Port = null;
        AvailablePorts = [];
        Status = Loc.GetString("Tools.FwEntered");
    });

    private void RequireDisconnected()
    {
        if (_client.ConnectionState != ConnectionState.Disconnected)
            throw new InvalidOperationException(Loc.GetString("Tools.FwDisconnect"));
    }

    [RelayCommand]
    private Task RefreshAsync() => Run(async () =>
    {
        RequireDisconnected();
        Reserved = true;
        Port = null;
        AvailablePorts = await _ports.GetPortsAsync(default);
        Status = Loc.GetString("Tools.FwChoosePort");
    });

    private async Task<SerialPortInfo> ConfirmPort()
    {
        RequireDisconnected();
        var selected = Port ?? throw new InvalidOperationException(Loc.GetString("Tools.FwChoosePort"));
        var match = (await _ports.GetPortsAsync(default)).SingleOrDefault(p => p.PortName == selected.PortName);
        if (match == null || match.PnpDeviceId != selected.PnpDeviceId)
            throw new InvalidOperationException(Loc.GetString("Tools.FwPortChanged"));
        return match;
    }

    [RelayCommand]
    private Task InspectAsync() => Run(async () =>
    {
        ResetReview();
        if (Selected == null || !Verified || !Reserved) throw new InvalidOperationException(Loc.GetString("Tools.FwSelect"));
        var device = await _flasher.InspectAsync(Selected, await ConfirmPort());
        if (_applicationMac != null && device.Mac.Replace(":", "") != _applicationMac)
            throw new InvalidOperationException(Loc.GetString("Tools.FwPortChanged"));
        _reviewed = device;
        Rom = device.Label;
        Expected = $"{Selected.Target} {device.Mac}";
        Inspected = true;
        Status = Loc.GetString("Tools.FwReview");
    });

    [RelayCommand]
    private Task FlashAsync() => Run(async () =>
    {
        if (!Reserved || !FlashConsent || !Inspected || _reviewed == null || _image == null ||
            Selected == null || Confirmation != Expected)
            throw new InvalidOperationException(Loc.GetString("Tools.FwReview"));
        var port = await ConfirmPort();
        Writing = true;
        Status = Loc.GetString("Tools.FwWriting");
        try
        {
            await _flasher.FlashAsync(Selected, _image, port, _reviewed, Confirmation);
            Status = Loc.GetString("Tools.FwComplete");
            Release();
        }
        finally { Writing = false; ResetReview(); }
    });

    [RelayCommand]
    private void Release()
    {
        ResetReview();
        Reserved = false;
        Port = null;
        AvailablePorts = [];
        _applicationMac = null;
    }
}
