using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TrailMateCenter.Services;

public sealed record ChatOperation(string Store, string Owner, string Id, string TextHash,
    DateTimeOffset Created, string Target, ChatReceipt? Receipt)
{
    public string Label => $"{Created.ToLocalTime():MM-dd HH:mm:ss} · {Target} · {Id[..8]}";
}

public enum Submission { Reserved, Submitted, Rejected, Uncertain }
public enum Delivery { Unknown, Queued, Sent, Delivered, Failed }
public sealed record ChatReceipt(Submission Submission, Delivery Delivery, uint Revision, int Failure, string? Reference);

public sealed class ManagedChat(ManagementSession session, string directory)
{
    private byte[]? _store, _context, _team;
    public int Protocol { get; private set; }
    public int MaxBytes { get; private set; }
    public string? Team => _team == null ? null : Convert.ToHexString(_team);
    private string Folder => Path.Combine(directory, Convert.ToHexString(_store!));

    public async Task<IReadOnlyList<ChatOperation>> LoadAsync(CancellationToken token)
    {
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 112, 113, 114 }.All(caps.Operations.Contains))
            throw new NotSupportedException("HostLink Chat");
        var body = await session.RequestAsync(112, [], token);
        if (body is not object?[] row || row is not [1, byte[] store, byte[] context, int protocol,
                int limit, int slots, 15, var team] || store.Length != 16 || store.All(b => b == 0) ||
            context.Length != 16 || protocol is not (1 or 2 or 4) || limit is < 1 or > 256 || slots is < 1 or > 16)
            throw new InvalidDataException("ChatCapabilities");
        byte[]? activeTeam = null;
        if (team != null)
        {
            if (team is not object?[] teamRow || teamRow is not [byte[] teamId, var round, 2] ||
                teamId.Length != 8 || teamId.All(b => b == 0) || round is not (int or ulong) ||
                Convert.ToUInt64(round) > uint.MaxValue) throw new InvalidDataException("Team");
            activeTeam = teamId;
        }
        _store = store;
        _context = context;
        _team = activeTeam;
        Protocol = protocol;
        MaxBytes = limit;
        return History();
    }

    public IReadOnlyList<ChatOperation> History()
    {
        if (_store == null || !Directory.Exists(Folder)) return [];
        var history = new List<ChatOperation>();
        foreach (var file in Directory.EnumerateFiles(Folder, "*.json"))
        {
            var intent = JsonSerializer.Deserialize<ChatOperation>(File.ReadAllBytes(file));
            if (intent == null || intent.Store != Convert.ToHexString(_store) ||
                intent.Id?.Length != 32 || intent.Id != Path.GetFileNameWithoutExtension(file) ||
                intent.Owner?.Length != 32 || intent.TextHash?.Length != 64)
                throw new InvalidDataException("Chat journal");
            history.Add(intent);
        }
        return history.OrderByDescending(i => i.Created).ToArray();
    }

    private void Persist(ChatOperation intent, bool replace)
    {
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, intent.Id + ".json");
        var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, intent);
            stream.Flush(true);
        }
        File.Move(temp, file, replace);
    }

    public async Task<ChatOperation> SendAsync(int kind, int channel, string destination, string text, CancellationToken token)
    {
        if (_store == null || _context == null) throw new InvalidOperationException("ChatCapabilities");
        var raw = new UTF8Encoding(false, true).GetBytes(text);
        if (raw.Length == 0 || raw.Length > MaxBytes || text.Contains('\0'))
            throw new ArgumentException($"UTF-8: 1–{MaxBytes} B");
        byte[] target = kind switch
        {
            0 when Protocol is 1 or 2 => [],
            1 when Protocol is 1 or 4 => Convert.FromHexString(destination.Trim()),
            2 when _team != null => _team,
            _ => throw new NotSupportedException("Chat target")
        };
        if (kind == 2) channel = 2;
        if (channel < 0 || (kind != 2 && channel >= (Protocol == 2 ? 8 : 2)) ||
            kind == 1 && (target.Length != (Protocol == 1 ? 4 : 16) || target.All(b => b == 0)))
            throw new ArgumentException("Chat target");
        var operation = RandomNumberGenerator.GetBytes(16);
        var intent = new ChatOperation(Convert.ToHexString(_store), Convert.ToHexString(session.Owner),
            Convert.ToHexString(operation), Convert.ToHexString(SHA256.HashData(raw)), DateTimeOffset.UtcNow,
            $"{Protocol}/{channel}/{kind}/{Convert.ToHexString(target)}", null);
        token.ThrowIfCancellationRequested();
        // A durable lookup key must exist even when the first write loses its reply.
        // Recovery never needs the plaintext and never submits another operation.
        Persist(intent, false);
        var reply = await session.RequestAsync(113,
            [new object[] { _store, _context }, operation, new object[] { Protocol, channel, kind, target }, text], token);
        return SaveReceipt(intent, reply);
    }

    public async Task<ChatOperation?> RecoverAsync(ChatOperation intent, CancellationToken token)
    {
        await LoadAsync(token);
        if (intent.Store != Convert.ToHexString(_store!) || intent.Id.Length != 32 ||
            intent.Owner.Length != 32) throw new InvalidDataException("Chat operation store");
        var reply = await session.RequestAsync(114,
            [_store, Convert.FromHexString(intent.Owner), Convert.FromHexString(intent.Id)], token);
        if (reply is not object?[] row) throw new InvalidDataException("ChatSendGet");
        if (row is [1, null]) return null;
        if (row is not [0, var receipt]) throw new InvalidDataException("ChatSendGet");
        return SaveReceipt(intent, receipt);
    }

    private ChatOperation SaveReceipt(ChatOperation intent, object? body)
    {
        if (body is not object?[] row || row is not [byte[] id, byte[] owner, byte[] hash, int submission,
            var reference, int delivery, var revision, int failure] ||
            Convert.ToHexString(id) != intent.Id || Convert.ToHexString(owner) != intent.Owner ||
            Convert.ToHexString(hash) != intent.TextHash || submission is < 0 or > 3 ||
            reference is not (null or byte[] { Length: 16 }) || delivery is < 0 or > 4 ||
            revision is not (int or ulong) || Convert.ToUInt64(revision) > uint.MaxValue ||
            failure is < 0 or > 65535) throw new InvalidDataException("Chat receipt");
        var updated = intent with
        {
            Receipt = new((Submission)submission, (Delivery)delivery,
            Convert.ToUInt32(revision), failure, reference is byte[] bytes ? Convert.ToHexString(bytes) : null)
        };
        Persist(updated, true);
        return updated;
    }
}
