using System.Text.Json;

namespace TrailMateCenter.Maps.Tmap;

public sealed record TmapDemPyramidPlan
{
    public string Name { get; init; } = "";
    public string OutputDirectory { get; init; } = "";
    public GeoBounds Bounds { get; init; }
    public double GridStepDegrees { get; init; }
    public int MaximumZoom { get; init; }
    public int? SourceZoom { get; init; }
    public long MaximumDemSamples { get; init; } = 4_000_000;
    public int MaximumSourceTiles { get; init; } = 5000;
    public long MaximumWorkingBytes { get; init; } = 16L * 1024 * 1024 * 1024;
    public string CacheDirectory { get; init; } = "";
    public string SdkToolsDirectory { get; init; } = "";
    public string PythonExecutable { get; init; } = "python";
    public string PreparationScript { get; init; } = "";
}

/// <summary>Generate real DEM levels and merge them into the existing regional v2 basemap.</summary>
public sealed class TmapDemPyramidService
{
    public async Task<string> ExportAsync(TmapDemPyramidPlan plan, CancellationToken token = default)
    {
        var target = TmapLayout.StylePath(plan.OutputDirectory, plan.Name, "osm");
        if (!File.Exists(target) && Directory.Exists(Path.GetDirectoryName(target)))
        {
            var prefix = Path.GetFileNameWithoutExtension(target) + "-z";
            var candidates = Directory.EnumerateFiles(Path.GetDirectoryName(target)!, "*.tmap")
                .Where(path => Path.GetFileName(path).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (candidates.Length != 1) throw new ArgumentException("Choose the exact zoom-qualified map name for elevation production.");
            target = candidates[0];
        }
        if (!File.Exists(target)) throw new FileNotFoundException("Generate the regional v2 basemap first.", target);
        if (!File.Exists(plan.PreparationScript) || !File.Exists(Path.Combine(plan.SdkToolsDirectory, "stream_sections.py")) ||
            !File.Exists(Path.Combine(plan.SdkToolsDirectory, "compose_map.py"))) throw new FileNotFoundException("Center DEM preparation and unified SDK tools are required.");
        var work = TmapLayout.NewProductionDirectory("dem-pyramid"); Directory.CreateDirectory(work);
        var settings = Path.Combine(work, "plan.json");
        await File.WriteAllTextAsync(settings, JsonSerializer.Serialize(plan), token);
        var prepared = Path.Combine(work, "prepared");
        await TmapNavigationExportService.RunAsync(plan.PythonExecutable, work, [Path.GetFullPath(plan.PreparationScript), settings, prepared], token);
        var output = Path.Combine(work, "composed.tmap");
        // Hold the old package against writes while the SDK composes the new one.
        byte[] identity = new byte[16];
        await using (var previous = new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            previous.Position = 72; await previous.ReadExactlyAsync(identity, token);
            await TmapNavigationExportService.RunAsync(plan.PythonExecutable, work,
                [Path.Combine(plan.SdkToolsDirectory, "compose_map.py"), "--raster", target, "--outdoor", Path.Combine(prepared, "terrain.tmap"), "--output", output], token);
        }
        using (var reader = new TmapReader(output)) reader.ValidateAllPages(token);
        TmapOutdoorPreviewReader.ValidateAllPages(output, token);
        await TmapSdPublisher.ReplaceAsync(output, target, identity, token);
        TmapPackageRegistry.Register(target);
        return target;
    }
}
