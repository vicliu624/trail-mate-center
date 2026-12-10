using System.Diagnostics;
using System.Text.Json;
using TrailMateCenter.Maps.Rendering;

namespace TrailMateCenter.Maps.Tmap;

public sealed record TmapUnifiedExportPlan
{
    public string Name { get; init; } = "map";
    public string OutputDirectory { get; init; } = "";
    public string PythonExecutable { get; init; } = "python";
    public string ToolsDirectory { get; init; } = "";
    public MapPackExportPlan Raster { get; init; } = new();
    public TmapNavigationExportPlan? Navigation { get; init; }
    public TmapRegionProductionPlan? Region { get; init; }
}

/// <summary>One map per region, generated directly in the final SD layout.</summary>
public sealed class TmapUnifiedExportService
{
    public async Task<string> ExportAsync(TmapUnifiedExportPlan plan, CancellationToken token = default,
        IProgress<TmapNavigationExportProgress>? progress = null,
        IProgress<LocalMapPackProgress>? rasterProgress = null)
    {
        if (plan.Navigation is not null && plan.Region is not null) throw new ArgumentException("Choose one outdoor production workflow.");
        if (plan.Navigation is not null && plan.Navigation.PageBytes != 4096) throw new ArgumentException("Unified maps require 4096-byte pages.");
        var fileName = TmapLayout.MapFileName(plan.Name);
        foreach (var style in new[] { (Name: "osm", Include: plan.Raster.BaseLayers.IncludeOsm),
            (Name: "terrain", Include: plan.Raster.BaseLayers.IncludeTerrain), (Name: "satellite", Include: plan.Raster.BaseLayers.IncludeSatellite) }.Where(s => s.Include))
        {
            var target = TmapLayout.StylePath(plan.OutputDirectory, fileName, style.Name, plan.Raster);
            if (File.Exists(target) || Directory.Exists(target)) throw new IOException("Map already exists; choose another name.");
        }
        var needsOutdoor = plan.Region is not null || plan.Navigation is not null;
        var script = needsOutdoor ? Path.Combine(Path.GetFullPath(plan.ToolsDirectory), "compose_map.py") : "";
        if (needsOutdoor && !File.Exists(script))
            throw new FileNotFoundException("Unified TMAP SDK composer is required.", script);
        var work = TmapLayout.NewProductionDirectory("unified");
        var sd = Path.Combine(work, "sd");
        var options = plan.Raster.Tmap ?? throw new ArgumentException("TMAP raster options are required.");
        var raster = plan.Raster with { OutputDirectory = sd, Tmap = options with { FileName = fileName } };
        var basemap = await new TmapPackExporter().ExportAsync(raster, rasterProgress, cancellationToken: token, publishStyles: false);
        string? outdoor = null;
        if (plan.Region is not null)
            outdoor = await new TmapRegionProductionService().ExportAsync(plan.Region with
            { OutputDirectory = sd, DemLodMaximumZoom = plan.Raster.BaseLayers.MaximumZoom }, token);
        else if (plan.Navigation is not null)
            outdoor = await new TmapNavigationExportService().ExportAsync(plan.Navigation with
            { OutputDirectory = sd, PackageName = plan.Name, DemLodMaximumZoom = plan.Raster.BaseLayers.MaximumZoom }, token, progress);
        var finished = basemap.FilePath;
        if (outdoor is not null)
        {
            finished = Path.Combine(work, fileName);
            var start = new ProcessStartInfo(plan.PythonExecutable)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in new[] { script, "--raster", basemap.FilePath, "--outdoor", outdoor, "--output", finished }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start) ?? throw new IOException("Cannot start SDK unified composer.");
            var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync(token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None); await Task.WhenAll(stdout, stderr); throw;
            }
            await Task.WhenAll(stdout, stderr);
            await File.WriteAllTextAsync(Path.Combine(work, "composition.json"), stdout.Result, token);
            if (process.ExitCode != 0) throw new InvalidDataException("Unified composition failed: " + stderr.Result);
        }
        using (var reader = new TmapReader(finished)) reader.ValidateAllPages(token);
        if (outdoor is not null) TmapOutdoorPreviewReader.ValidateAllPages(finished, token);
        // Publish fonts before their map; content-addressed identities never replace
        // an unrelated font. Build reports and intermediates remain outside the SD tree.
        var fontRoot = Path.Combine(sd, "trailmate", "packs", "fonts");
        if (Directory.Exists(fontRoot))
            foreach (var font in Directory.EnumerateFiles(fontRoot, "*", SearchOption.AllDirectories))
            {
                token.ThrowIfCancellationRequested();
                var destination = Path.Combine(Path.GetFullPath(plan.OutputDirectory), "trailmate", "packs", "fonts", Path.GetRelativePath(fontRoot, font));
                if (File.Exists(destination))
                {
                    if (!File.ReadAllBytes(font).SequenceEqual(File.ReadAllBytes(destination))) throw new InvalidDataException("Existing font identity differs.");
                }
                else await TmapSdPublisher.PublishAsync(font, destination, token);
            }
        var outputs = await TmapStyleExporter.ExportAsync(finished, plan.OutputDirectory, token);
        await File.WriteAllTextAsync(Path.Combine(work, "production.json"), JsonSerializer.Serialize(new
        {
            format = "TMAP 2.0 unified",
            outputs,
            raster = true,
            outdoor = outdoor is not null,
            plan,
            diagnostics = work
        }, new JsonSerializerOptions { WriteIndented = true }), CancellationToken.None);
        return outputs[0];
    }
}
