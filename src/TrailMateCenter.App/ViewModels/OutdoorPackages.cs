using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class OutdoorViewModel
{
    private readonly TrackPackageInstaller _packages = new(session, Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TrailMateCenter", "track-packages"));
    private TrackArchive? _archive;
    [ObservableProperty] private string _packageInfo = "";
    [ObservableProperty] private bool _hasPackage;
    [ObservableProperty] private bool _confirmPackage;
    [ObservableProperty] private IReadOnlyList<TrackResource> _resources = [];

    public async Task SelectPackageAsync(Stream input, CancellationToken token)
    {
        ConfirmPackage = HasPackage = false;
        PackageInfo = "";
        Resources = [];
        _archive = null;
        if (input.CanSeek && input.Length > TrackArchive.MaxSize) throw new InvalidDataException("ZIP > 65 MiB");
        var data = new byte[input.CanSeek ? checked((int)input.Length + 1) : TrackArchive.MaxSize + 1];
        int count = await input.ReadAtLeastAsync(data, data.Length, false, token);
        var archive = await Task.Run(() => TrackArchive.Parse(data[..count]), token);
        token.ThrowIfCancellationRequested();
        _archive = archive;
        Resources = archive.Resources;
        PackageInfo = Loc.Format("Tools.PackageSummary", archive.Title, archive.Author, archive.ObjectId,
            archive.Revision, archive.Resources.Count(r => r.Included), archive.Resources.Count);
        HasPackage = true;
        Status = Loc.GetString(archive.Complete ? "Tools.PackageVerified" : "Tools.PackageOptional");
    }

    [RelayCommand]
    private Task PreviewPackageAsync() => RunAsync(async token =>
    {
        if (_archive == null) return;
        var segments = await Task.Run(_archive.Preview, token);
        show(_archive.Title, segments);
        Status = _archive.Title;
    });

    private void ShowResult(PackageTask? task)
    {
        Status = task == null ? Loc.GetString("Tools.NoCheckpoint") :
            Loc.GetString("Tools.Route" + task.State) + "  " + task.Target;
    }

    [RelayCommand]
    private Task CheckPackageAsync() => RunAsync(async token => ShowResult(await _packages.CheckAsync(token)));

    [RelayCommand]
    private Task InstallPackageAsync() => RunAsync(async token =>
    {
        if (!ConfirmPackage || _archive == null) return;
        ConfirmPackage = false;
        try { ShowResult(await _packages.InstallAsync(_archive, true, ProgressFor(token), token)); }
        catch (Exception ex) { Status = Loc.Format("Tools.InstallCheck", ex.Message); }
    });
}
