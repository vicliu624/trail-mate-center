using System.Security.Cryptography;
using System.Text;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record CacheEntry(string Id, ulong Generation, string Name, int State, int? LatitudeE7,
    int? LongitudeE7, string? Author, string? BaseHash, uint Latest, uint Confirmed, int Flags)
{
    public string Label => $"{Name} · {Id[..8]} · v{Generation}";
    public bool Located => LatitudeE7.HasValue && LongitudeE7.HasValue;
}

public sealed record CacheDraft(CacheEntry Entry, string Description, string Hint, int DifficultyX2, int TerrainX2, int Size);

public sealed class DeviceCaches(ManagementSession session)
{
    private DeviceAuthor? _author;
    private readonly HashSet<CacheEntry> _known = [];

    private static void Text(string value, int max, bool multiline = false)
    {
        if (new UTF8Encoding(false, true).GetByteCount(value) > max || value.Any(c =>
            c is '\ufffe' or '\uffff' || char.IsControl(c) && !(multiline && c is '\t' or '\n')))
            throw new InvalidDataException("Geocache text");
    }

    private static string? Hex(object? value, int length) => value switch
    {
        null => null,
        byte[] bytes when bytes.Length == length => Convert.ToHexString(bytes),
        _ => throw new InvalidDataException("Geocache metadata")
    };

    private static (int?, int?) Coordinates(object? latitude, object? longitude)
    {
        if (latitude == null && longitude == null) return (null, null);
        if (latitude is not int lat || longitude is not int lon || lat is < -900000000 or > 900000000 ||
            lon is < -1800000000 or >= 1800000000) throw new InvalidDataException("Geocache coordinates");
        return (lat, lon);
    }

    private static CacheEntry Parse(object?[] row)
    {
        if (row is not [byte[] id, var version, var author, string name, int state, var lat, var lon, var hash,
            object?[] publication] || id.Length != 16 || state is < 0 or > 2 ||
            publication is not [var latest, var confirmed, int flags] || flags is < 0 or > 15)
            throw new InvalidDataException("Geocache row");
        ulong generation = TransferRequests.Unsigned(version);
        uint current = checked((uint)TransferRequests.Unsigned(latest));
        uint accepted = checked((uint)TransferRequests.Unsigned(confirmed));
        if (generation == 0 || accepted > current) throw new InvalidDataException("Geocache version");
        Text(name, 96);
        var (y, x) = Coordinates(lat, lon);
        return new(Convert.ToHexString(id), generation, name, state, y, x, Hex(author, 64), Hex(hash, 32),
            current, accepted, flags);
    }

    public async Task<IReadOnlyList<CacheEntry>> ListAsync(CancellationToken token)
    {
        _known.Clear();
        var author = await DeviceAuthor.ProveAsync(session, token);
        var entries = new List<CacheEntry>();
        var seen = new HashSet<string>();
        ulong? generation = null;
        while (true)
        {
            int cursor = entries.Count;
            var row = await TransferRequests.Request(session, 64, [cursor, generation, author.Generation], token, 30);
            if (row is not [var version, int index, var count, var raw] || index != cursor)
                throw new InvalidDataException("Geocache cursor");
            var size = checked((uint)TransferRequests.Unsigned(count));
            ulong next = TransferRequests.Unsigned(version);
            generation ??= next;
            if (next != generation || (raw == null) != (size <= index))
                throw new InvalidDataException("Geocache catalog changed");
            if (raw == null) break;
            var item = Parse(raw as object?[] ?? throw new InvalidDataException());
            if (!seen.Add(item.Id)) throw new InvalidDataException("Duplicate geocache");
            entries.Add(item);
        }
        _author = author;
        _known.UnionWith(entries);
        return entries;
    }

    public bool Editable(CacheEntry item) => _known.Contains(item) && _author != null &&
        (item.Author == null || item.Author == _author.PublicKey);

    public async Task<CacheDraft> ReadAsync(CacheEntry item, CancellationToken token)
    {
        if (!_known.Contains(item) || _author == null) throw new InvalidOperationException("Refresh geocaches");
        byte[] id = Convert.FromHexString(item.Id);
        int offset = 0;
        byte[]? bytes = null;
        do
        {
            var row = await TransferRequests.Request(session, 65, [id, offset, 320,
                offset == 0 ? 0UL : item.Generation, _author.Generation], token, 30);
            if (row is not [byte[] echo, var version, int length, int start, byte[] part] ||
                !id.SequenceEqual(echo) || TransferRequests.Unsigned(version) != item.Generation ||
                start != offset || length is < 1 or > 32768 || part.Length is < 1 or > 320 ||
                offset + part.Length > length || bytes != null && length != bytes.Length)
                throw new InvalidDataException("Geocache draft changed");
            bytes ??= new byte[length];
            part.CopyTo(bytes, offset);
            offset += part.Length;
        } while (offset < bytes.Length);
        if (ManagementWire.DecodeDraft(bytes) is not object?[] data ||
            data is not [var key, var hash, object?[] fields, var generation] ||
            Hex(key, 64) != item.Author || Hex(hash, 32) != item.BaseHash ||
            TransferRequests.Unsigned(generation) != item.Generation ||
            fields is not [int state, var lat, var lon, string name, string description, string hint,
                int difficulty, int terrain, int size] || state != item.State || name != item.Name ||
            Coordinates(lat, lon) != (item.LatitudeE7, item.LongitudeE7) ||
            difficulty is < 2 or > 10 || terrain is < 2 or > 10 || size is < 0 or > 5)
            throw new InvalidDataException("Geocache draft mismatch");
        Text(description, 2048, true);
        Text(hint, 512, true);
        return new(item, description, hint, difficulty, terrain, size);
    }

    public async Task<CacheDraft> NewAsync(CancellationToken token)
    {
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 1, 2, 32, 33, 35, 66 }.All(caps.Operations.Contains))
            throw new NotSupportedException("HostLink CacheDraftPut");
        var current = await DeviceAuthor.ProveAsync(session, token);
        if (_author != null && current != _author)
            throw new InvalidOperationException("Geocache author changed");
        _author = current;
        _known.RemoveWhere(entry => entry.Generation == 0);
        var entry = new CacheEntry(Convert.ToHexString(RandomNumberGenerator.GetBytes(16)), 0, "", 0,
            null, null, null, null, 0, 0, 0);
        _known.Add(entry);
        return new(entry, "", "", 2, 2, 0);
    }

    public Task SaveAsync(CacheDraft original, string name, string description, string hint,
        byte[] operation, CancellationToken token) =>
        SaveEditAsync(original, original with
        {
            Entry = original.Entry with { Name = name },
            Description = description,
            Hint = hint
        }, operation, null, token);

    public async Task SaveEditAsync(CacheDraft original, CacheDraft edit, byte[] operation,
        Action? beforeTransfer, CancellationToken token)
    {
        var item = original.Entry;
        var value = edit.Entry;
        if (value != (item with { Name = value.Name, State = value.State, LatitudeE7 = value.LatitudeE7, LongitudeE7 = value.LongitudeE7 }) ||
            value.State is < 0 or > 2 || edit.DifficultyX2 is < 2 or > 10 ||
            edit.TerrainX2 is < 2 or > 10 || edit.Size is < 0 or > 5)
            throw new InvalidDataException("Geocache fields");
        Coordinates(value.LatitudeE7, value.LongitudeE7);
        Text(value.Name, 96);
        Text(edit.Description, 2048, true);
        Text(edit.Hint, 512, true);
        if (!Editable(item) || await DeviceAuthor.ProveAsync(session, token) != _author)
            throw new InvalidOperationException("Geocache author changed");
        var id = Convert.FromHexString(item.Id);
        var next = checked(item.Generation + 1);
        var source = ManagementWire.EncodeDraft(null, null, new object?[] { value.State, value.LatitudeE7,
            value.LongitudeE7, value.Name, edit.Description, edit.Hint, edit.DifficultyX2, edit.TerrainX2, edit.Size }, next);
        token.ThrowIfCancellationRequested();
        beforeTransfer?.Invoke();
        await new DeviceUpload(session).UploadAsync(2, operation, source, SHA256.HashData(source), null, token);
        var receipt = await TransferRequests.Request(session, 66, [operation, id, item.Generation, _author!.Generation], token, 90);
        if (receipt is not [byte[] echo, byte[] key, var updated] || !echo.SequenceEqual(operation) ||
            !id.SequenceEqual(key) || TransferRequests.Unsigned(updated) != next)
            throw new InvalidDataException("Geocache save not confirmed");
        _known.Remove(item);
    }
}
