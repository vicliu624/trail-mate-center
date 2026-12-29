using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Localization;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class DeviceLibraryViewModel(ManagementSession session) : ObservableObject
{
    private readonly DeviceLibrary _library = new(session);
    private IReadOnlyList<RadioPeer> _all = [];
    private int? _total;
    private CancellationTokenSource? _current;
    private static LocalizationService Loc => LocalizationService.Instance;

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private bool _contactsOnly;
    [ObservableProperty] private bool _located;
    [ObservableProperty] private bool _more;
    [ObservableProperty] private string _search = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _metrics = "";
    [ObservableProperty] private IReadOnlyList<RadioPeer> _peers = [];
    [ObservableProperty] private IReadOnlyList<RadioThread> _threads = [];
    [ObservableProperty] private IReadOnlyList<RadioMessage> _messages = [];
    [ObservableProperty] private RadioPeer? _peer;
    [ObservableProperty] private RadioThread? _thread;
    [ObservableProperty] private IReadOnlyList<TeamRecord> _teamRecords = [];
    [ObservableProperty] private TeamRecord? _teamRecord;
    [ObservableProperty] private bool _teamOpen;
    [ObservableProperty] private bool _teamLocated;

    partial void OnTeamRecordChanged(TeamRecord? value) => TeamLocated = value?.Located == true;

    [RelayCommand]
    private Task ReadTeamAsync() => RunAsync(async token =>
    {
        TeamRecords = [];
        TeamRecord = null;
        TeamOpen = true;
        var progress = new Progress<int>(percent =>
        {
            if (_current?.Token == token) Status = $"Team · {percent}%";
        });
        try
        {
            var result = await TeamHistory.ReadAsync(session, progress, token);
            TeamRecords = result.Rows;
            TeamRecord = TeamRecords.FirstOrDefault();
            Status = Loc.GetString("Tools.TeamLog") + $" · {result.Team} · {TeamRecords.Count}";
        }
        catch (NotSupportedException) { Status = Loc.GetString("Tools.NoTeamLog"); }
    });

    [RelayCommand]
    private void CloseTeam()
    {
        TeamOpen = false;
        TeamRecord = null;
        TeamRecords = [];
        Status = "";
    }

    partial void OnContactsOnlyChanged(bool value) => Filter();
    partial void OnSearchChanged(string value) => Filter();
    partial void OnPeerChanged(RadioPeer? value)
    {
        Located = value?.LatE7 != null;
        Metrics = value == null ? "" : Loc.Format("Tools.PeerMetrics", value.Location,
            value.LastSeen == 0 ? "—" : DateTimeOffset.FromUnixTimeSeconds(value.LastSeen).ToLocalTime().ToString("g"),
            value.Rssi10 / 10.0 + "", value.Snr10 / 10.0 + "", value.Hops == 255 ? "—" : value.Hops.ToString());
    }

    partial void OnThreadChanged(RadioThread? value)
    {
        Messages = [];
        _total = null;
        More = value != null;
    }

    private void Filter()
    {
        Peers = _all.Where(x => (!ContactsOnly || x.Contact) &&
            x.Label.Contains(Search ?? "", StringComparison.OrdinalIgnoreCase)).ToArray();
        Peer = Peers.FirstOrDefault();
    }

    private async Task RunAsync(Func<CancellationToken, Task> work)
    {
        if (Busy) return;
        Busy = true;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(session.Lifetime);
        _current = cts;
        Status = "…";
        try { await work(cts.Token); }
        catch (NotSupportedException) { Status = Loc.GetString("Tools.NoLibrary"); }
        catch (OperationCanceledException) { Status = Loc.GetString("Tools.SyncStopped"); }
        catch (Exception ex) { Status = Loc.Format("Tools.SyncError", ex.Message); }
        finally { _current = null; Busy = false; }
    }

    [RelayCommand]
    private void Cancel() => _current?.Cancel();

    [RelayCommand]
    private Task RefreshAsync() => RunAsync(async token =>
    {
        var progress = new Progress<int>(n =>
        {
            if (_current?.Token == token) Status = Loc.Format("Tools.SyncCount", n);
        });
        _all = await _library.RefreshAsync(progress, token);
        Filter();
        Thread = null;
        Threads = _library.Threads.ToArray();
        Thread = Threads.FirstOrDefault();
        Status = Loc.Format("Tools.SyncSummary", _all.Count, _all.Count(x => x.Contact), Threads.Count);
    });

    [RelayCommand]
    private Task OlderAsync() => RunAsync(async token =>
    {
        if (Thread == null) return;
        var thread = Thread;
        var page = await _library.HistoryAsync(thread, Messages.Count, _total, token);
        if (thread != Thread) return;
        Messages = Messages.Concat(page.Rows).ToArray();
        _total = page.Total;
        More = Messages.Count < _total;
        Status = Loc.Format("Tools.SyncHistory", Messages.Count, _total);
    });
}
