using System.Buffers.Binary;
using TrailMateCenter.Maps;
using TrailMateCenter.Maps.Tmap;

namespace TrailMateCenter.Tests;

public sealed class TmapRasterStorageTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "tmap-storage-" + Guid.NewGuid().ToString("N"));
    private static readonly MapPackAreaSelection Area = new() { Name = "storage test", Bounds = new(-180, -85, 180, 85) };
    private static readonly TmapOptions Options = new() { PackageKey = "storage-test", GenerateFontPacks = false };
    public TmapRasterStorageTests() => Directory.CreateDirectory(root);
    private string Build(TmapRasterStorage mode, string name = "raw.tmap", ulong revision = 1)
    {
        var path = Path.Combine(root, name);
        using var builder = new TmapBuilder(root, storage: mode);
        var pattern = Enumerable.Range(0, 131072).Select(i => (byte)i).ToArray();
        var noise = new byte[131072]; new Random(7919).NextBytes(noise);
        builder.AddTile(1, 2, 0, 0, pattern); builder.AddTile(1, 2, 1, 0, pattern);
        builder.AddTile(1, 2, 2, 0, noise); builder.AddTile(2, 2, 0, 0, new byte[131072]);
        builder.AddTile(100, 2, 0, 0, new byte[262144], true);
        builder.AddPlace(new(TmapFormat.OsmId("node", 42), 27, 98, "water", ["贡山测试", "Storage Test"], 100));
        builder.AddAnnotation(2, 0, 0, TmapFormat.OsmId("node", 42), 1, 100, 27, 98);
        builder.Complete(path, Area, Options with { RasterStorage = mode, Revision = revision });
        return path;
    }
    [Fact]
    public void RepackIsLosslessAndPreservesSearchAndContentGeneration()
    {
        var raw = Build(TmapRasterStorage.Raw);
        var packed = TmapRasterRepacker.Convert(raw, Path.Combine(root, "lz4.tmap"), TmapRasterStorage.Lz4);
        var back = TmapRasterRepacker.Convert(packed, Path.Combine(root, "back.tmap"), TmapRasterStorage.Raw);
        using var a = new TmapReader(raw); using var b = new TmapReader(packed); using var c = new TmapReader(back);
        Assert.Equal(TmapRasterStorage.Raw, a.RasterStorage); Assert.Equal(TmapRasterStorage.Lz4, b.RasterStorage);
        foreach (var tile in new[] { (1, 0), (1, 1), (1, 2), (2, 0), (100, 0) })
        {
            var expected = a.ReadTile(tile.Item1, 2, tile.Item2, 0)!;
            Assert.Equal(expected.Pixels, b.ReadTile(tile.Item1, 2, tile.Item2, 0)!.Pixels);
            Assert.Equal(expected.Pixels, c.ReadTile(tile.Item1, 2, tile.Item2, 0)!.Pixels);
        }
        Assert.Single(b.Search("贡山测试", TmapSearchMode.Exact));
        Assert.Single(b.ReadDisplayAnnotations(2, 0, 0));
        b.ValidateAllPages(); c.ValidateAllPages();
        var ah = File.ReadAllBytes(raw).AsSpan(0, 256).ToArray(); var bh = File.ReadAllBytes(packed).AsSpan(0, 256).ToArray();
        Assert.Equal(ah.AsSpan(72, 16).ToArray(), bh.AsSpan(184, 16).ToArray());
        Assert.NotEqual(ah.AsSpan(72, 16).ToArray(), bh.AsSpan(72, 16).ToArray());
        Assert.True(new FileInfo(packed).Length < new FileInfo(raw).Length);
        // Optional deterministic fixtures consumed by the independent C++ SDK/adapter tests.
        var fixtureRoot = Environment.GetEnvironmentVariable("TMAP_STORAGE_FIXTURE_DIR");
        if (!string.IsNullOrEmpty(fixtureRoot))
        {
            Directory.CreateDirectory(fixtureRoot);
            foreach (var item in new[] { (raw, "raw.tmap"), (packed, "lz4.tmap"), (back, "back.tmap"), (Build(TmapRasterStorage.Raw, "newer.tmap", 2), "newer.tmap") })
                File.Copy(item.Item1, Path.Combine(fixtureRoot, item.Item2), true);
        }
    }
    [Fact]
    public void ProducerCompressesEveryTileIncludingIncompressiblePixels()
    {
        var path = Build(TmapRasterStorage.Lz4, "built.tmap");
        using var reader = new TmapReader(path); reader.ValidateAllPages();
        var bytes = File.ReadAllBytes(path); var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(48));
        var expanded = false;
        for (var i = 0; i < count; i++)
        {
            var row = bytes.AsSpan(4096 + i * 64, 64);
            if (BinaryPrimitives.ReadUInt32LittleEndian(row) != 10) continue;
            var start = (int)BinaryPrimitives.ReadUInt64LittleEndian(row[16..]); var end = start + (int)BinaryPrimitives.ReadUInt64LittleEndian(row[24..]);
            for (var p = start; p < end; p += 4096)
            {
                var page = bytes.AsSpan(p, 4096);
                if (BinaryPrimitives.ReadUInt16LittleEndian(page[4..]) != 3) continue;
                var n = BinaryPrimitives.ReadUInt32LittleEndian(page[16..]);
                for (var slot = 0; slot < n; slot++)
                {
                    var entry = page.Slice(72 + slot * 32, 24);
                    Assert.Contains(BinaryPrimitives.ReadUInt16LittleEndian(entry[16..]), new ushort[] { 3, 4 });
                    expanded |= BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]) > BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
                }
            }
        }
        Assert.True(expanded); // No per-tile raw fallback, even when LZ4 expands noise.
        var fixtureRoot = Environment.GetEnvironmentVariable("TMAP_STORAGE_FIXTURE_DIR");
        if (!string.IsNullOrEmpty(fixtureRoot))
        { Directory.CreateDirectory(fixtureRoot); File.Copy(path, Path.Combine(fixtureRoot, "direct-lz4.tmap"), true); }
    }
    [Fact]
    public void FailedConversionPreservesSourceAndDoesNotPublishPartialOutput()
    {
        var source = Build(TmapRasterStorage.Raw); var original = File.ReadAllBytes(source); var target = Path.Combine(root, "failed.tmap");
        Assert.Throws<IOException>(() => TmapRasterRepacker.Convert(source, target, TmapRasterStorage.Lz4, 4096));
        Assert.False(File.Exists(target)); Assert.Equal(original, File.ReadAllBytes(source));
        using var cancel = new CancellationTokenSource(); cancel.Cancel();
        Assert.Throws<OperationCanceledException>(() => TmapRasterRepacker.Convert(source, target, TmapRasterStorage.Lz4, token: cancel.Token));
        Assert.False(File.Exists(target));
        Assert.Throws<IOException>(() => TmapRasterRepacker.Convert(source, source, TmapRasterStorage.Lz4));
    }
    [Theory]
    [InlineData(false, 16, 3U)]
    [InlineData(true, 16, 1U)]
    [InlineData(true, 12, 131071U)]
    [InlineData(true, 8, uint.MaxValue)]
    [InlineData(true, 18, 1U)]
    [InlineData(true, 20, 0U)]
    public void RejectsMixedModesAndInvalidLengthsEvenWithValidIndexPageCrc(bool compressed, int field, uint value)
    {
        var path = Build(compressed ? TmapRasterStorage.Lz4 : TmapRasterStorage.Raw);
        var bytes = File.ReadAllBytes(path); var count = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(48));
        var row = Enumerable.Range(0, (int)count).Select(i => bytes.AsMemory(4096 + i * 64, 64))
            .First(r => BinaryPrimitives.ReadUInt32LittleEndian(r.Span) == 10);
        var page = checked((int)BinaryPrimitives.ReadUInt64LittleEndian(row.Span[16..]) + 4096);
        Assert.Equal(3, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(page + 4)));
        if (field is 16 or 18) BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(page + 72 + field), (ushort)value);
        else BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(page + 72 + field), value);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(page + 48), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(page + 48), TmapFormat.Crc32C(bytes.AsSpan(page, 4096)));
        var damaged = Path.Combine(root, "invalid.tmap"); File.WriteAllBytes(damaged, bytes);
        using var reader = new TmapReader(damaged);
        Assert.Throws<InvalidDataException>(() => reader.ValidateAllPages());
    }
    [Fact]
    public void CompressedBudgetUsesEncodedOutputInsteadOfRawStagingSize()
    {
        const long budget = 600000;
        var target = Path.Combine(root, "budget.tmap");
        using var builder = new TmapBuilder(root, budget, storage: TmapRasterStorage.Lz4);
        for (var x = 0; x < 8; x++)
        { var pixels = new byte[131072]; Array.Fill(pixels, (byte)x); builder.AddTile(1, 3, x, 0, pixels); }
        var result = builder.Complete(target, Area, Options with { RasterStorage = TmapRasterStorage.Lz4 });
        Assert.True(result.FileBytes < budget);
        using var reader = new TmapReader(target);
        Assert.Equal(reader.StoredRasterBytes, result.StoredPixelBytes); reader.ValidateAllPages();
    }
    [Fact]
    public async Task PbfProducerPublishesCompressedMapWithSearchAndFontDependencies()
    {
        using var fixture = new LocalMapPackTests();
        var plan = fixture.Plan("storage-pbf", "云南测试水源") with
        {
            OutputDirectory = Path.Combine(root, "pbf-card"),
            Tmap = Options with { FileName = "native.tmap", RasterStorage = TmapRasterStorage.Lz4 },
            Annotations = new MapAnnotationOptions()
        };
        var result = await new TmapPackExporter().ExportAsync(plan);
        using var reader = new TmapReader(result.FilePath);
        Assert.Equal(TmapRasterStorage.Lz4, reader.RasterStorage);
        Assert.NotEmpty(reader.Search("测试水源"));
        Assert.NotEmpty(reader.RequiredFonts()); reader.ValidateAllPages();
    }
    [Fact]
    public async Task StyleSplittingPreservesUniformCompressionAndExactPixels()
    {
        var source = Build(TmapRasterStorage.Lz4);
        var files = await TmapStyleExporter.ExportAsync(source, Path.Combine(root, "card"));
        Assert.Equal(2, files.Count);
        using var original = new TmapReader(source);
        for (var i = 0; i < files.Count; i++)
        {
            using var reader = new TmapReader(files[i]);
            Assert.Equal(TmapRasterStorage.Lz4, reader.RasterStorage);
            Assert.Equal(original.ReadTile(i + 1, 2, 0, 0)!.Pixels, reader.ReadTile(i + 1, 2, 0, 0)!.Pixels);
            Assert.Single(reader.Search("Storage Test", TmapSearchMode.Exact)); reader.ValidateAllPages();
        }
    }
    public void Dispose() => Directory.Delete(root, true);
}
