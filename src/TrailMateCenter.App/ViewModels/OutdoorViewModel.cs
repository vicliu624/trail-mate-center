using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class OutdoorViewModel(ManagementSession session, Action<string, IReadOnlyList<TrackPoint[]>> show,
    MapViewModel? deviceMap = null)
    : ObservableObject
{
    private readonly DeviceTracks _tracks = new(session);
    private readonly RouteInstaller _installer = new(session, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrailMateCenter", "route-installs"));
    private static LocalizationService Loc => LocalizationService.Instance;
    private CancellationTokenSource? _operation;
    private byte[]? _original;
    private byte[]? _candidate;
    private IReadOnlyList<TrackPoint[]>? _parts;
    [ObservableProperty] private IReadOnlyList<DeviceTrack> _catalog = [];
    [ObservableProperty] private DeviceTrack? _selected;
    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private double _percent;
    [ObservableProperty] private bool _canDownload;
    [ObservableProperty] private bool _canSave;
    [ObservableProperty] private bool _canMap;
    [ObservableProperty] private bool _releasePending;
    [ObservableProperty] private string _candidateName = "";
    [ObservableProperty] private bool _hasCandidate;
    [ObservableProperty] private bool _confirmDiscard;
    [ObservableProperty] private bool _confirmInstall;

    partial void OnSelectedChanged(DeviceTrack? value)
    {
        _original = null;
        _parts = null;
        CanMap = CanSave = false;
        CanDownload = value?.CanRead == true;
        if (value != null && !CanDownload) Status = Loc.GetString("Tools.UnavailableTrack");
    }

    public async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (Busy) return;
        Busy = true;
        Percent = 0;
        Status = "…";
        using var current = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime);
        _operation = current;
        try { await work(current.Token); }
        catch (OperationCanceledException) { Status = Loc.GetString("Tools.TransferStopped"); }
        catch (Exception ex) { Status = ex.Message; }
        finally
        {
            _operation = null;
            ReleasePending = _tracks.ReleasePending;
            Busy = false;
        }
    }

    private IProgress<TransferProgress> ProgressFor(CancellationToken token) =>
        new Progress<TransferProgress>(p =>
        {
            if (_operation?.Token != token) return;
            Percent = 100.0 * p.Offset / p.Total;
            Status = Loc.Format("Tools.TransferProgress", Loc.GetString("Tools.Phase" + p.Operation), p.Offset, p.Total);
        });

    [RelayCommand]
    private void Cancel() => _operation?.Cancel();

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(async token =>
    {
        Selected = null;
        Catalog = [];
        Catalog = await _tracks.ListAsync(token);
        Status = Loc.Format("Tools.RecordCount", Catalog.Count);
        Selected = Catalog.FirstOrDefault(x => x.CanRead);
    });

    [RelayCommand]
    private Task DownloadAsync() => RunAsync(async token =>
    {
        var entry = Selected ?? throw new InvalidOperationException();
        var raw = await _tracks.DownloadAsync(entry, ProgressFor(token), token);
        token.ThrowIfCancellationRequested();
        _original = raw;
        CanSave = true;
        _parts = null;
        CanMap = false;
        Percent = 100;
        _parts = await Task.Run(() => TrackGeometry.Read(raw, entry.Format), token);
        CanMap = _parts.Count <= 32;
        Status = Loc.Format("Tools.TrackLoaded", entry.Name, _parts.Sum(x => x.Length), _parts.Count);
    });

    [RelayCommand]
    private Task ReleaseAsync() => RunAsync(async token =>
    {
        await _tracks.ReleaseAsync(token);
        Status = Loc.GetString("Tools.Released");
    });

    [RelayCommand]
    private void ShowTrack()
    {
        if (Selected != null && _parts != null && CanMap) show(Selected.Name, _parts);
    }

    public async Task WriteOriginalAsync(Stream output, CancellationToken token)
    {
        if (_original == null) throw new InvalidOperationException();
        output.SetLength(0);
        await output.WriteAsync(_original, token);
        await output.FlushAsync(token);
        Status = Loc.GetString("Tools.RecordSaved");
    }

    public async Task SelectRouteAsync(string name, Stream input, CancellationToken token)
    {
        ConfirmInstall = HasCandidate = false;
        _candidate = null;
        CandidateName = "";
        var bytes = new byte[DeviceTracks.MaxBytes + 1];
        int length = await input.ReadAtLeastAsync(bytes, bytes.Length, false, token);
        var data = bytes[..length];
        var parts = await Task.Run(() => TrackGeometry.Read(data, 0), token);
        _candidate = data;
        HasCandidate = true;
        CandidateName = Loc.Format("Tools.TrackLoaded", name, parts.Sum(x => x.Length), parts.Count);
        Status = Loc.GetString("Tools.ReviewRoute");
    }

    private void Display(RouteCheckpoint? checkpoint) =>
        Status = checkpoint == null ? Loc.GetString("Tools.NoCheckpoint") :
            Loc.GetString("Tools.Route" + checkpoint.State) + "  " + checkpoint.DevicePath;

    [RelayCommand]
    private Task InstallAsync() => RunAsync(async token =>
    {
        if (_candidate == null || !ConfirmInstall) return;
        ConfirmInstall = false;
        try { Display(await _installer.InstallAsync(_candidate, ProgressFor(token), token)); }
        catch (Exception ex) { Status = Loc.Format("Tools.InstallCheck", ex.Message); }
    });

    [RelayCommand]
    private Task CheckAsync() => RunAsync(async token => Display(await _installer.CheckAsync(token)));

    [RelayCommand]
    private Task DiscardAsync() => RunAsync(async token =>
    {
        if (!ConfirmDiscard) return;
        ConfirmDiscard = false;
        await _installer.DiscardAsync(token);
        Status = Loc.GetString("Tools.RouteDiscarded");
    });
}
