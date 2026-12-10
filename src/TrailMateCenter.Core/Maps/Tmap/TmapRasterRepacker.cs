using Microsoft.Data.Sqlite;
using System.Security.Cryptography;

namespace TrailMateCenter.Maps.Tmap;

/// <summary>Stream a verified map into a new, uniformly encoded map. No raster rendering is performed.</summary>
public static class TmapRasterRepacker
{
    public static string Convert(string source, string destination, TmapRasterStorage mode,
        long maximumOutputBytes = long.MaxValue, CancellationToken token = default)
    {
        if (!Enum.IsDefined(mode) || maximumOutputBytes <= 0) throw new ArgumentOutOfRangeException(nameof(mode));
        source = Path.GetFullPath(source); destination = Path.GetFullPath(destination);
        if (source.Equals(destination, StringComparison.OrdinalIgnoreCase) || File.Exists(destination))
            throw new IOException("Raster conversion requires a new destination file.");
        using var reader = new TmapReader(source);
        reader.ValidateAllPages(token);
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var work = Path.Combine(Path.GetDirectoryName(destination)!, ".tmap-repack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            using var input = File.OpenRead(source);
            byte[] Read(ulong at, int bytes) { input.Position = checked((long)at); var b = new byte[bytes]; input.ReadExactly(b); return b; }
            var header = Read(0, 256); var count = TmapFormat.U32(header, 48);
            var directory = Read(4096, checked((int)count * 64));
            var rows = Enumerable.Range(0, (int)count).Select(i => directory.AsSpan(i * 64, 64).ToArray()).ToArray();
            var parts = new Dictionary<uint, string>();
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(work, "offsets.sqlite"), Pooling = false }.ToString());
            db.Open();
            using (var init = db.CreateCommand())
            { init.CommandText = "PRAGMA journal_mode=OFF; PRAGMA temp_store=FILE; PRAGMA cache_size=-4096; CREATE TABLE blocks(layer INTEGER,oldoff INTEGER,oldlen INTEGER,decoded INTEGER,codec INTEGER,crc INTEGER,newoff INTEGER,newlen INTEGER,PRIMARY KEY(layer,oldoff)) WITHOUT ROWID; BEGIN;"; init.ExecuteNonQuery(); }
            foreach (var index in rows.Where(r => TmapFormat.U32(r, 0) == 10))
            {
                token.ThrowIfCancellationRequested();
                var layer = TmapFormat.U32(index, 12);
                var data = rows.Single(r => TmapFormat.U32(r, 0) == 11 && TmapFormat.U32(r, 12) == layer);
                var ipath = Path.Combine(work, "index-" + layer); var dpath = Path.Combine(work, "pixels-" + layer);
                parts.Add(TmapFormat.U32(index, 8), ipath); parts.Add(TmapFormat.U32(data, 8), dpath);
                using var indexes = File.Create(ipath); using var pixels = File.Create(dpath);
                for (ulong at = 0; at < TmapFormat.U64(index, 24); at += 4096)
                {
                    token.ThrowIfCancellationRequested();
                    var page = Read(TmapFormat.U64(index, 16) + at, 4096);
                    // Internal pages contain only child offsets and keep their exact layout.
                    if (TmapFormat.U16(page, 4) == 3 && TmapFormat.U16(page, 6) == 0)
                    {
                        var n = TmapFormat.U32(page, 16);
                        if (n > 126 || TmapFormat.U16(page, 20) != 32) throw new InvalidDataException("Invalid raster index leaf.");
                        for (var slot = 0; slot < n; slot++)
                        {
                            token.ThrowIfCancellationRequested();
                            var entry = page.AsSpan(64 + slot * 32 + 8, 24).ToArray();
                            var old = TmapFormat.U64(entry, 0); var info = TmapRasterEncoding.Describe(entry, reader.RasterStorage);
                            long offset; int length;
                            using var find = db.CreateCommand();
                            find.CommandText = "SELECT oldlen,decoded,codec,crc,newoff,newlen FROM blocks WHERE layer=$l AND oldoff=$o";
                            find.Parameters.AddWithValue("$l", layer); find.Parameters.AddWithValue("$o", checked((long)old));
                            using (var saved = find.ExecuteReader())
                            {
                                if (saved.Read())
                                {
                                    if (saved.GetInt32(0) != info.Stored || saved.GetInt32(1) != info.Decoded || saved.GetInt32(2) != info.PixelCodec || saved.GetInt64(3) != TmapFormat.U32(entry, 20))
                                        throw new InvalidDataException("Aliased raster payload descriptors disagree.");
                                    offset = saved.GetInt64(4); length = saved.GetInt32(5);
                                }
                                else { offset = -1; length = 0; }
                            }
                            if (offset < 0)
                            {
                                var raw = TmapRasterEncoding.Decode(entry, Read(TmapFormat.U64(data, 16) + old, info.Stored), reader.RasterStorage);
                                var encoded = TmapRasterEncoding.Encode(raw, mode); offset = pixels.Position; length = encoded.Length;
                                pixels.Write(encoded);
                                if (pixels.Length > maximumOutputBytes) throw new IOException("Raster payload exceeds the output budget.");
                                using var add = db.CreateCommand();
                                add.CommandText = "INSERT INTO blocks VALUES($l,$o,$s,$d,$c,$r,$n,$z)";
                                foreach (var item in new (string, object)[] { ("$l", layer), ("$o", checked((long)old)), ("$s", info.Stored), ("$d", info.Decoded), ("$c", info.PixelCodec), ("$r", (long)TmapFormat.U32(entry, 20)), ("$n", offset), ("$z", length) }) add.Parameters.AddWithValue(item.Item1, item.Item2);
                                add.ExecuteNonQuery();
                            }
                            TmapFormat.Put64(entry, 0, (ulong)offset); TmapFormat.Put32(entry, 8, (uint)length);
                            TmapFormat.Put16(entry, 16, info.PixelCodec + (mode == TmapRasterStorage.Lz4 ? 2 : 0));
                            entry.CopyTo(page, 64 + slot * 32 + 8);
                        }
                        TmapFormat.Put32(page, 48, 0); TmapFormat.Put32(page, 48, TmapFormat.Crc32C(page));
                    }
                    indexes.Write(page);
                }
            }
            var staged = Path.Combine(work, "map.tmap");
            using (var output = File.Create(staged))
            {
                var buffer = new byte[65536]; output.SetLength((4096 + directory.Length + 4095) / 4096 * 4096); output.Position = output.Length;
                for (var i = 0; i < rows.Length; i++)
                {
                    token.ThrowIfCancellationRequested(); var row = rows[i]; var start = output.Position;
                    var display = TmapFormat.U32(row, 0) < 1000;
                    using var replacement = display && parts.TryGetValue(TmapFormat.U32(row, 8), out var part) ? File.OpenRead(part) : null;
                    var stream = replacement ?? input;
                    stream.Position = replacement is null ? checked((long)TmapFormat.U64(row, 16)) : 0;
                    var remaining = replacement?.Length ?? checked((long)TmapFormat.U64(row, 24));
                    var bytes = remaining;
                    if (checked(output.Position + remaining) > maximumOutputBytes) throw new IOException("Map exceeds the output budget.");
                    while (remaining > 0)
                    { token.ThrowIfCancellationRequested(); var n = (int)Math.Min(buffer.Length, remaining); stream.ReadExactly(buffer.AsSpan(0, n)); output.Write(buffer, 0, n); remaining -= n; }
                    TmapFormat.Put64(row, 16, (ulong)start); TmapFormat.Put64(row, 24, (ulong)bytes);
                    if (TmapFormat.U32(row, 0) == 1) { TmapFormat.Put64(header, 144, (ulong)start); TmapFormat.Put64(header, 152, (ulong)bytes); }
                    row.CopyTo(directory, i * 64); TmapFormat.Align(output);
                }
                if (output.Length > maximumOutputBytes) throw new IOException("Aligned map exceeds the output budget.");
                if (!header.AsSpan(184, 16).ContainsAnyExcept((byte)0)) header.AsSpan(72, 16).CopyTo(header.AsSpan(184, 16));
                if (!header.AsSpan(184, 16).ContainsAnyExcept((byte)0)) Guid.NewGuid().TryWriteBytes(header.AsSpan(184, 16));
                Guid.NewGuid().TryWriteBytes(header.AsSpan(72, 16));
                TmapFormat.Put32(header, 180, (uint)mode);
                TmapFormat.Put64(header, 24, (TmapFormat.U64(header, 24) & ~16UL) | (mode == TmapRasterStorage.Lz4 ? 16UL : 0));
                TmapFormat.Put64(header, 32, (ulong)output.Length);
                TmapFormat.Put32(header, 164, TmapFormat.Crc32C(directory)); TmapFormat.Put32(header, 160, 0); TmapFormat.Put32(header, 160, TmapFormat.Crc32C(header));
                output.Position = 0; output.Write(header); output.Position = 4096; output.Write(directory); output.Flush(true);
            }
            using (var check = new TmapReader(staged)) check.ValidateAllPages(token);
            if (TmapFormat.U16(header, 8) == 2) TmapOutdoorPreviewReader.ValidateAllPages(staged, token);
            token.ThrowIfCancellationRequested(); File.Move(staged, destination);
            return destination;
        }
        finally { Directory.Delete(work, true); }
    }
}
