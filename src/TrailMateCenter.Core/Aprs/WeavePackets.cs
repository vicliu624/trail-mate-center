using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TrailMateCenter.Aprs;

public sealed record WeavePacket(string Origin, string Call, string Line, double? Latitude, double? Longitude)
{
    public bool Located => Latitude.HasValue && Longitude.HasValue;
    public string Label => $"{Origin} · {Line}";
}

public static class WeavePackets
{
    private static readonly Regex Position = new(
        @"^(\d{2})(\d{2}\.\d{2})([NS]).(\d{3})(\d{2}\.\d{2})([EW]).", RegexOptions.CultureInvariant);

    public static uint Crc(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320u : 0);
        }
        return ~crc;
    }

    public static WeavePacket Parse(string origin, string line)
    {
        int separator = line.IndexOf('>');
        int payload = line.IndexOf(':');
        if (line.Length > 510 || separator is < 1 or > 9 || payload <= separator + 1 ||
            line.IndexOfAny(['\r', '\n', '\0']) >= 0 ||
            line[..payload].Any(c => c < 33 || c > 126)) throw new InvalidDataException("TNC2");
        var call = line[..separator];
        var info = line[(payload + 1)..];
        int start = info.FirstOrDefault() switch
        {
            '!' or '=' => 1,
            '/' or '@' => 8,
            ';' when info.Length >= 18 && info[10] == '*' => 18,
            ')' when info.IndexOf('!') is >= 4 and <= 10 => info.IndexOf('!') + 1,
            _ => -1
        };
        double? latitude = null, longitude = null;
        if (start >= 0 && info.Length >= start + 19 && Position.Match(info[start..]) is { Success: true } m)
        {
            double Field(int index) => double.Parse(m.Groups[index].Value, CultureInfo.InvariantCulture);
            var lat = Field(1) + Field(2) / 60;
            var lon = Field(4) + Field(5) / 60;
            if (Field(2) < 60 && Field(5) < 60 && lat <= 90 && lon <= 180)
            {
                latitude = m.Groups[3].Value == "S" ? -lat : lat;
                longitude = m.Groups[6].Value == "W" ? -lon : lon;
            }
        }
        var display = new StringBuilder();
        foreach (char c in line)
            if (c is >= ' ' and <= '~') display.Append(c);
            else display.Append($"\\x{(int)c:X2}");
        return new(origin, call, display.ToString(), latitude, longitude);
    }

    public static async Task<IReadOnlyList<WeavePacket>> ImportAsync(Stream input, CancellationToken token)
    {
        var packets = new List<WeavePacket>();
        var data = new byte[888];
        ulong sequence = 0, lastId = 0;
        while (true)
        {
            int count = await input.ReadAtLeastAsync(data, data.Length, false, token);
            if (count == 0) break;
            if (count != 888 || packets.Count == 1000 || !data.AsSpan().StartsWith("WVK1"u8) ||
                data[4] != 1 || data[5] is not (1 or 2) || data[6] > 7 || data[7] > 3 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(884)) != Crc(data.AsSpan(0, 884)))
                throw new InvalidDataException($"WVK1 #{packets.Count + 1}");
            var next = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(8));
            var id = BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(16));
            int size = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(40));
            int frame = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(42));
            if (next <= sequence || id <= lastId || BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(24)) == 0 ||
                size is 0 or > 510 || frame > 330 || frame > 0 && data[5] != 1 ||
                data.AsSpan(44 + size, 510 - size).ContainsAnyExcept((byte)0) ||
                data.AsSpan(554 + frame, 330 - frame).ContainsAnyExcept((byte)0))
                throw new InvalidDataException("WVK1 record");
            sequence = next;
            lastId = id;
            packets.Add(Parse(data[5] == 1 ? "Weave RF" : "Weave IS", Encoding.Latin1.GetString(data, 44, size)));
        }
        packets.Reverse();
        return packets;
    }
}
