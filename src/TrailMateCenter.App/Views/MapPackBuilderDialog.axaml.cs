using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System.Text.Json;
using TrailMateCenter.Localization;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Views;

public partial class MapPackBuilderDialog : Window
{
    private readonly MainWindowViewModel _ownerViewModel;
    private static LocalizationService Loc => LocalizationService.Instance;

    public MapPackBuilderDialog()
    {
        _ownerViewModel = null!;
        InitializeComponent();
    }

    public MapPackBuilderDialog(MainWindowViewModel ownerViewModel)
    {
        _ownerViewModel = ownerViewModel ?? throw new ArgumentNullException(nameof(ownerViewModel));
        InitializeComponent();
        DataContext = new MapPackBuilderViewModel(ownerViewModel.Map);
    }

    private MapPackBuilderViewModel? ViewModel => DataContext as MapPackBuilderViewModel;

    private async void OnOpenNavigationBuilder(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } source || source.IsBusy) return;
        var vm = new NavigationMapBuilderViewModel(source.PbfPath, source.OutputDirectory,
            new TrailMateCenter.Maps.GeoBounds(source.West, source.South, source.East, source.North))
        { BasemapPlan = source.BuildPlan(), PackName = source.BuildPlan().Name };
        await new NavigationMapBuilderDialog(vm).ShowDialog(this);
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnApplyBoundsClicked(object? sender, RoutedEventArgs e)
    {
        ViewModel?.ApplyManualBounds();
    }

    private async void OnPickPbfClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanOpen)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            Title = Loc.GetString("Ui.MapPack.FilePicker.PbfTitle"),
            FileTypeFilter =
            [
                new FilePickerFileType(Loc.GetString("Ui.MapPack.FileType.Osmpbf"))
                {
                    Patterns = ["*.osm.pbf", "*.pbf"],
                },
                FilePickerFileTypes.All,
            ],
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            ViewModel.SetLocalPbfPath(path);
    }

    private async void OnPickAdministrativeDatasetClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanOpen) return;
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            Title = Loc.GetString("Ui.MapPack.TmapAdministrativeTitle"),
            FileTypeFilter = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }],
        });
        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path)) ViewModel.TmapAdministrativeBoundaryManifest = path;
    }

    private async void OnImportBoundaryClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanOpen)
            return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            AllowMultiple = false,
            Title = Loc.GetString("Ui.MapPack.FilePicker.BoundaryTitle"),
            FileTypeFilter =
            [
                new FilePickerFileType(Loc.GetString("Ui.MapPack.FileType.GeoJson"))
                {
                    Patterns = ["*.geojson", "*.json"],
                    MimeTypes = ["application/geo+json", "application/json"],
                },
                FilePickerFileTypes.All,
            ],
        });

        var path = files.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            await ViewModel.ImportBoundaryCommand.ExecuteAsync(path);
    }

    private async void OnPickOutputFolderClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !StorageProvider.CanPickFolder)
            return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            Title = Loc.GetString("Ui.MapPack.FilePicker.OutputTitle"),
        });

        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            ViewModel.SetOutputDirectory(path);
    }

    private async void OnExportClicked(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || !ViewModel.CanExport)
            return;

        if (string.IsNullOrWhiteSpace(ViewModel.OutputDirectory))
        {
            await OnPickOutputFolderForExportAsync(ViewModel);
            if (string.IsNullOrWhiteSpace(ViewModel.OutputDirectory))
                return;
        }

        var cancellationToken = ViewModel.BeginExport();
        var progress = new Progress<MainWindowViewModel.OfflineCacheExportProgress>(ViewModel.ApplyExportProgress);
        MapCacheRegionViewModel? exportTaskRegion = null;
        try
        {
            ViewModel.ApplyManualBounds();
            var plan = ViewModel.BuildPlan();
            var localRendering = plan.Tmap is not null || plan.Annotations is not null || plan.Poi.EnablePoiSeparation;
            if (plan.Tmap is not null)
                TrailMateCenter.Maps.Tmap.TmapPackExporter.Validate(plan);
            else if (localRendering)
                TrailMateCenter.Maps.Rendering.LocalMapPackExporter.Validate(plan);
            exportTaskRegion = await _ownerViewModel.RegisterMapPackExportTaskAsync(plan, cancellationToken);
            if (ViewModel.HasTileSelection && (!localRendering || plan.BaseLayers.IncludeContours))
            {
                ViewModel.ApplyTilePreparationProgress();
                await _ownerViewModel.Map.RunOfflineCacheForSelectionAsync(ViewModel.ToOfflineCacheBuildOptions() with
                {
                    IncludeOsm = !localRendering && plan.BaseLayers.IncludeOsm,
                    IncludeTerrain = !localRendering && plan.BaseLayers.IncludeTerrain,
                    IncludeSatellite = !localRendering && plan.BaseLayers.IncludeSatellite,
                    EnablePoiSeparation = false,
                    Annotations = null,
                }, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                ViewModel.ApplyTilePreparationComplete();
            }

            var result = await _ownerViewModel.ExportMapPackAsync(plan, cancellationToken, progress, exportTaskRegion);
            ViewModel.StatusText = result.Success
                ? $"{Loc.Format("Ui.MapPack.Status.ExportComplete", result.TargetMapRoot)} {_ownerViewModel.OfflineCacheExportStatusText}"
                : Loc.Format("Ui.MapPack.Status.ExportFailed", result.ErrorMessage ?? Loc.GetString("Ui.MapPack.Unknown"));
            var reportPath = plan.Tmap is null
                ? Path.Combine(result.TargetMapRoot, "source-geometry-report.json")
                : result.GeometryReportPath;
            if (result.Success && File.Exists(reportPath))
            {
                using var report = JsonDocument.Parse(await File.ReadAllTextAsync(reportPath));
                var repaired = report.RootElement.GetProperty(plan.Tmap is null ? "repaired_relations" : "RepairCount").GetInt32();
                var omitted = report.RootElement.GetProperty(plan.Tmap is null ? "omitted_elements" : "SourceIssueCount").GetInt32();
                if (repaired > 0 || omitted > 0)
                    ViewModel.StatusText += " " + Loc.Format("Ui.MapPack.Status.GeometryWarnings", repaired, omitted, reportPath);
            }
        }
        catch (OperationCanceledException)
        {
            await _ownerViewModel.MarkMapPackExportTaskCanceledAsync(exportTaskRegion);
            ViewModel.ApplyOperationCanceled();
        }
        catch (Exception ex)
        {
            await _ownerViewModel.MarkMapPackExportTaskCanceledAsync(exportTaskRegion);
            ViewModel.StatusText = Loc.Format("Ui.MapPack.Status.ExportFailed", ex.Message);
        }
        finally
        {
            ViewModel.EndExport();
        }
    }

    private async Task OnPickOutputFolderForExportAsync(MapPackBuilderViewModel vm)
    {
        if (!StorageProvider.CanPickFolder)
            return;

        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            AllowMultiple = false,
            Title = Loc.GetString("Ui.MapPack.FilePicker.OutputTitle"),
        });

        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrWhiteSpace(path))
            vm.SetOutputDirectory(path);
    }
}
