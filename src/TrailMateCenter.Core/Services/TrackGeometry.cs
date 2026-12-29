using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace TrailMateCenter.Services;

public readonly record struct TrackPoint(double Longitude, double Latitude);

public static class TrackGeometry
{
    public static IReadOnlyList<TrackPoint[]> Read(byte[] bytes, int format)
    {
        if (bytes.Length is 0 or > DeviceTracks.MaxBytes) throw new InvalidDataException("Track size");
        var parts = new List<TrackPoint[]>();
        var points = new List<TrackPoint>();
        int count = 0;
        void Add(double lon, double lat)
        {
            if (!double.IsFinite(lon) || !double.IsFinite(lat) || Math.Abs(lon) > 180 ||
                Math.Abs(lat) > 90 || ++count > 100000) throw new InvalidDataException("Track coordinates");
            points.Add(new(lon, lat));
        }
        void End()
        {
            if (points.Count >= 2) parts.Add(points.ToArray());
            points.Clear();
        }
        static double Number(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture,
            out var n) && double.IsFinite(n) ? n : throw new InvalidDataException("Track number");
        if (format is 0 or 1)
        {
            using var stream = new MemoryStream(bytes);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = DeviceTracks.MaxBytes
            });
            var doc = XDocument.Load(reader);
            if (doc.Root?.Name.LocalName != (format == 0 ? "kml" : "gpx")) throw new InvalidDataException("Track XML");
            foreach (var element in doc.Descendants())
            {
                var name = element.Name.LocalName;
                if (format == 1 && name is "trkseg" or "rte")
                {
                    foreach (var p in element.Elements().Where(p => p.Name.LocalName == (name == "rte" ? "rtept" : "trkpt")))
                        Add(Number((string?)p.Attribute("lon")), Number((string?)p.Attribute("lat")));
                    End();
                }
                if (format == 0 && name == "LineString")
                {
                    foreach (var block in element.Elements().Where(p => p.Name.LocalName == "coordinates"))
                        foreach (var pair in block.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var fields = pair.Split(',');
                            if (fields.Length is < 2 or > 3) throw new InvalidDataException("KML coordinates");
                            Add(Number(fields[0]), Number(fields[1]));
                        }
                    End();
                }
                if (format == 0 && name == "Track")
                {
                    foreach (var p in element.Elements().Where(p => p.Name.LocalName == "coord"))
                    {
                        var fields = p.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                        if (fields.Length is < 2 or > 3) throw new InvalidDataException("KML gx:coord");
                        Add(Number(fields[0]), Number(fields[1]));
                    }
                    End();
                }
            }
        }
        else if (format == 2)
        {
            using var text = new StringReader(new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'));
            var index = text.ReadLine() switch
            {
                "lat,lon,ts,sat" => 0,
                "time,lat,lon,alt_m,speed_mps,satellites" => 1,
                _ => throw new InvalidDataException("CSV header")
            };
            bool blank = false;
            while (text.ReadLine() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line)) { blank = true; continue; }
                var fields = line.Split(',');
                if (blank || fields.Length != (index == 0 ? 4 : 6)) throw new InvalidDataException("CSV columns");
                Add(Number(fields[index + 1]), Number(fields[index]));
            }
        }
        else if (format == 3)
        {
            var arduino = bytes.AsSpan().StartsWith("TRK1"u8);
            if (!arduino && !bytes.AsSpan().StartsWith("TMTRK1"u8)) throw new InvalidDataException("BIN header");
            int start = arduino ? 4 : 6, stride = arduino ? 16 : 20;
            if ((bytes.Length - start) % stride != 0) throw new InvalidDataException("Truncated BIN");
            for (int offset = start; offset < bytes.Length; offset += stride)
            {
                if (!arduino && (bytes[offset + 17] & ~3) != 0) throw new InvalidDataException("BIN flags");
                int pos = offset + (arduino ? 0 : 4);
                Add(BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos + 4)) / 1e7,
                    BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos)) / 1e7);
            }
        }
        End();
        if (parts.Count == 0) throw new InvalidDataException("No track segments");
        return parts;
    }
}
