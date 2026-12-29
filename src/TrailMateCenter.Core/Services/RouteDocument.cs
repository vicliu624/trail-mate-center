using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

// Editing creates a new line-only KML. The original recording stays intact.
public sealed class RouteDocument
{
    public string Title { get; }
    public string Description { get; }
    public IReadOnlyList<TrackPoint[]> Segments { get; }
    public byte[] Bytes { get; }
    public int Count { get; }
    public uint Distance { get; }
    private readonly int[] _bounds;

    public RouteDocument(string title, string description, IReadOnlyList<TrackPoint[]> segments)
    {
        if (string.IsNullOrWhiteSpace(title) || Encoding.UTF8.GetByteCount(title) > 128 || title.Any(char.IsControl) ||
            Encoding.UTF8.GetByteCount(description) > 2048 || description.Any(c => char.IsControl(c) && c is not ('\n' or '\t')))
            throw new InvalidDataException("Title (1–128 B) / description (0–2048 B)");
        if (segments.Count == 0 || segments.Any(s => s.Length < 2) || segments.Sum(x => x.Length) > 100000)
            throw new InvalidDataException("Route requires 2–100000 points and at least two per segment");
        Title = title;
        Description = description;
        XNamespace kml = "http://www.opengis.net/kml/2.2";
        var document = new XElement(kml + "Document", new XElement(kml + "name", title));
        long west = 0, east = 0, anchor = 0;
        int south = int.MaxValue, north = int.MinValue;
        static int Wrap(long x) => (int)(x >= 1800000000L ? x - 3600000000L :
            x < -1800000000L ? x + 3600000000L : x);
        double distance = 0;
        foreach (var segment in segments)
        {
            var coordinates = new StringBuilder();
            TrackPoint? previous = null;
            foreach (var point in segment)
            {
                if (!double.IsFinite(point.Latitude) || !double.IsFinite(point.Longitude) ||
                    Math.Abs(point.Latitude) > 90 || Math.Abs(point.Longitude) > 180)
                    throw new InvalidDataException("Invalid coordinates");
                int lon = Wrap((long)Math.Floor(point.Longitude * 1e7 + .5));
                int lat = (int)Math.Floor(point.Latitude * 1e7 + .5);
                if (Count++ == 0) west = east = anchor = lon;
                long x = anchor + Wrap(lon - anchor);
                west = Math.Min(x, west);
                east = Math.Max(x, east);
                south = Math.Min(lat, south);
                north = Math.Max(lat, north);
                var normalized = new TrackPoint(lon / 1e7, lat / 1e7);
                if (previous is { } last)
                {
                    const double rad = Math.PI / 180;
                    double h = Math.Pow(Math.Sin((normalized.Latitude - last.Latitude) * rad / 2), 2) +
                        Math.Cos(last.Latitude * rad) * Math.Cos(normalized.Latitude * rad) *
                        Math.Pow(Math.Sin((normalized.Longitude - last.Longitude) * rad / 2), 2);
                    distance += 12742017.6 * Math.Asin(Math.Sqrt(Math.Clamp(h, 0, 1)));
                    coordinates.Append(' ');
                }
                previous = normalized;
                coordinates.Append(CultureInfo.InvariantCulture, $"{lon / 1e7:F7},{lat / 1e7:F7}");
            }
            document.Add(new XElement(kml + "Placemark", new XElement(kml + "name", title),
                new XElement(kml + "LineString", new XElement(kml + "coordinates", coordinates.ToString()))));
        }
        Distance = checked((uint)Math.Floor(distance + .5));
        _bounds = [Wrap(west), south, Wrap(east), north];
        Bytes = Encoding.UTF8.GetBytes(new XElement(kml + "kml", document).ToString(SaveOptions.DisableFormatting));
        Segments = TrackGeometry.Read(Bytes, 0);
    }

    internal TrackPlan CreatePlan(DeviceAuthor author)
    {
        static byte[] Id() => RandomNumberGenerator.GetBytes(16);
        var key = Convert.FromHexString(author.PublicKey);
        var nonce = Id();
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] manifest = ManagementWire.EncodeDraft(1, key, nonce, 0, 1, null, 0, now, now, Title, Description,
            _bounds.Cast<object>().ToArray(), new object?[] { Distance, null, null, Count },
            new object[] { SHA256.HashData(Bytes), Bytes.Length, "application/vnd.google-earth.kml+xml", 1 });
        if (manifest.Length > 4096) throw new InvalidDataException("Track manifest");
        return new(author, Id(), Id(), Id(), manifest,
            SHA256.HashData((byte[])[.. "TrailMate.Track.ID.v1\0"u8, .. key, .. nonce]),
            SHA256.HashData((byte[])[.. "TrailMate.Track.Revision.v1\0"u8, .. manifest]),
            SHA256.HashData(Bytes), Bytes.Length, null, null, null, TrackPhase.Signing);
    }
}

public enum TrackPhase { Signing, Signed, Submitted, Admitted, Accepted, Uploading, FileStored, Publishing, Confirmed, Failed, Cancelled }

public sealed record TrackDirectory(string Name, string Delivery, string Epoch, int MaxBytes)
{
    public string Label => $"{Name} · {Delivery}";
}

public sealed record TrackPlan(DeviceAuthor Author, byte[] Operation, byte[] KmlUpload, byte[] ManifestUpload,
    byte[] Manifest, byte[] ObjectId, byte[] Revision, byte[] FileHash, int FileLength, byte[]? Signature,
    TrackDirectory? Directory, ulong? Sequence, TrackPhase Phase)
{
    public string Id => Convert.ToHexString(Operation);
    public string Title => (string)ManagementWire.DecodeTrackFile(Manifest)[9]!;
    public string Description => (string)ManagementWire.DecodeTrackFile(Manifest)[10]!;
    public bool Pending => Phase is TrackPhase.Submitted or TrackPhase.Admitted or TrackPhase.Accepted or
        TrackPhase.Uploading or TrackPhase.FileStored or TrackPhase.Publishing;
    internal void Verify()
    {
        var values = ManagementWire.DecodeTrackFile(Manifest);
        if (values.Length != 14 || values[0] is not 1 || values[1] is not byte[] key || key.Length != 64 ||
            Convert.ToHexString(key) != Author.PublicKey || values[2] is not byte[] { Length: 16 } nonce ||
            values[4] is not 1 || values[13] is not object?[] file || file is not [byte[] hash, int length, _, 1] ||
            !FileHash.SequenceEqual(hash) || length != FileLength ||
            !SHA256.HashData((byte[])[.. "TrailMate.Track.ID.v1\0"u8, .. key, .. nonce]).SequenceEqual(ObjectId) ||
            !SHA256.HashData((byte[])[.. "TrailMate.Track.Revision.v1\0"u8, .. Manifest]).SequenceEqual(Revision) ||
            new[] { Operation, KmlUpload, ManifestUpload }.Any(id => id.Length != 16 || id.All(x => x == 0)) ||
            !Enum.IsDefined(Phase)) throw new InvalidDataException("Track checkpoint");
        if (Phase != TrackPhase.Signing)
            Author.Verify(Signature ?? [], [.. "TrailMate.Track.Manifest.v1\0"u8, .. Manifest]);
    }

    public byte[] Archive(byte[] kml)
    {
        Verify();
        if (Signature == null || !FileHash.SequenceEqual(SHA256.HashData(kml))) throw new InvalidDataException("Track content");
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, true))
        {
            void Write(string name, byte[] bytes)
            {
                using var entry = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
                entry.Write(bytes);
            }
            Write("track.kml", kml);
            Write("signed-manifest.cmp", ManagementWire.EncodeDraft(Manifest, Signature));
            Write("package.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                format = "trailmate.track.package",
                version = 1,
                objectId = Convert.ToHexString(ObjectId).ToLowerInvariant(),
                revisionHash = Convert.ToHexString(Revision).ToLowerInvariant(),
                author = Author.PublicKey.ToLowerInvariant(),
                complete = true,
                resources = Array.Empty<object>()
            }));
        }
        var file = output.ToArray();
        _ = TrackArchive.Parse(file);
        return file;
    }
}
