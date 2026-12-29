using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System.Collections.ObjectModel;
using TrailMateCenter.Localization;
using TrailMateCenter.Models;
using TrailMateCenter.Services;
using TrailMateCenter.StateMachine;
using TrailMateCenter.Storage;
using TrailMateCenter.Transport;

namespace TrailMateCenter.ViewModels;

public sealed class AvailablePorts(ISerialPortEnumerator source, Func<string, bool> occupied) : ISerialPortEnumerator
{
    public async Task<IReadOnlyList<SerialPortInfo>> GetPortsAsync(CancellationToken token) =>
        (await source.GetPortsAsync(token)).Where(p => !occupied(p.PortName)).ToArray();
}

public sealed partial class DeviceFleetViewModel : ObservableObject, IAsyncDisposable
{
    private readonly ISerialPortEnumerator _ports;
    private readonly Func<string, bool> _blocked;
    private readonly Func<string, DeviceEndpoint> _create;
    private readonly HashSet<string> _reserved = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _opening;
    private HostLinkWorkspace? _workspace;
    private DeviceSlot? _sharedDevice;
    internal int WorkspacePort { get; init; } = 48736;
    internal HostLinkWorkspace Workspace => _workspace ??= new HostLinkWorkspace(WorkspacePort);

    partial void OnSelectedChanging(DeviceSlot? value)
    {
        if (_sharedDevice != null && _sharedDevice != value) StopSharing();
    }

    internal Uri OpenPage(string tool, string language, WorkspaceProtocol? protocol)
    {
        StopSharing();
        return protocol == null ? new Uri(Workspace.Origin, $"{tool}/?lang={language}")
            : Workspace.Share(tool, language, protocol);
    }

    internal Uri ShareSelected(DeviceSlot slot, string tool, string language, ManagementSession? consent)
    {
        if (slot != Selected || !Devices.Contains(slot) || consent == null || slot.Session != consent ||
            !slot.Connected || consent.Lifetime.IsCancellationRequested)
            throw new InvalidOperationException("Device selection changed");
        var uri = OpenPage(tool, language, slot.CreateProtocol(tool, consent));
        _sharedDevice = slot;
        return uri;
    }

    public void StopSharing()
    {
        _workspace?.Revoke();
        _sharedDevice = null;
    }

    public void CloseWorkspace()
    {
        StopSharing();
        _workspace?.Dispose();
        _workspace = null;
    }
    public ObservableCollection<DeviceSlot> Devices { get; } = new();
    public event Action? ReservationsChanged;
    [ObservableProperty] private IReadOnlyList<SerialPortInfo> _available = [];
    [ObservableProperty] private SerialPortInfo? _port;
    [ObservableProperty] private DeviceSlot? _selected;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private bool _busy;

    public DeviceFleetViewModel(ISerialPortEnumerator ports, Func<string, bool> blocked,
        Func<string, DeviceEndpoint>? create = null)
    {
        _ports = ports;
        _blocked = blocked;
        _create = create ?? (port => new DeviceEndpoint(port, Path.Combine(
            Path.GetDirectoryName(SqliteStore.GetDefaultPath())!, "devices")));
    }

    public bool Occupied(string port) => _reserved.Contains(port);

    [RelayCommand]
    private async Task RefreshAsync()
    {
        try
        {
            Port = null;
            Available = (await _ports.GetPortsAsync(_lifetime.Token))
                .Where(p => !_blocked(p.PortName) && !Occupied(p.PortName)).ToArray();
            Notice = LocalizationService.Instance.Format("Tools.FleetAvailable", Available.Count);
        }
        catch (Exception e) { Notice = e.Message; }
    }

    [RelayCommand]
    private Task AddAsync() => _opening = OpenAsync();

    private async Task OpenAsync()
    {
        if (Busy || Port is not { } selected || _lifetime.IsCancellationRequested) return;
        var port = selected.PortName;
        if (_blocked(port) || !_reserved.Add(port))
        {
            Notice = LocalizationService.Instance.GetString("Tools.FleetBusy");
            return;
        }
        Busy = true;
        ReservationsChanged?.Invoke();
        Notice = port + " …";
        DeviceEndpoint? device = null;
        bool added = false;
        try
        {
            var token = _lifetime.Token;
            if (!(await _ports.GetPortsAsync(token)).Contains(selected) || _blocked(port))
                throw new InvalidOperationException(LocalizationService.Instance.GetString("Tools.FleetBusy"));
            device = _create(port);
            await device.OpenAsync(token);
            token.ThrowIfCancellationRequested();
            if (device.Client.ConnectionState != ConnectionState.Ready) throw new IOException("USB disconnected");
            var slot = new DeviceSlot(device, this);
            Devices.Add(slot);
            Selected = slot;
            added = true;
            Available = Available.Where(x => x.PortName != port).ToArray();
            Port = null;
            Notice = device.Warning ?? "";
        }
        catch (Exception ex) { Notice = ex.Message; }
        finally
        {
            if (!added)
            {
                try { if (device != null) await device.DisposeAsync(); }
                catch (Exception ex) { Notice = ex.Message; }
                _reserved.Remove(port);
                ReservationsChanged?.Invoke();
            }
            Busy = false;
        }
    }

    [RelayCommand]
    private async Task RemoveAsync()
    {
        if (Busy || Selected is not { } slot) return;
        Busy = true;
        try
        {
            await slot.DisposeAsync();
            Devices.Remove(slot);
            Selected = Devices.FirstOrDefault();
            _reserved.Remove(slot.Port);
            ReservationsChanged?.Invoke();
            await RefreshAsync();
        }
        catch (Exception e) { Notice = e.Message; }
        finally { Busy = false; }
    }

    public async ValueTask DisposeAsync()
    {
        CloseWorkspace();
        _lifetime.Cancel();
        if (_opening != null) await _opening;
        await Task.WhenAll(Devices.Select(d => d.DisposeAsync().AsTask()));
        Devices.Clear();
        _reserved.Clear();
        Selected = null;
    }
}

public sealed partial class DeviceSlot : ObservableObject, IAsyncDisposable
{
    private readonly DeviceEndpoint _device;
    private bool _closed;
    public string Port => _device.Port;
    public string Identity { get; }
    public string Model { get; }
    public MapViewModel Map { get; } = new();
    public ObservableCollection<string> Messages { get; } = new();
    public ObservableCollection<NodeInfoUpdate> Nodes { get; } = new();
    public NativeSettingsViewModel? Settings { get; }
    public ManagedChatViewModel? Chat { get; }
    public OutdoorViewModel? Outdoor { get; }
    public GeocacheViewModel? Caches { get; }
    public ManagementSession? Session => _device.Client.Management;
    [ObservableProperty] private int _page;
    [ObservableProperty] private string _radio = "";
    [ObservableProperty] private string _gps = "";
    [ObservableProperty] private string _link = "";
    [ObservableProperty] private string _warning = "";
    [ObservableProperty] private bool _connected = true;

    internal DeviceFleetViewModel Fleet { get; }

    internal WorkspaceProtocol CreateProtocol(string tool, ManagementSession session) =>
        new(tool, session, _device.Client.DeviceInfo ?? throw new InvalidOperationException("Disconnected"));

    public DeviceSlot(DeviceEndpoint device, DeviceFleetViewModel fleet)
    {
        Fleet = fleet;
        _device = device;
        var client = device.Client;
        Model = $"{client.DeviceInfo?.Model} · {client.DeviceInfo?.FirmwareVersion}";
        Identity = device.HistoryKey == null ? LocalizationService.Instance.GetString("Tools.FleetTransient") :
            $"{device.Author!.Fingerprint[..16]} · {device.HistoryKey[..12]}";
        Warning = device.Warning ?? "";
        Link = client.ConnectionState.ToString();
        if (device.Capabilities is { } caps && Session is { } session)
        {
            if (caps.Operations.Contains(17)) Settings = new(session);
            if (caps.Operations.Contains(112)) Chat = new(session);
            if (caps.Operations.Contains(80) || caps.Operations.Contains(85))
                Outdoor = new(session, (name, segments) => { Map.ShowDeviceTrack(name, segments); Page = 0; }, Map);
            if (caps.Operations.Contains(64)) Caches = new(session, cache =>
            {
                var lat = cache.LatitudeE7!.Value / 1e7;
                var lon = cache.LongitudeE7!.Value / 1e7;
                Map.AddWaypoint(null, lat, lon, cache.Name);
                Map.FocusOn(lat, lon, 15);
                Page = 0;
            }, Map);
        }

        device.StorageError += error => Post(() => Warning = error);
        client.ConnectionStateChanged += (_, change) => Post(() =>
        {
            Link = change.NewState.ToString();
            Connected = change.NewState == ConnectionState.Ready;
        });
        client.StatusUpdated += (_, status) => Post(() => UpdateRadio(status));
        client.GpsUpdated += (_, gps) => Post(() => UpdateGps(gps));
        device.Live.MessageAdded += (_, message) => Post(() => AddMessage(message));
        device.Live.NodeInfoUpdated += (_, node) => Post(() => AddNode(node));
        device.Live.PositionUpdated += (_, point) => Post(() => AddPosition(point));
        if (client.Status != null) UpdateRadio(client.Status);
        foreach (var item in device.PriorMessages.Concat(device.Live.SnapshotMessages()).TakeLast(500)) AddMessage(item);
        foreach (var node in device.PriorNodes.Concat(device.Live.SnapshotNodeInfos())) AddNode(node);
        foreach (var point in device.PriorPositions.Concat(device.Live.SnapshotPositions()).TakeLast(1000)) AddPosition(point);
        if (device.Live.SnapshotEvents().OfType<GpsEvent>().LastOrDefault() is { } fix) UpdateGps(fix);
    }

    private void Post(Action action) => Dispatcher.UIThread.Post(() => { if (!_closed) action(); });
    private readonly HashSet<Guid> _visible = [];
    private readonly Queue<Guid> _order = new();

    private void AddMessage(MessageEntry message)
    {
        if (!_visible.Add(message.Id)) return;
        _order.Enqueue(message.Id);
        Messages.Insert(0, $"{message.Timestamp.ToLocalTime():MM-dd HH:mm:ss} · {message.From} → {message.To} · CH {message.ChannelId} · {message.Text}");
        if (Messages.Count <= 500) return;
        Messages.RemoveAt(Messages.Count - 1);
        _visible.Remove(_order.Dequeue());
    }

    private void AddNode(NodeInfoUpdate node)
    {
        var previous = Nodes.FirstOrDefault(n => n.NodeId == node.NodeId);
        if (previous != null) Nodes.Remove(previous);
        Nodes.Insert(0, node);
        if (node.Latitude is double lat && node.Longitude is double lon) Map.AddPoint(node.NodeId, lat, lon);
    }

    private void AddPosition(PositionUpdate point) => Map.AddPoint(point.SourceId, point.Latitude, point.Longitude);

    private void UpdateRadio(StatusInfo status) =>
        Radio = $"{status.MeshProtocol} · CH {status.Channel} · {status.BatteryPercent}% · {status.ChannelUtil}%";

    private void UpdateGps(GpsEvent fix)
    {
        Gps = $"GPS · {fix.Satellites} · {fix.Latitude:F6} {fix.Longitude:F6}";
        if (fix.HasFix && fix.Latitude is double lat && fix.Longitude is double lon)
        {
            Map.AddPoint(null, lat, lon);
            Map.FocusOn(lat, lon);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_closed) return;
        _closed = true;
        Connected = false;
        await _device.DisposeAsync();
    }
}
