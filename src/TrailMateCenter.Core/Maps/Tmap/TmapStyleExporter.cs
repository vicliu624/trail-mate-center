using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace TrailMateCenter.Maps.Tmap;

/// <summary>Native style exports retain numeric DEM, graph and POIs inside every file.</summary>
public static class TmapStyleExporter
{
    /// <summary>Upgrade earlier Center filenames from their actual per-style zoom descriptors.</summary>
    public static IReadOnlyList<string> NormalizeNames(string sdRoot, CancellationToken token = default)
    {
        var names = new List<(string Source, string Target)>();
        foreach (var style in new[] { (Name: "osm", Id: 1), (Name: "terrain", Id: 2), (Name: "satellite", Id: 3) })
        {
            var directory = Path.Combine(TmapLayout.Root(sdRoot), style.Name);
            if (!Directory.Exists(directory)) continue;
            foreach (var source in Directory.EnumerateFiles(directory, "*.tmap"))
            {
                token.ThrowIfCancellationRequested();
                using var reader = new TmapReader(source);
                if (Enumerable.Range(1, 3).Any(id => id != style.Id && reader.HasRasterLayer(id)))
                    throw new InvalidDataException("A combined production input must be exported into individual styles first.");
                var target = TmapLayout.StylePath(sdRoot, Path.GetFileName(source), style.Name, reader.RasterZoomMask(style.Id));
                if (!source.Equals(target, StringComparison.OrdinalIgnoreCase) && (File.Exists(target) || Directory.Exists(target)))
                    throw new IOException("Zoom-qualified map already exists: " + target);
                names.Add((source, target));
            }
        }
        if (names.Select(n => n.Target).Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
            throw new IOException("Several map names resolve to the same zoom-qualified output.");
        foreach (var name in names)
        {
            token.ThrowIfCancellationRequested();
            if (!name.Source.Equals(name.Target, StringComparison.OrdinalIgnoreCase))
            {
                File.Move(name.Source, name.Target);
                TmapPackageRegistry.Register(name.Target);
            }
        }
        return names.Select(n => n.Target).ToArray();
    }

    public static async Task<IReadOnlyList<string>> ExportAsync(string source, string sdRoot, CancellationToken token = default)
    {
        using var checkedHeader = new TmapReader(source);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var header = new byte[256]; await input.ReadExactlyAsync(header, token);
        if (!header.AsSpan(0, 8).SequenceEqual(TmapFormat.Magic) || TmapFormat.U16(header, 8) != 2 ||
            TmapFormat.U64(header, 24) is not (8 or 24) || TmapFormat.U32(header, 20) != 4096)
            throw new InvalidDataException("Style export requires a native unified v2 production map.");
        var count = TmapFormat.U32(header, 48);
        if (count is < 1 or > 128) throw new InvalidDataException("Invalid map directory size.");
        var directory = new byte[count * 64]; input.Position = 4096; await input.ReadExactlyAsync(directory, token);
        if (TmapFormat.Crc32C(directory) != TmapFormat.U32(header, 164)) throw new InvalidDataException("Invalid directory checksum.");
        var rows = Enumerable.Range(0, (int)count).Select(i => directory.AsSpan(i * 64, 64).ToArray()).ToArray();
        var descriptor = rows.Single(row => TmapFormat.U32(row, 0) == 2);
        var length = TmapFormat.U64(descriptor, 24);
        if (length > 96 * 64 || length % 96 != 0) throw new InvalidDataException("Invalid style descriptors.");
        var layers = new byte[(int)length]; input.Position = checked((long)TmapFormat.U64(descriptor, 16));
        await input.ReadExactlyAsync(layers, token);
        var selectedStyles = new[] { (Id: 1U, Name: "osm"), (Id: 2U, Name: "terrain"), (Id: 3U, Name: "satellite") }
            .Where(style => Enumerable.Range(0, layers.Length / 96).Any(i => TmapFormat.U32(layers, i * 96) == style.Id)).ToArray();
        if (selectedStyles.Length == 0) throw new InvalidDataException("No supported raster style in map.");
        var targets = selectedStyles.Select(style => TmapLayout.StylePath(sdRoot, Path.GetFileName(source), style.Name, checkedHeader.RasterZoomMask((int)style.Id))).ToArray();
        if (targets.Any(path => File.Exists(path) || Directory.Exists(path))) throw new IOException("A style map already exists; choose another name.");
        var work = TmapLayout.NewProductionDirectory("styles"); Directory.CreateDirectory(work);
        var completed = new List<string>(); var buffer = new byte[65536];
        for (var index = 0; index < selectedStyles.Length; index++)
        {
            token.ThrowIfCancellationRequested();
            var style = selectedStyles[index];
            var layerRows = Enumerable.Range(0, layers.Length / 96).Select(i => layers.AsSpan(i * 96, 96).ToArray())
                .Where(row => TmapFormat.U32(row, 0) == style.Id || style.Id == 1 && TmapFormat.U32(row, 0) >= 100).ToArray();
            var owners = layerRows.Select(row => TmapFormat.U32(row, 0)).ToHashSet();
            var kept = rows.Where(row => TmapFormat.U32(row, 0) is not (10 or 11) || owners.Contains(TmapFormat.U32(row, 12))).ToArray();
            var zoomMask = layerRows.Aggregate(0U, (mask, row) => mask | TmapFormat.U32(row, 8));
            var tileCount = kept.Where(row => TmapFormat.U32(row, 0) == 10).Sum(row => checked((long)TmapFormat.U64(row, 32)));
            var outputHeader = header.ToArray(); var outputDirectory = new byte[kept.Length * 64];
            var staged = Path.Combine(work, Path.GetFileName(targets[index]));
            await using (var output = new FileStream(staged, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            using (var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                output.SetLength((4096 + kept.Length * 64 + 4095) / 4096 * 4096);
                output.Position = output.Length;
                for (var i = 0; i < kept.Length; i++)
                {
                    var row = kept[i].ToArray(); var type = TmapFormat.U32(row, 0);
                    var at = (ulong)output.Position; var bytes = TmapFormat.U64(row, 24);
                    if (type == 2)
                    {
                        bytes = (ulong)layerRows.Length * 96;
                        foreach (var layer in layerRows) { await output.WriteAsync(layer, token); digest.AppendData(layer); }
                        TmapFormat.Put64(row, 32, (ulong)layerRows.Length);
                    }
                    else if (type == 1)
                    {
                        if (bytes > 65536) throw new InvalidDataException("Map metadata exceeds its limit.");
                        var meta = new byte[(int)bytes]; input.Position = checked((long)TmapFormat.U64(row, 16));
                        await input.ReadExactlyAsync(meta, token);
                        var updated = RewriteMetadata(meta, zoomMask, tileCount, (TmapFormat.U32(header, 140) & 4) != 0);
                        bytes = (ulong)updated.Length; await output.WriteAsync(updated, token); digest.AppendData(updated);
                    }
                    else
                    {
                        input.Position = checked((long)TmapFormat.U64(row, 16)); var remaining = bytes;
                        while (remaining != 0)
                        {
                            var size = (int)Math.Min((ulong)buffer.Length, remaining);
                            await input.ReadExactlyAsync(buffer.AsMemory(0, size), token);
                            await output.WriteAsync(buffer.AsMemory(0, size), token); digest.AppendData(buffer, 0, size); remaining -= (uint)size;
                        }
                    }
                    TmapFormat.Put64(row, 16, at); TmapFormat.Put64(row, 24, bytes);
                    row.CopyTo(outputDirectory, i * 64);
                    if (type == 1) { TmapFormat.Put64(outputHeader, 144, at); TmapFormat.Put64(outputHeader, 152, bytes); }
                    TmapFormat.Align(output);
                }
                TmapFormat.Put64(outputHeader, 32, (ulong)output.Length); TmapFormat.Put32(outputHeader, 48, (uint)kept.Length);
                TmapFormat.Put32(outputHeader, 136, zoomMask);
                digest.AppendData(outputDirectory); digest.GetHashAndReset().AsSpan(0, 16).CopyTo(outputHeader.AsSpan(72, 16));
                TmapFormat.Put32(outputHeader, 164, TmapFormat.Crc32C(outputDirectory)); TmapFormat.Put32(outputHeader, 160, 0);
                TmapFormat.Put32(outputHeader, 160, TmapFormat.Crc32C(outputHeader));
                output.Position = 0; await output.WriteAsync(outputHeader, token);
                output.Position = 4096; await output.WriteAsync(outputDirectory, token); await output.FlushAsync(token);
            }
            using (var reader = new TmapReader(staged)) reader.ValidateAllPages(token);
            TmapOutdoorPreviewReader.ValidateAllPages(staged, token);
            await TmapSdPublisher.PublishAsync(staged, targets[index], token);
            TmapPackageRegistry.Register(targets[index]); completed.Add(targets[index]);
            File.Delete(staged);
        }
        return completed;
    }

    private static byte[] RewriteMetadata(byte[] metadata, uint zoomMask, long tiles, bool routing)
    {
        using var output = new MemoryStream();
        for (var at = 0; at < metadata.Length;)
        {
            if (metadata.Length - at < 8) throw new InvalidDataException("Truncated metadata record.");
            var header = metadata.AsSpan(at, 8).ToArray(); var size = checked((int)TmapFormat.U32(header, 4));
            if (size > metadata.Length - at - 8) throw new InvalidDataException("Truncated metadata value.");
            var value = metadata.AsSpan(at + 8, size).ToArray();
            if (TmapFormat.U16(header, 0) == 14)
            {
                var info = JsonNode.Parse(value) ?? throw new InvalidDataException("Missing production metadata.");
                info["tiles"] = tiles; info["routing"] = routing; info["profile"] = "raw-rgb565-tmap-v2";
                value = TmapFormat.Utf8.GetBytes(info.ToJsonString());
            }
            if (TmapFormat.U16(header, 0) == 10 && value.Length >= 32) TmapFormat.Put32(value, 24, zoomMask);
            TmapFormat.Put32(header, 4, (uint)value.Length); output.Write(header); output.Write(value); TmapFormat.Align(output, 8);
            at = checked((at + 8 + size + 7) / 8 * 8);
        }
        if (output.Length > 65536) throw new InvalidDataException("Updated metadata exceeds its limit.");
        return output.ToArray();
    }
}
