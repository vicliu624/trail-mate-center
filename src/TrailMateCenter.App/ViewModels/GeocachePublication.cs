using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TrailMateCenter.Services;

namespace TrailMateCenter.ViewModels;

public sealed partial class GeocacheViewModel
{
    private CacheReview? _review;
    private CacheJob? _job;
    [ObservableProperty] private IReadOnlyList<CacheDirectory> _directories = [];
    [ObservableProperty] private CacheDirectory? _directory;
    [ObservableProperty] private bool _publishConsent;
    [ObservableProperty] private bool _stopConsent;
    [ObservableProperty] private bool _prepared;
    [ObservableProperty] private bool _canStop;
    [ObservableProperty] private string _reviewText = "";
    [ObservableProperty] private string _jobText = "";

    private void ClearReview()
    {
        _review = null;
        Prepared = PublishConsent = false;
        ReviewText = "";
    }

    partial void OnDirtyChanged(bool value)
    {
        if (value) ClearReview();
    }
    partial void OnDirectoryChanged(CacheDirectory? value) => ClearReview();

    [RelayCommand]
    private Task FindDirectoriesAsync() => RunAsync(async token =>
    {
        ClearReview();
        Directory = null;
        Directories = [];
        Directories = await _publication.DirectoriesAsync(token);
        Status = Loc.Format("Tools.DirectoryCount", Directories.Count);
    });

    [RelayCommand]
    private Task PrepareCacheAsync() => RunAsync(async token =>
    {
        ClearReview();
        if (Directory == null || Dirty || Pending || _draft == null || !Editable || !_draft.Entry.Located ||
            string.IsNullOrWhiteSpace(_draft.Entry.Name))
            throw new InvalidOperationException(Loc.GetString("Tools.PublishRequirements"));
        var review = await _publication.PrepareAsync(_draft, Directory, token);
        var item = review.Snapshot.Entry;
        ReviewText = Loc.Format("Tools.PublishReview", item.Name, Degrees(item.LatitudeE7), Degrees(item.LongitudeE7),
            review.Directory.Label, review.From, review.To, review.Author.Fingerprint, review.ContentHash);
        _review = review;
        Prepared = true;
        Status = Loc.GetString("Tools.Prepared");
    });

    private void DisplayJob(CacheJob? job)
    {
        _job = job;
        CanStop = job is { Terminal: false };
        StopConsent = false;
        if (job == null)
        {
            JobText = "";
            Status = Loc.GetString("Tools.NoCacheJob");
            return;
        }
        Status = Loc.GetString("Tools.Job" + job.Phase);
        JobText = Loc.Format("Tools.JobDetails", job.Operation, job.Draft, job.Directory, job.Revision,
            job.CacheId ?? "—", job.RevisionHash ?? "—", job.Error ?? "");
    }

    [RelayCommand]
    private Task PublishCacheAsync() => RunAsync(async token =>
    {
        var review = _review;
        if (review == null || !PublishConsent || !Prepared || Dirty || Pending ||
            review.Snapshot != _draft || review.Directory != Directory)
            throw new InvalidOperationException(Loc.GetString("Tools.PublishRequirements"));
        ClearReview();
        try { DisplayJob(await _publication.CommitAsync(review, true, token)); }
        catch (Exception ex) { Status = Loc.Format("Tools.PublishUnknown", ex.Message); }
    });

    [RelayCommand]
    private Task CheckCacheJobAsync() => RunAsync(async token =>
    {
        StopConsent = false;
        try { DisplayJob(await _publication.CheckAsync(token)); }
        catch (Exception ex) { Status = Loc.Format("Tools.PublishUnknown", ex.Message); }
    });

    [RelayCommand]
    private Task StopCacheJobAsync() => RunAsync(async token =>
    {
        if (!StopConsent || _job == null || !CanStop) return;
        StopConsent = false;
        try { DisplayJob(await _publication.CheckAsync(token, _job)); }
        catch (Exception ex) { Status = Loc.Format("Tools.PublishUnknown", ex.Message); }
    });
}
