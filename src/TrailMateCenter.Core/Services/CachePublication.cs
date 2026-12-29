using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record CacheDirectory(string Name, string Delivery, string Epoch, string PublicKey)
{
    public string Label => $"{Name} · {Delivery}";
}

public enum CachePhase { Preparing, Persisting, Waiting, Confirmed, Stopped, Failed, Stopping, Submitted, Admitted }
public sealed record CacheJob(string Author, string Operation, string Draft, string Directory, uint Revision,
    CachePhase Phase, string? CacheId = null, string? RevisionHash = null, string? Error = null)
{
    public bool Terminal => Phase is CachePhase.Confirmed or CachePhase.Stopped;
}

public sealed record CacheReview(DeviceAuthor Author, CacheDirectory Directory, CacheDraft Snapshot,
    string Operation, string ContentHash, uint From, uint To, long Start, int LifetimeMs)
{
    public bool Expired => Stopwatch.GetElapsedTime(Start).TotalMilliseconds >= LifetimeMs;
}

public sealed class CachePublication(ManagementSession session, string folder)
{
    private CacheReview? _prepared;
    private readonly Dictionary<string, CacheDirectory> _verified = new();
    private static uint U32(object? v) => checked((uint)TransferRequests.Unsigned(v));

    private static byte[] Destination(string aspect, byte[] publicKey)
    {
        var prefix = SHA256.HashData(Encoding.UTF8.GetBytes(aspect))[..10];
        return SHA256.HashData((byte[])[.. prefix, .. SHA256.HashData(publicKey)[..16]])[..16];
    }

    public async Task<IReadOnlyList<CacheDirectory>> DirectoriesAsync(CancellationToken token)
    {
        _verified.Clear();
        _prepared = null;
        var found = new Dictionary<string, CacheDirectory>();
        for (int offset = 0; offset <= 4; offset++)
        {
            var reply = await TransferRequests.Request(session, 70, [offset], token, 30);
            if (reply is not [int cursor, int count, var value] || cursor != offset ||
                count is < 0 or > 4 || (value == null) != (offset >= count)) throw new InvalidDataException("Directory page");
            if (value == null)
            {
                foreach (var entry in found) _verified.Add(entry.Key, entry.Value);
                return found.Values.ToArray();
            }
            if (value is not object?[] row || row is not [byte[] delivery, byte[] discovery, byte[] key,
                byte[] epoch, var sequence, string name, int flags, int maxItems, var age] ||
                key.Length != 64 || epoch.Length != 16 || flags is < 0 or > 3 || maxItems is < 0 or > 255 ||
                name.Any(char.IsControl) || Encoding.UTF8.GetByteCount(name) > 40 ||
                !delivery.SequenceEqual(Destination("lxmf.delivery", key)) ||
                !discovery.SequenceEqual(Destination("trailmate.geocache.directory", key)))
                throw new InvalidDataException("Directory identity");
            _ = TransferRequests.Unsigned(sequence);
            _ = TransferRequests.Unsigned(age);
            if ((flags & 1) == 0) continue;
            string address = Convert.ToHexString(delivery);
            if (maxItems == 0 || !found.TryAdd(address, new(name, address, Convert.ToHexString(epoch),
                Convert.ToHexString(key)))) throw new InvalidDataException("Directory capabilities");
        }
        throw new InvalidDataException("Too many directories");
    }

    private string PathFor(DeviceAuthor author) => Path.Combine(folder, author.Fingerprint + ".json");

    private FileStream Lease(DeviceAuthor author)
    {
        Directory.CreateDirectory(folder);
        return new FileStream(PathFor(author) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private CacheJob? Read(DeviceAuthor author)
    {
        var path = PathFor(author);
        if (!File.Exists(path)) return null;
        var current = JsonSerializer.Deserialize<CacheJob>(File.ReadAllBytes(path));
        if (current == null || current.Author != author.PublicKey || current.Operation.Length != 32 ||
            current.Revision == 0 || !Enum.IsDefined(current.Phase)) throw new InvalidDataException("Publication checkpoint");
        return current;
    }

    private CacheJob Write(DeviceAuthor author, CacheJob job)
    {
        var path = PathFor(author);
        using (var output = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(output, job);
            output.Flush(true);
        }
        File.Move(path + ".new", path, true);
        return job;
    }

    public async Task<CacheReview> PrepareAsync(CacheDraft draft, CacheDirectory target, CancellationToken token)
    {
        _prepared = null;
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 1, 2, 48, 67, 68, 70 }.All(caps.Operations.Contains)) throw new NotSupportedException("Cache publication");
        var item = draft.Entry;
        if (item.Generation == 0 || !item.Located || string.IsNullOrWhiteSpace(item.Name) ||
            _verified.GetValueOrDefault(target.Delivery) != target)
            throw new InvalidOperationException("Select a saved, named draft with coordinates and a verified directory");
        var author = await DeviceAuthor.ProveAsync(session, token);
        if (item.Author != null && item.Author != author.PublicKey) throw new InvalidOperationException("Draft author changed");
        using var lease = Lease(author);
        if (Read(author) is { Terminal: false }) throw new InvalidOperationException("Check previous publication");
        var bytes = ManagementWire.EncodeDraft(item.Author == null ? null : Convert.FromHexString(item.Author),
            item.BaseHash == null ? null : Convert.FromHexString(item.BaseHash),
            new object?[] { item.State, item.LatitudeE7, item.LongitudeE7, item.Name, draft.Description,
                draft.Hint, draft.DifficultyX2, draft.TerrainX2, draft.Size }, item.Generation);
        var hash = SHA256.HashData(bytes);
        var operation = RandomNumberGenerator.GetBytes(16);
        var start = Stopwatch.GetTimestamp();
        while (true)
        {
            var sent = Stopwatch.GetTimestamp();
            object?[] result;
            try
            {
                result = await TransferRequests.Request(session, 67,
                    [Convert.FromHexString(item.Id), item.Generation, Convert.FromHexString(target.Delivery),
                    author.Generation, operation], token, 0);
            }
            catch (ManagementException ex) when (ex.Status == 5 && Stopwatch.GetElapsedTime(start).TotalSeconds < 90)
            {
                await Task.Delay(500, token);
                continue;
            }
            if (result is not [byte[] echo, byte[] id, var gen, byte[] key, byte[] delivery, byte[] epoch,
                byte[] digest, var from, var to, int remaining] || !operation.SequenceEqual(echo) ||
                Convert.ToHexString(id) != item.Id || TransferRequests.Unsigned(gen) != item.Generation ||
                Convert.ToHexString(key) != author.PublicKey || Convert.ToHexString(delivery) != target.Delivery ||
                Convert.ToHexString(epoch) != target.Epoch || !hash.SequenceEqual(digest) || remaining is < 1 or > 120000 ||
                U32(to) == 0 || U32(from) > 0 && item.BaseHash == null ||
                (U32(to) != U32(from) && (ulong)U32(to) != (ulong)U32(from) + 1))
                throw new InvalidDataException("Cache preparation binding");
            var review = new CacheReview(author, target, draft, Convert.ToHexString(operation), Convert.ToHexString(hash),
                U32(from), U32(to), sent, remaining);
            if (review.Expired) throw new TimeoutException("Cache preparation expired");
            return _prepared = review;
        }
    }

    public async Task<CacheJob> CommitAsync(CacheReview review, bool consent, CancellationToken token)
    {
        if (!consent || review != _prepared || review.Expired) throw new InvalidOperationException("Prepare and confirm again");
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var lease = Lease(author);
        if (review != _prepared || review.Author != author || review.Expired || Read(author) is { Terminal: false })
            throw new InvalidOperationException("Publication changed");
        var item = review.Snapshot.Entry;
        token.ThrowIfCancellationRequested();
        _prepared = null;
        var job = Write(author, new(author.PublicKey, review.Operation, item.Id, review.Directory.Delivery,
            review.To, CachePhase.Submitted));
        var result = await TransferRequests.Request(session, 68, [Convert.FromHexString(review.Operation),
            Convert.FromHexString(review.ContentHash), author.Generation], token, 90);
        if (result is not [byte[] op, byte[] id, var gen, byte[] directory, byte[] digest, var version, 1] ||
            Convert.ToHexString(op) != job.Operation || Convert.ToHexString(id) != job.Draft ||
            TransferRequests.Unsigned(gen) != item.Generation || Convert.ToHexString(directory) != job.Directory ||
            Convert.ToHexString(digest) != review.ContentHash || U32(version) != job.Revision)
            throw new InvalidDataException("Unconfirmed admission");
        return Write(author, job with { Phase = CachePhase.Admitted });
    }

    public async Task<CacheJob?> CheckAsync(CancellationToken token, CacheJob? stop = null)
    {
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var lease = Lease(author);
        var job = Read(author);
        if (job == null || job.Terminal) return job;
        if (stop != null && stop != job) throw new InvalidOperationException("Publication changed");
        var reply = await TransferRequests.Request(session, stop == null ? 48 : 50,
            [Convert.FromHexString(job.Operation), author.Generation], token, 90);
        if (reply is not [byte[] echo, int phase, var id, var hash, var version, var durable, var transmitted, var error] ||
            Convert.ToHexString(echo) != job.Operation || phase is < 0 or > 6 || U32(version) != job.Revision ||
            (id == null) != (hash == null) || id is not (null or byte[] { Length: 32 }) ||
            hash is not (null or byte[] { Length: 32 }) || durable is not (null or 0 or 1) ||
            transmitted is not (null or 0 or 1) || transmitted is 1 && durable is 0 ||
            error != null && (error is not string text || text.Length == 0 || Encoding.UTF8.GetByteCount(text) > 128) ||
            phase is 2 or 3 or 4 && (id == null || durable is not 1) ||
            phase == 3 && (transmitted is not 1 || error != null))
            throw new InvalidDataException("Publication evidence");
        var cache = id is byte[] key ? Convert.ToHexString(key) : job.CacheId;
        var revision = hash is byte[] digest ? Convert.ToHexString(digest) : job.RevisionHash;
        if (job.CacheId != null && (cache != job.CacheId || revision != job.RevisionHash))
            throw new InvalidDataException("Publication mismatch");
        return Write(author, job with { Phase = (CachePhase)phase, CacheId = cache, RevisionHash = revision, Error = error as string });
    }
}
