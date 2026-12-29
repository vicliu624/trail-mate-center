using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed class DeviceConfiguration
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly ManagementSession _session;
    private readonly byte[] _baseHash;
    private readonly string[] _lines;
    private readonly string _newline;
    public IReadOnlyList<Setting> Settings { get; }

    // Structural edits retain the hash of the original device snapshot, so
    // optimistic concurrency still applies after reordering or adding rows.
    public DeviceConfiguration Reshape(IEnumerable<Setting> fields) =>
        new(_session, ConfigurationArchive.Document(fields, false), _baseHash);

    public sealed class Setting(string key, string type, string original)
    {
        public string Key { get; } = key;
        public string Type { get; } = type;
        public string Original { get; } = original;
        public string Value { get; set; } = original;
        public bool Editable => Key is not ("document.kind" or "schema.version") &&
            Type is "str" or "b64" or "enum" or "u8" or "i8" or "u16" or "i32" or "u32" or "bool" or "f32";
    }

    private DeviceConfiguration(ManagementSession session, byte[] data, byte[] hash)
    {
        _session = session;
        _baseHash = hash;
        var text = Utf8.GetString(data);
        _newline = text.Contains("\r\n") ? "\r\n" : "\n";
        _lines = text.Split(_newline);
        var lines = _lines.AsSpan(0, _lines.Length - (text.EndsWith('\n') ? 1 : 0));
        if (lines.Length is < 4 or > 386 || lines[0] != "TMSET7" || lines[^1] != "END" ||
            text.Contains('\0')) throw new InvalidDataException("TMSET7");
        var fields = new Dictionary<string, Setting>();
        foreach (var line in lines[1..^1])
        {
            var match = Regex.Match(line, @"^([A-Za-z0-9_.-]+)=([A-Za-z0-9]+):([^\r\n]*)\z");
            var key = match.Groups[1].Value;
            if (!match.Success || Utf8.GetByteCount(line) >= 384 ||
                !fields.TryAdd(key, new Setting(key, match.Groups[2].Value, match.Groups[3].Value)))
                throw new InvalidDataException("TMSET7 record");
        }
        if (fields.GetValueOrDefault("schema.version")?.Value != "7" ||
            fields.GetValueOrDefault("document.kind")?.Value != "working")
            throw new InvalidDataException("TMSET7 working document required");
        Settings = fields.Values.ToArray();
    }

    private static async Task<object?[]> Request(ManagementSession session, int op, object?[] args, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return await session.RequestAsync(op, args, token) as object?[] ?? throw new InvalidDataException();
            }
            catch (ManagementException ex) when (ex.Status == 5 && timer.Elapsed.TotalSeconds < 15)
            {
                await Task.Delay(100, token);
            }
        }
    }

    public static async Task<DeviceConfiguration> ReadAsync(ManagementSession session, CancellationToken token)
    {
        byte[]? hash = null, data = null;
        int offset = 0;
        do
        {
            var response = await Request(session, 17, [offset, 320, hash], token);
            if (response is not [int start, int total, byte[] digest, byte[] chunk] ||
                start != offset || total is < 1 or > 32768 || digest.Length != 32 ||
                chunk.Length is < 1 or > 320 || offset + chunk.Length > total)
                throw new InvalidDataException("Invalid snapshot chunk");
            data ??= new byte[total];
            hash ??= digest;
            if (total != data.Length || !hash.SequenceEqual(digest))
                throw new InvalidDataException("Snapshot changed");
            chunk.CopyTo(data, offset);
            offset += chunk.Length;
        } while (offset < data.Length);
        if (!SHA256.HashData(data).SequenceEqual(hash)) throw new InvalidDataException("Snapshot hash mismatch");
        return new DeviceConfiguration(session, data, hash);
    }

    public byte[] Prepare()
    {
        var lines = _lines.ToArray();
        for (int i = 0; i < Settings.Count; i++)
        {
            var field = Settings[i];
            if (field.Original == field.Value) continue;
            string value = field.Value ?? "";
            if (!field.Editable || value.IndexOfAny(['\r', '\n', '\0']) >= 0)
                throw new InvalidDataException(field.Key);
            var line = $"{field.Key}={field.Type}:{value}";
            if (Utf8.GetByteCount(line) >= 384) throw new InvalidDataException(field.Key);
            lines[i + 1] = line;
        }
        var result = Utf8.GetBytes(string.Join(_newline, lines));
        if (result.Length > 32768) throw new InvalidDataException("TMSET7 > 32768");
        return result;
    }

    public async Task<bool> CommitAsync(byte[] reviewedHash, IProgress<int>? progress, CancellationToken token)
    {
        var data = Prepare();
        var hash = SHA256.HashData(data);
        if (!hash.SequenceEqual(reviewedHash) || hash.SequenceEqual(_baseHash))
            throw new InvalidOperationException("Review configuration changes");
        var caps = await _session.DiscoverAsync(token);
        if (caps.Schema != 7 || !new[] { 17, 20, 21, 32, 33, 36 }.All(caps.Operations.Contains))
            throw new NotSupportedException("TMSET7");
        var id = RandomNumberGenerator.GetBytes(16);
        void Check(object?[] result, int offset, int phase)
        {
            if (result is not [byte[] echo, int size, int end, int state] || !id.SequenceEqual(echo) ||
                size is < 1 or > 384 || end != offset || state != phase)
                throw new InvalidDataException("Invalid upload receipt");
        }
        var status = await Request(_session, 32, [id, 1, data.Length, hash], token);
        bool submitted = false;
        try
        {
            Check(status, 0, 0);
            int offset = 0;
            while (offset < data.Length)
            {
                int end = Math.Min(data.Length, offset + Math.Min(320, (int)status[1]!));
                status = await Request(_session, 33, [id, offset, data[offset..end]], token);
                Check(status, end, 0);
                offset = end;
                progress?.Report(offset * 100 / data.Length);
            }
            Check(await Request(_session, 20, [id], token), data.Length, 1);
            token.ThrowIfCancellationRequested();
            submitted = true;
            object?[] receipt;
            try { receipt = await Request(_session, 21, [id, _baseHash], token); }
            catch (ManagementException) { submitted = false; throw; }
            if (receipt is not [byte[] echo, byte[] saved, int restart] || restart is < 0 or > 1 ||
                !id.SequenceEqual(echo) || !hash.SequenceEqual(saved))
                throw new InvalidDataException("Invalid commit receipt");
            return restart == 1;
        }
        finally
        {
            // Never discard staging after a lost commit reply. The device may have committed.
            if (!submitted && !_session.Lifetime.IsCancellationRequested)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try { await _session.RequestAsync(36, [id], cleanup.Token); }
                catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException) { }
            }
        }
    }
}
