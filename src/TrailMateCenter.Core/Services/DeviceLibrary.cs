using System.Text;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record RadioPeer(uint Node, string Address, string Name, string ShortName, string Alias, int Flags,
    uint LastSeen, int Channel, int Hops, int? LatE7, int? LonE7, int? Rssi10, int? Snr10)
{
    public bool Contact => (Flags & 1) != 0;
    public bool Ignored => (Flags & 2) != 0;
    public string Key => Address.Length == 0 ? Node.ToString("X8") : Address;
    public string Label => $"{(Contact ? "★ " : "")}{(Ignored ? "× " : "")}{Alias} {Name} {ShortName} · {Key}";
    public string Location => LatE7.HasValue ? $"{LatE7 / 1e7:F6}, {LonE7 / 1e7:F6}" : "—";
}

public sealed record RadioThread(int Index, int Channel, uint Peer, string Destination, string Name, uint Updated, int Unread)
{
    public string Label => $"CH {Channel} · {Name} · {(Destination.Length > 0 ? Destination : Peer.ToString("X8"))} ({Unread})";
}

public sealed record RadioMessage(uint From, uint Id, uint Timestamp, int State, int? LatE7, int? LonE7, string Text, string? Lxmf)
{
    public string Label => $"{(Timestamp == 0 ? "—" : DateTimeOffset.FromUnixTimeSeconds(Timestamp).ToLocalTime().ToString("g"))} · {From:X8} · {Text}";
}

public sealed class DeviceLibrary(ManagementSession session)
{
    private sealed record Binding(byte[] Store, byte[] Context, int Protocol);
    private Binding? _binding;
    private readonly List<RadioThread> _threads = [];
    public int Protocol => _binding?.Protocol ?? 0;
    public IReadOnlyList<RadioThread> Threads => _threads;
    private static uint U32(object? n) => checked((uint)TransferRequests.Unsigned(n));
    private static readonly UTF8Encoding Utf8 = new(false, true);

    private async Task<Binding> Context(CancellationToken token)
    {
        var row = await TransferRequests.Request(session, 112, [], token);
        if (row is not [1, byte[] store, byte[] context, int protocol, _, _, _, _] ||
            store.Length != 16 || context.Length != 16 || store.All(b => b == 0) || protocol is not (1 or 2 or 4))
            throw new InvalidDataException("Chat context");
        return new(store, context, protocol);
    }

    private static void Check(Binding expected, Binding current)
    {
        if (expected.Protocol != current.Protocol || !expected.Store.SequenceEqual(current.Store) ||
            !expected.Context.SequenceEqual(current.Context)) throw new InvalidDataException("Chat context changed");
    }

    private static void ValidatePair(object? lat, object? lon)
    {
        if (lat == null && lon == null) return;
        if (lat is not int y || lon is not int x || Math.Abs((long)y) > 900000000 || Math.Abs((long)x) > 1800000000)
            throw new InvalidDataException("Coordinates");
    }

    public async Task<IReadOnlyList<RadioPeer>> RefreshAsync(IProgress<int>? progress, CancellationToken token)
    {
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 112, 115, 116, 117 }.All(caps.Operations.Contains))
            throw new NotSupportedException("HostLink 115–117");
        var binding = await Context(token);
        var peers = new List<RadioPeer>();
        var keys = new HashSet<string>();
        for (int i = 0; ; i++)
        {
            var page = await TransferRequests.Request(session, 115, [binding.Store, binding.Context, i], token);
            if (page is not [int cursor, var value] || cursor != i) throw new InvalidDataException("Peer cursor");
            if (value == null) break;
            if (i >= 65535 || value is not object?[] row ||
                row is not [var node, byte[] address, string name, string shortName, string alias,
                    int flags, var lastSeen, int channel, int hops, var lat, var lon, var rssi, var snr] ||
                flags is < 0 or > 3 || channel is < 0 or > 255 || hops is < 0 or > 255 ||
                address.Length > 64 || binding.Protocol == 4 && address.Length != 16 ||
                rssi is not (null or int) || snr is not (null or int)) throw new InvalidDataException("Peer row");
            ValidatePair(lat, lon);
            var item = new RadioPeer(U32(node), Convert.ToHexString(address), name, shortName, alias, flags, U32(lastSeen),
                channel, hops, (int?)lat, (int?)lon, (int?)rssi, (int?)snr);
            if (!keys.Add(item.Key)) throw new InvalidDataException("Peer list changed");
            peers.Add(item);
            progress?.Report(peers.Count);
        }
        var threads = new List<RadioThread>();
        int? count = null;
        var seen = new HashSet<(int, uint, string)>();
        for (int i = 0; ; i++)
        {
            var page = await TransferRequests.Request(session, 116, [binding.Store, binding.Context, i], token);
            if (page is not [int cursor, int total, var value] || cursor != i || total is < 0 or > 65535 ||
                total < i || count.HasValue && count != total) throw new InvalidDataException("Conversation cursor");
            count = total;
            if (total == i && value == null) break;
            if (i >= total || value is not object?[] row ||
                row is not [int channel, var peer, byte[] destination, string name, var stamp, int unread] ||
                channel is < 0 or > 255 || unread < 0 || destination.Length is not (0 or 16) ||
                destination.Length != 0 && binding.Protocol != 4) throw new InvalidDataException("Conversation");
            var thread = new RadioThread(i, channel, U32(peer), Convert.ToHexString(destination), name, U32(stamp), unread);
            if (!seen.Add((thread.Channel, thread.Peer, thread.Destination))) throw new InvalidDataException("Conversation changed");
            threads.Add(thread);
            progress?.Report(peers.Count + threads.Count);
        }
        Check(binding, await Context(token));
        _binding = binding;
        _threads.Clear();
        _threads.AddRange(threads);
        return peers;
    }

    public async Task<(int Total, IReadOnlyList<RadioMessage> Rows)> HistoryAsync(RadioThread thread, int offset,
        int? expectedTotal, CancellationToken token)
    {
        var binding = _binding ?? throw new InvalidOperationException("Refresh first");
        if (offset < 0 || !_threads.Contains(thread)) throw new InvalidDataException("Conversation selection");
        Check(binding, await Context(token));
        var result = new List<RadioMessage>();
        int? count = expectedTotal;
        while (result.Count < 32 && (!count.HasValue || offset < count))
        {
            byte[]? data = null;
            int at = 0;
            (uint From, uint Id, uint Time, int State, int? Lat, int? Lon, string? Lxmf)? metadata = null;
            do
            {
                var page = await TransferRequests.Request(session, 117,
                    [binding.Store, binding.Context, thread.Index, thread.Channel, thread.Peer,
                    Convert.FromHexString(thread.Destination), thread.Updated, offset, at], token);
                if (page is not [int cursor, int total, var value] || cursor != offset || total < offset ||
                    count.HasValue && count != total) throw new InvalidDataException("History changed");
                count = total;
                if (offset == total && at == 0 && value == null) return (total, result);
                if (offset >= total || value is not object?[] row ||
                    row is not [var from, var id, var time, int state, var lat, var lon, int size, int start, byte[] chunk, var lxmf] ||
                    state is < 0 or > 4 || size is < 0 or > 65535 || start != at || chunk.Length > 300 ||
                    at + chunk.Length > size || chunk.Length == 0 && size > 0 || lxmf is not (null or byte[] { Length: 32 }))
                    throw new InvalidDataException("History chunk");
                ValidatePair(lat, lon);
                var header = (U32(from), U32(id), U32(time), state, (int?)lat, (int?)lon,
                    lxmf is byte[] hash ? Convert.ToHexString(hash) : null);
                metadata ??= header;
                data ??= new byte[size];
                if (metadata.Value != header || data.Length != size) throw new InvalidDataException("History metadata changed");
                chunk.CopyTo(data, at);
                at += chunk.Length;
            } while (at < data.Length);
            var m = metadata.Value;
            result.Add(new(m.From, m.Id, m.Time, m.State, m.Lat, m.Lon, Utf8.GetString(data), m.Lxmf));
            offset++;
        }
        Check(binding, await Context(token));
        return (count ?? 0, result);
    }
}
