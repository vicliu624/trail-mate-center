using TrailMateCenter.Maps;
using TrailMateCenter.Maps.Tmap;

namespace TrailMateCenter.Tests;

public sealed class TmapUnifiedLayoutTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "center-unified-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData("maps/tmap/london.tmap")]
    [InlineData("maps/navigation/london-navigation.tmap")]
    [InlineData("maps/tmap/osm/legacy.tmap")]
    public void OpensTheSdRootForAllSupportedInstallationLayouts(string relative)
    {
        Assert.Equal(_root, TmapLayout.FontRootForPackage(Path.Combine(_root, relative.Replace('/', Path.DirectorySeparatorChar))));
    }

    [Fact]
    public void SingleV2FileContainsAllRasterStylesAndSearch()
    {
        Directory.CreateDirectory(_root);
        var file = Path.Combine(TmapLayout.Root(_root), "fixture.tmap");
        var pixels = new byte[131072];
        using (var builder = new TmapBuilder(Path.Combine(_root, "work")))
        {
            for (var style = 1; style <= 3; style++)
            {
                pixels[0] = (byte)style;
                builder.AddTile(style, 0, 0, 0, pixels);
            }
            builder.AddPlace(new(TmapFormat.OsmId("node", 1), 0.001, 0.001, "water", ["Unified Water"]));
            builder.Complete(file, new MapPackAreaSelection { Name = "fixture", Bounds = new(-1, -1, 1, 1) },
                new() { PackageKey = "fixture", GenerateFontPacks = false });
        }
        using (var reader = new TmapReader(file))
        {
            for (var style = 1; style <= 3; style++) Assert.Equal(style, reader.ReadTile(style, 0, 0, 0)!.Pixels[0]);
            Assert.Single(reader.Search("Unified Water", TmapSearchMode.Exact));
            reader.ValidateAllPages();
        }
        using (var input = File.OpenRead(file))
        {
            var header = new byte[256]; input.ReadExactly(header);
            Assert.Equal(2, TmapFormat.U16(header, 8));
            Assert.Equal(8UL, TmapFormat.U64(header, 24));
        }
        var evidence = Environment.GetEnvironmentVariable("TMAP_UNIFIED_FIXTURE");
        if (!string.IsNullOrWhiteSpace(evidence))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(evidence))!);
            File.Copy(file, evidence, true);
        }
    }

    [Fact]
    public async Task StyleExportsUseSdSubdirectoriesAndRetainSearchAndExactPixels()
    {
        SingleV2FileContainsAllRasterStylesAndSearch();
        var source = Path.Combine(TmapLayout.Root(_root), "fixture.tmap");
        var destination = Path.Combine(_root, "card");
        var files = await TmapStyleExporter.ExportAsync(source, destination);
        Assert.Equal(3, files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            var style = new[] { "osm", "terrain", "satellite" }[i];
            Assert.Equal(TmapLayout.StylePath(destination, "fixture", style, 0, 0), files[i]);
            using var reader = new TmapReader(files[i]);
            Assert.Equal(1, reader.TileCount);
            for (var layer = 1; layer <= 3; layer++) Assert.Equal(layer == i + 1, reader.HasRasterLayer(layer));
            Assert.Equal(i + 1, reader.ReadTile(i + 1, 0, 0, 0)!.Pixels[0]);
            Assert.Single(reader.Search("Unified Water", TmapSearchMode.Exact));
            reader.ValidateAllPages();
        }
        await Assert.ThrowsAsync<IOException>(() => TmapStyleExporter.ExportAsync(source, destination));
        Assert.True(File.Exists(source));
        Assert.Empty(Directory.GetFiles(TmapLayout.Root(destination), "*.tmap"));
    }

    [Fact]
    public async Task NamesUseEachStylesActualZoomsAndUpgradeWithoutChangingMapBytes()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "london-z1-2.tmap");
        using (var builder = new TmapBuilder(Path.Combine(_root, "work")))
        {
            var pixels = new byte[131072];
            builder.AddTile(1, 13, 4096, 4096, pixels); builder.AddTile(1, 17, 65536, 65536, pixels);
            builder.AddTile(2, 16, 32768, 32768, pixels); builder.AddTile(3, 16, 32768, 32768, pixels);
            builder.Complete(source, new() { Name = "names", Bounds = new(-1, -1, 1, 1) },
                new() { PackageKey = "names", GenerateFontPacks = false });
        }
        var card = Path.Combine(_root, "card");
        var files = await TmapStyleExporter.ExportAsync(source, card);
        Assert.Equal(new[] { "london-osm-z13-17.tmap", "london-terrain-z16.tmap", "london-satellite-z16.tmap" }, files.Select(Path.GetFileName));
        var original = await File.ReadAllBytesAsync(files[0]);
        var earlierName = Path.Combine(Path.GetDirectoryName(files[0])!, "london-osm.tmap");
        File.Move(files[0], earlierName);
        Assert.Equal(files.Order(), TmapStyleExporter.NormalizeNames(card).Order());
        Assert.Equal(original, await File.ReadAllBytesAsync(files[0]));
        File.Copy(files[0], earlierName);
        Assert.Throws<IOException>(() => TmapStyleExporter.NormalizeNames(card));
        Assert.True(File.Exists(earlierName));
        Assert.Equal(original, await File.ReadAllBytesAsync(files[0]));
    }

    [Fact]
    public async Task PublicationAllowsSharedRootPreservesExistingAndCleansCanceledWrites()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source"); await File.WriteAllBytesAsync(source, [1, 2, 3]);
        var target = Path.Combine(TmapLayout.Root(_root), TmapLayout.MapFileName("london"));
        await TmapSdPublisher.PublishAsync(source, target);
        await Assert.ThrowsAsync<IOException>(() => TmapSdPublisher.PublishAsync(source, target));
        Assert.Equal(new byte[] { 1, 2, 3 }, await File.ReadAllBytesAsync(target));
        var second = Path.Combine(TmapLayout.Root(_root), TmapLayout.MapFileName("kunming"));
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TmapSdPublisher.PublishAsync(source, second, canceled.Token));
        Assert.False(File.Exists(second));
        await TmapSdPublisher.PublishAsync(source, second);
        Assert.Equal(2, Directory.GetFiles(TmapLayout.Root(_root), "*.tmap").Length);
        Assert.Empty(Directory.GetFiles(TmapLayout.Root(_root), "*.tmp"));
    }

    [Fact]
    public async Task ReplacementRejectsStaleBuildAndRetainsOriginalMap()
    {
        Directory.CreateDirectory(_root);
        var source = Path.Combine(_root, "source"); var target = Path.Combine(_root, "existing.tmap");
        var original = new byte[256]; original[72] = 1;
        var changed = new byte[256]; changed[72] = 2;
        await File.WriteAllBytesAsync(source, changed); await File.WriteAllBytesAsync(target, original);
        await Assert.ThrowsAsync<IOException>(() => TmapSdPublisher.ReplaceAsync(source, target, new byte[16]));
        Assert.Equal(original, await File.ReadAllBytesAsync(target));
        await TmapSdPublisher.ReplaceAsync(source, target, original.AsSpan(72, 16).ToArray());
        Assert.Equal(changed, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(_root, "*.tmp"));
    }

    public void Dispose() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
}
