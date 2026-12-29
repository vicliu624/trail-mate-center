using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Mapsui.Projections;
using System.Globalization;
using System.Security.Cryptography;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class OutdoorViewModel
{
    private readonly TrackPublisher _publisher = new(session, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrailMateCenter", "signed-routes"));
    private TrackPlan? _signedPlan;
    private RouteDocument? _reviewedRoute;
    [ObservableProperty] private string _routeTitle = "";
    [ObservableProperty] private string _routeDescription = "";
    [ObservableProperty] private string _coordinates = "";
    [ObservableProperty] private bool _reviewed;
    [ObservableProperty] private bool _signConsent;
    [ObservableProperty] private bool _publishConsent;
    [ObservableProperty] private bool _stopConsent;
    [ObservableProperty] private bool _canPublish;
    [ObservableProperty] private bool _canExport;
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private string _draftSummary = "";
    [ObservableProperty] private string _planInfo = "";
    [ObservableProperty] private IReadOnlyList<TrackDirectory> _targets = [];
    [ObservableProperty] private TrackDirectory? _target;

    partial void OnRouteTitleChanged(string value) => InvalidateReview();
    partial void OnRouteDescriptionChanged(string value) => InvalidateReview();
    partial void OnCoordinatesChanged(string value) => InvalidateReview();
    partial void OnTargetChanged(TrackDirectory? value) => PublishConsent = false;

    private void InvalidateReview()
    {
        SignConsent = Reviewed = PublishConsent = CanPublish = false;
        _reviewedRoute = null;
        DraftSummary = "";
    }

    private void ImportGeometry(string title, IReadOnlyList<TrackPoint[]> parts)
    {
        RouteTitle = Path.GetFileNameWithoutExtension(title);
        RouteDescription = "";
        Coordinates = string.Join("\n\n", parts.Select(part => string.Join("\n", part.Select(p =>
            FormattableString.Invariant($"{p.Longitude:F7}, {p.Latitude:F7}")))));
        Status = Loc.GetString("Tools.StudioImported");
    }

    [RelayCommand]
    private void CopyDeviceTrack()
    {
        if (_parts != null && Selected != null) ImportGeometry(Selected.Name, _parts);
    }

    [RelayCommand]
    private Task CopyKmlAsync() => RunAsync(async token =>
    {
        if (_candidate == null) return;
        var segments = await Task.Run(() => TrackGeometry.Read(_candidate, 0), token);
        ImportGeometry("Route", segments);
    });

    [RelayCommand]
    private void AppendCenter()
    {
        if (deviceMap == null) return;
        var view = deviceMap.Map.Navigator.Viewport;
        var (lon, lat) = SphericalMercator.ToLonLat(view.CenterX, view.CenterY);
        Coordinates += (Coordinates.Length == 0 || Coordinates.EndsWith('\n') ? "" : "\n") +
            FormattableString.Invariant($"{lon:F7}, {lat:F7}");
    }

    public RouteDocument Draft() => new(RouteTitle, RouteDescription.ReplaceLineEndings("\n"),
        RouteSketch.Parse(Coordinates));

    public Mapsui.Viewport? EditingViewport => deviceMap?.Map.Navigator.Viewport;

    public void ApplyMapChanges(string original, RouteSketch sketch)
    {
        if (Busy || session.Lifetime.IsCancellationRequested || Coordinates != original)
            throw new InvalidOperationException(Loc.GetString("Tools.SketchChanged"));
        if (!sketch.CanUndo) return;
        Coordinates = sketch.Serialize();
        Status = Loc.GetString("Tools.LocalOnly");
    }

    [RelayCommand]
    private Task ReviewRouteAsync() => RunAsync(async token =>
    {
        InvalidateReview();
        var route = Draft();
        var digest = Convert.ToHexString(SHA256.HashData(route.Bytes));
        DraftSummary = Loc.Format("Tools.StudioSummary", route.Title, route.Count, route.Distance, digest);
        _reviewedRoute = route;
        Reviewed = true;
        Status = Loc.GetString("Tools.LocalOnly");
        await Task.CompletedTask;
    });

    [RelayCommand]
    private Task ShowDraftAsync() => RunAsync(token =>
    {
        var route = Draft();
        show(route.Title, route.Segments);
        Status = route.Title;
        return Task.CompletedTask;
    });

    private void SetPlan(TrackPlan? plan)
    {
        _signedPlan = plan;
        CanExport = plan?.Signature != null;
        CanPublish = plan?.Phase == TrackPhase.Signed;
        CanStop = plan?.Pending == true;
        CanResume = plan?.Phase == TrackPhase.Signing;
        StopConsent = PublishConsent = false;
        PlanInfo = plan == null ? "" : Loc.Format("Tools.PlanInfo", plan.Title, plan.Author.Fingerprint,
            Convert.ToHexString(plan.Revision), plan.Id, plan.Directory?.Label ?? "—");
        Status = plan == null ? Loc.GetString("Tools.NoCheckpoint") : Loc.GetString("Tools.Track" + plan.Phase);
    }

    [RelayCommand]
    private Task SignRouteAsync() => RunAsync(async token =>
    {
        if (!SignConsent || !Reviewed || _reviewedRoute == null) return;
        SignConsent = false;
        var route = _reviewedRoute;
        SetPlan(null);
        Status = "…";
        SetPlan(await _publisher.SignAsync(route, true, ProgressFor(token), token));
        Reviewed = false;
    });

    [RelayCommand]
    private void RestoreRoute()
    {
        if (_signedPlan == null) return;
        try
        {
            ImportGeometry("Route", TrackGeometry.Read(_publisher.ReadSource(_signedPlan), 0));
            RouteTitle = _signedPlan.Title;
            RouteDescription = _signedPlan.Description;
        }
        catch (Exception ex) { Status = ex.Message; }
    }

    [RelayCommand]
    private Task TrackTargetsAsync() => RunAsync(async token =>
    {
        Targets = [];
        Target = null;
        Targets = await _publisher.DirectoriesAsync(token);
        Status = Loc.Format("Tools.DirectoryCount", Targets.Count);
    });

    [RelayCommand]
    private Task PublishRouteAsync() => RunAsync(async token =>
    {
        if (_signedPlan == null || !PublishConsent || !CanPublish || Target == null) return;
        PublishConsent = CanPublish = false;
        try { SetPlan(await _publisher.PublishAsync(_signedPlan, Target, true, token)); }
        catch (Exception ex) { Status = Loc.Format("Tools.PublishUnknown", ex.Message); }
    });

    [RelayCommand]
    private Task TrackJobAsync() => RunAsync(async token => SetPlan(await _publisher.CheckAsync(token)));

    [RelayCommand]
    private Task StopTrackAsync() => RunAsync(async token =>
    {
        if (!StopConsent || !CanStop || _signedPlan == null) return;
        StopConsent = false;
        SetPlan(await _publisher.CheckAsync(token, _signedPlan));
    });

    public byte[] ExportSigned()
    {
        var signed = _signedPlan ?? throw new InvalidOperationException();
        return signed.Archive(_publisher.ReadSource(signed));
    }
}
