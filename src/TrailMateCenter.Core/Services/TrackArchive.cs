using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record TrackResource(string Id, string Reference, string MediaType, int Length, bool Required, bool Included);

public sealed class TrackArchive
{
    public const int MaxSize = 65 * 1024 * 1024;
    private const int MaxContent = 64 * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static string Hex(byte[] data) => Convert.ToHexString(data).ToLowerInvariant();

    public string Title { get; }
    public string ObjectId { get; }
    public string Revision { get; }
    public string Author { get; }
    public string Digest { get; }
    public string DevicePath => $"/routes/p-{Revision}.kml";
    public IReadOnlyList<TrackResource> Resources { get; }
    public bool Complete => Resources.All(r => r.Included);
    internal byte[] Kml { get; }
    internal byte[] Signed { get; }
    internal byte[]? Index { get; }
    internal IReadOnlyList<byte[]?> Files { get; }
    public IReadOnlyList<TrackPoint[]> Preview() => TrackGeometry.Read(Kml, 0);

    private TrackArchive(byte[] data, Dictionary<string, byte[]> entries)
    {
        Digest = Hex(SHA256.HashData(data));
        if (!entries.Remove("track.kml", out var kml) || !entries.Remove("signed-manifest.cmp", out var signed) ||
            !entries.Remove("package.json", out var json)) throw new InvalidDataException("Missing track files");
        Kml = kml;
        Signed = signed;
        if (ManagementWire.DecodeTrackFile(signed) is not [byte[] manifest, byte[] signature] ||
            signature.Length != 64 || manifest.Length is 0 or > 4096) throw new InvalidDataException("Track signature");
        var record = ManagementWire.DecodeTrackFile(manifest);
        if (record.Length is not (14 or 16) || record[0] is not int version || version is not (1 or 2) ||
            record.Length != (version == 1 ? 14 : 16) || record[1] is not byte[] { Length: 64 } author ||
            author.All(x => x == 0) || record[2] is not byte[] { Length: 16 } nonce || nonce.All(x => x == 0))
            throw new InvalidDataException("Track manifest");
        byte[] Domain(string purpose) => Encoding.ASCII.GetBytes($"TrailMate.Track.{purpose}.v{version}\0");
        byte[] message = [.. Domain("Manifest"), .. manifest];
        if (!Ed25519.Verify(signature, 0, author, 32, message, 0, message.Length))
            throw new InvalidDataException("Track signature");
        Author = Hex(author);
        ObjectId = Hex(SHA256.HashData((byte[])[.. "TrailMate.Track.ID.v1\0"u8, .. author, .. nonce]));
        Revision = Hex(SHA256.HashData((byte[])[.. Domain("Revision"), .. manifest]));
        Title = ValidateManifest(record);
        if (record[13] is not object?[] file ||
            file is not [byte[] fileHash, int size, "application/vnd.google-earth.kml+xml", 1] ||
            size != kml.Length || !fileHash.SequenceEqual(SHA256.HashData(kml)))
            throw new InvalidDataException("Signed KML mismatch");

        var resources = new List<TrackResource>();
        var originals = new List<byte[]?>();
        var inventory = new JsonArray();
        if (version == 2 && record[15] != null)
        {
            if (!entries.Remove("attachment-index.cmp", out var index) ||
                record[15] is not object?[] descriptor || descriptor is not [byte[] hash, int length, int count, 1] ||
                length != index.Length || !hash.SequenceEqual(SHA256.HashData(index)) ||
                ManagementWire.DecodeTrackFile(index) is not [1, byte[] bound, int total, object?[] rows] ||
                !bound.SequenceEqual(fileHash) || total != size || count is < 1 or > 64 || rows.Length != count)
                throw new InvalidDataException("Attachment index mismatch");
            Index = index;
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var references = new HashSet<string>(StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            int budget = MaxContent - size - length;
            foreach (var row in rows)
            {
                if (row is not object?[] fields || fields is not [string id, byte[] digest, int len, string mime,
                    string reference, int role, int required] || !Regex.IsMatch(id, @"^[A-Za-z0-9_-]{1,48}\z") ||
                    !ids.Add(id) || !references.Add(reference) || digest.Length != 32 ||
                    !ValidReference(reference) || !Text(mime, 96) ||
                    !Regex.IsMatch(mime, @"^[A-Za-z0-9!#$&^_.+-]+/[A-Za-z0-9!#$&^_.+-]+\z") ||
                    role is < 0 or > 3 || required is not (0 or 1) || len is < 1 or > DeviceTracks.MaxBytes ||
                    (role != 3 || mime.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) && len > 4194304 ||
                    (budget -= len) < 0) throw new InvalidDataException("Attachment metadata");
                string path = $"resources/{Hex(digest)}.bin";
                bool present = entries.TryGetValue(path, out var bytes);
                if (present && (bytes!.Length != len || !SHA256.HashData(bytes).SequenceEqual(digest)) ||
                    !present && required == 1) throw new InvalidDataException("Missing or modified resource: " + id);
                if (present) used.Add(path);
                originals.Add(bytes);
                resources.Add(new(id, reference, mime, len, required == 1, present));
                inventory.Add(new JsonArray(id, Hex(digest), len, mime, reference, role, required, present, present ? path : null));
            }
            foreach (var path in used) entries.Remove(path);
        }
        Files = originals;
        Resources = resources.AsReadOnly();
        var info = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 8 });
        if (entries.Count != 0 || info?["format"]?.GetValue<string>() != "trailmate.track.package" ||
            info["version"]?.GetValue<int>() != 1 || info["objectId"]?.GetValue<string>() != ObjectId ||
            info["revisionHash"]?.GetValue<string>() != Revision || info["author"]?.GetValue<string>() != Author ||
            info["complete"]?.GetValue<bool>() != Complete || !JsonNode.DeepEquals(info["resources"], inventory))
            throw new InvalidDataException("Package inventory mismatch");
    }

    private static bool Text(string s, int limit, bool multiline = false) =>
        (multiline || !string.IsNullOrWhiteSpace(s)) && Utf8.GetByteCount(s) <= limit &&
        !s.Any(c => c is '\ufffe' or '\uffff' || char.IsControl(c) && !(multiline && c is '\t' or '\n'));

    private static bool ValidReference(string s)
    {
        if (!Text(s, 4096) || s.Contains('\\')) return false;
        if (s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || s.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            return Uri.TryCreate(s, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0 &&
                !s.Any(char.IsWhiteSpace);
        foreach (var part in s.Split('?', '#')[0].Split('/'))
        {
            if (Regex.IsMatch(part, "%(?![0-9A-Fa-f]{2})")) return false;
            var plain = Uri.UnescapeDataString(part);
            if (plain is "" or "." or ".." || plain.Any(c => char.IsControl(c) || c is ':' or '\\' or '/')) return false;
        }
        return true;
    }

    private static string ValidateManifest(object?[] r)
    {
        static ulong UInt(object? n) => TransferRequests.Unsigned(n);
        static bool U32(object? n) => UInt(n) <= uint.MaxValue;
        if (r[3] is not (0 or 1) || !U32(r[4]) || UInt(r[4]) == 0 || r[6] is not (0 or 1) ||
            (UInt(r[4]) == 1 ? r[5] != null || r[6] is not 0 : r[5] is not byte[] { Length: 32 }) ||
            UInt(r[7]) > UInt(r[8]) || UInt(r[8]) > 253402300799 ||
            r[9] is not string title || !Text(title, 128) || r[10] is not string description || !Text(description, 2048, true) ||
            r[11] is not object?[] box || box is not [int west, int south, int east, int north] ||
            west is < -1800000000 or >= 1800000000 || east is < -1800000000 or >= 1800000000 ||
            south < -900000000 || north > 900000000 || south > north ||
            r[12] is not object?[] stats || stats is not [var distance, var ascent, var descent, int points] ||
            !U32(distance) || ascent != null && !U32(ascent) || descent != null && !U32(descent) ||
            points is < 1 or > 100000) throw new InvalidDataException("Track metadata");
        if (r.Length == 16 && (r[14] is not object?[] meta || meta is not [int category, object?[] tags, var flags,
                int count, int waypoints, int mode, int profile, var parent] ||
            category is < 0 or > 255 || tags.Length > 8 || tags.Any(v => v is not string tag || !Text(tag, 48)) ||
            tags.Distinct().Count() != tags.Length || !U32(flags) || count < 0 || count > points ||
            waypoints < 0 || waypoints > points || mode is < 0 or > 2 || profile is < 0 or > 4 ||
            parent != null && (parent is not object?[] pair || pair is not [byte[] { Length: 32 }, byte[] { Length: 32 }])))
            throw new InvalidDataException("Track extension metadata");
        return title;
    }

    public static TrackArchive Parse(byte[] data)
    {
        if (data.Length is < 22 or > MaxSize) throw new InvalidDataException("Package size");
        // The site emits a flat, stored ZIP without a comment or ZIP64. Bound the
        // central directory before materializing entries. Never extract to paths.
        var end = data.AsSpan(data.Length - 22);
        int count = BinaryPrimitives.ReadUInt16LittleEndian(end[10..]);
        long offset = BinaryPrimitives.ReadUInt32LittleEndian(end[16..]);
        if (!end.StartsWith("PK\u0005\u0006"u8) || count is < 3 or > 68 ||
            offset + BinaryPrimitives.ReadUInt32LittleEndian(end[12..]) != data.Length - 22 ||
            offset + count * 46 > data.Length - 22) throw new InvalidDataException("ZIP directory");
        for (int i = 0; i < count; i++)
        {
            if (offset > data.Length - 68) throw new InvalidDataException("ZIP entry");
            var entry = data.AsSpan((int)offset);
            if (!entry.StartsWith("PK\u0001\u0002"u8) || (entry[8] & 1) != 0 ||
                BinaryPrimitives.ReadUInt16LittleEndian(entry[10..]) != 0) throw new InvalidDataException("Stored ZIP required");
            offset += 46 + BinaryPrimitives.ReadUInt16LittleEndian(entry[28..]) +
                BinaryPrimitives.ReadUInt16LittleEndian(entry[30..]) + BinaryPrimitives.ReadUInt16LittleEndian(entry[32..]);
        }
        if (offset != data.Length - 22) throw new InvalidDataException("ZIP size");
        using var archive = new ZipArchive(new MemoryStream(data, false), ZipArchiveMode.Read);
        var entries = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        int budget = MaxSize;
        if (archive.Entries.Count != count) throw new InvalidDataException("ZIP count");
        foreach (var entry in archive.Entries)
        {
            int max = entry.FullName switch
            {
                "track.kml" => DeviceTracks.MaxBytes,
                "signed-manifest.cmp" => 4166,
                "package.json" => 524288,
                "attachment-index.cmp" => 294912,
                _ when Regex.IsMatch(entry.FullName, @"^resources/[a-f0-9]{64}\.bin\z") => DeviceTracks.MaxBytes,
                _ => 0
            };
            if (entry.Length < 1 || entry.Length > max || entry.CompressedLength != entry.Length ||
                (budget -= (int)entry.Length) < 0 || entries.ContainsKey(entry.FullName))
                throw new InvalidDataException("Unexpected archive entry");
            using var input = entry.Open();
            var content = new byte[entry.Length];
            input.ReadExactly(content);
            if (input.ReadByte() != -1) throw new InvalidDataException("ZIP entry size");
            entries.Add(entry.FullName, content);
        }
        return new TrackArchive(data, entries);
    }
}
