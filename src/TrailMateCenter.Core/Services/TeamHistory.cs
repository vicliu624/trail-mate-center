using System.Buffers.Binary;
using System.Text;

namespace TrailMateCenter.Services;

public sealed record TeamRecord(bool Incoming, uint Timestamp, uint Peer, string Kind, string Text,
    int? LatitudeE7, int? LongitudeE7)
{
    public bool Located => LatitudeE7 != null;
    public string Label => $"{(Timestamp == 0 ? "—" : DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToLocalTime().ToString("g"))} · " +
        $"{(Incoming ? "←" : "→")} {Peer:X8} · {Kind} {Text}";
}

public static class TeamHistory
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private const int Maximum = 256 * 1024;

    public static async Task<(string Team, IReadOnlyList<TeamRecord> Rows)> ReadAsync(
        ManagementSession session, IProgress<int>? progress, CancellationToken token)
    {
        var caps = await session.DiscoverAsync(token);
        if (!caps.Operations.Contains(112) || !caps.Operations.Contains(118))
            throw new NotSupportedException("HostLink 118");
        var info = await TransferRequests.Request(session, 112, [], token);
        if (info is not [1, byte[] store, byte[] context, _, _, _, _, object?[] active] ||
            store.Length != 16 || context.Length != 16 || active is not [byte[] team, var round, 2] ||
            team.Length != 8 || team.All(b => b == 0)) throw new InvalidOperationException("No active Team");
        uint generation = checked((uint)TransferRequests.Unsigned(round));
        byte[]? file = null;
        int offset = 0;
        uint media = 0;
        do
        {
            var reply = await TransferRequests.Request(session, 118,
                [store, context, team, generation, offset, file?.Length ?? 0, media], token);
            if (reply is not [byte[] echo, var securityRound, int cursor, int total, var card, byte[] chunk] ||
                !echo.SequenceEqual(team) || TransferRequests.Unsigned(securityRound) != generation ||
                cursor != offset || total is < 0 or > Maximum || chunk.Length > 300 ||
                chunk.Length == 0 && total != 0 || offset + chunk.Length > total)
                throw new InvalidDataException("Team log chunk");
            var current = checked((uint)TransferRequests.Unsigned(card));
            if (file != null && (media != current || file.Length != total))
                throw new InvalidDataException("Team log changed");
            media = current;
            file ??= new byte[total];
            chunk.CopyTo(file, offset);
            offset += chunk.Length;
            progress?.Report(total == 0 ? 100 : offset * 100 / total);
        } while (offset < file.Length);
        token.ThrowIfCancellationRequested();
        return (Convert.ToHexString(team), Parse(file));
    }

    public static IReadOnlyList<TeamRecord> Parse(ReadOnlySpan<byte> source)
    {
        if (source.Length > Maximum) throw new InvalidDataException("Team log size");
        var entries = new List<TeamRecord>();
        while (!source.IsEmpty)
        {
            if (source.Length < 16 || !source.StartsWith("CH"u8) || source[2] is not (1 or 2) || source[3] > 1)
                throw new InvalidDataException("Team log header");
            var header = source[2] == 1 ? 16 : 20;
            if (source.Length < header) throw new InvalidDataException("Team log truncated");
            byte type = header == 16 ? (byte)1 : source[12];
            uint timestamp = BinaryPrimitives.ReadUInt32LittleEndian(source[4..]);
            uint peer = BinaryPrimitives.ReadUInt32LittleEndian(source[8..]);
            int length = BinaryPrimitives.ReadUInt16LittleEndian(source[(header - 4)..]);
            if (length > source.Length - header) throw new InvalidDataException("Team log truncated");
            var payload = source.Slice(header, length);
            if (type == 1)
                entries.Add(new(source[3] != 0, timestamp, peer, "", Utf8.GetString(payload), null, null));
            else
            {
                int start = type == 2 ? 0 : 1;
                int textOffset = type == 2 ? 19 : 14;
                if (type is not (2 or 3) || payload.Length < textOffset ||
                    BinaryPrimitives.ReadUInt16LittleEndian(payload[(textOffset - 2)..]) != length - textOffset)
                    throw new InvalidDataException("Team payload");
                int lat = BinaryPrimitives.ReadInt32LittleEndian(payload[start..]);
                int lon = BinaryPrimitives.ReadInt32LittleEndian(payload[(start + 4)..]);
                if (lat is < -900000000 or > 900000000 || lon is < -1800000000 or > 1800000000)
                    throw new InvalidDataException("Team coordinates");
                var kind = type == 2 ? "GPS" : payload[0] switch
                {
                    1 => "RallyTo",
                    2 => "MoveTo",
                    3 => "Hold",
                    _ => throw new InvalidDataException("Team command")
                };
                entries.Add(new(source[3] != 0, timestamp, peer, kind, Utf8.GetString(payload[textOffset..]), lat, lon));
            }
            source = source[(header + length)..];
        }
        entries.Reverse();
        return entries;
    }
}
