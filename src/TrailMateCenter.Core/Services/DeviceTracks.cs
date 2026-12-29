using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record DeviceTrack(uint Media, string Name, int Format, ulong Size, bool Recording)
{
    public string Label => $"{Name} · {Size:N0} B{(Recording ? " · REC" : "")}";
    public bool CanRead => !Recording && Size is > 0 and <= DeviceTracks.MaxBytes &&
        Encoding.UTF8.GetByteCount(Name) <= 117;
}

public sealed record TransferProgress(int Operation, int Offset, int Total);

internal static class TransferRequests
{
    // Busy is an explicit refusal. Never replay a write after transport loss.
    internal static async Task<object?[]> Request(ManagementSession session, int op, object?[] body,
        CancellationToken token, int busySeconds = 10)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                return await session.RequestAsync(op, body, token) as object?[] ??
                    throw new InvalidDataException($"HostLink {op}");
            }
            catch (ManagementException ex) when (ex.Status == 5 && clock.Elapsed.TotalSeconds < busySeconds)
            {
                await Task.Delay(100, token);
            }
        }
    }

    internal static ulong Unsigned(object? number) => number switch
    {
        int v when v >= 0 => (ulong)v,
        ulong v => v,
        _ => throw new InvalidDataException("Unsigned integer")
    };
}

public sealed class DeviceTracks(ManagementSession session)
{
    public const int MaxBytes = 8 * 1024 * 1024;
    private byte[]? _pendingRelease;
    public bool ReleasePending => _pendingRelease != null;

    private static void CheckFile(string name, int format)
    {
        var expected = Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".kml" => 0,
            ".gpx" => 1,
            ".csv" => 2,
            ".bin" => 3,
            _ => -1
        };
        if (expected < 0 || expected != format || Encoding.UTF8.GetByteCount(name) > 127 ||
            name.Any(c => c < 32 || c is '/' or '\\' or ':') ||
            name.Equals("active.bin", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Track name or format");
    }

    public async Task<IReadOnlyList<DeviceTrack>> ListAsync(CancellationToken token)
    {
        var entries = new List<DeviceTrack>();
        uint? media = null;
        int position = 0;
        while (true)
        {
            object? cursor = media == null ? null : new object[] { media.Value, position };
            var page = await TransferRequests.Request(session, 80, [cursor], token);
            if (page is not [var rawMedia, var next, var entry]) throw new InvalidDataException("Track catalog");
            uint current = checked((uint)TransferRequests.Unsigned(rawMedia));
            if (media != null && current != media) throw new InvalidDataException("Track storage changed");
            media = current;
            if (next == null && entry == null) return entries;
            if (next is not int p || p <= position || p % 32 != 0 || p > 128 * 1024 * 1024)
                throw new InvalidDataException("Track catalog cursor");
            position = p;
            if (entry == null) continue;
            if (entry is not object?[] row || row is not [string name, int format, var size, int recording] ||
                recording is not (0 or 1)) throw new InvalidDataException("Track catalog entry");
            CheckFile(name, format);
            entries.Add(new(current, name, format, TransferRequests.Unsigned(size), recording == 1));
        }
    }

    public async Task ReleaseAsync(CancellationToken token)
    {
        if (_pendingRelease is not { } id) return;
        if ((await TransferRequests.Request(session, 88, [id], token)).Length != 0)
            throw new InvalidDataException("Snapshot release");
        _pendingRelease = null;
    }

    public async Task<byte[]> DownloadAsync(DeviceTrack track, IProgress<TransferProgress>? progress, CancellationToken token)
    {
        CheckFile(track.Name, track.Format);
        if (!track.CanRead) throw new InvalidOperationException("Track unavailable");
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 81, 86, 87 }.All(caps.Operations.Contains)) throw new NotSupportedException("Track snapshot");
        await ReleaseAsync(token);
        var id = RandomNumberGenerator.GetBytes(16);
        var length = (int)track.Size;
        bool ready = false;
        try
        {
            var idle = Stopwatch.StartNew();
            int built = 0;
            while (true)
            {
                var status = await TransferRequests.Request(session, 86,
                    [id, track.Media, track.Name, length, track.Format], token, 20);
                if (status is not [byte[] echo, int state, int done, int size, int format] ||
                    !echo.SequenceEqual(id) || size != length || format != track.Format ||
                    done < built || done > length || state is not (1 or 3))
                    throw new InvalidDataException("Track snapshot build");
                if (done > built) idle.Restart();
                built = done;
                progress?.Report(new(86, done, length));
                if (state == 3)
                {
                    if (done != length) throw new InvalidDataException("Incomplete track snapshot");
                    ready = true;
                    break;
                }
                if (idle.Elapsed.TotalSeconds >= 20) throw new TimeoutException("Track snapshot");
                await Task.Delay(100, token);
            }
            var data = new byte[length];
            byte[]? digest = null;
            for (int offset = 0; offset < length;)
            {
                var response = await TransferRequests.Request(session, 81, [id, offset, 320, digest], token);
                if (response is not [byte[] echo, int size, byte[] hash, int format, byte[] bytes, int start] ||
                    !echo.SequenceEqual(id) || size != length || hash.Length != 32 || format != track.Format ||
                    start != offset || bytes.Length is < 1 or > 320 || bytes.Length > length - offset ||
                    digest != null && !hash.SequenceEqual(digest)) throw new InvalidDataException("Track snapshot chunk");
                digest ??= hash;
                bytes.CopyTo(data, offset);
                offset += bytes.Length;
                progress?.Report(new(81, offset, length));
            }
            token.ThrowIfCancellationRequested();
            if (!SHA256.HashData(data).SequenceEqual(digest!)) throw new InvalidDataException("Track SHA-256");
            return data;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try
            {
                if (!ready) await session.RequestAsync(87, [id], cleanup.Token);
                else if (caps.Operations.Contains(88))
                {
                    _pendingRelease = id;
                    await ReleaseAsync(cleanup.Token);
                }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or TimeoutException or InvalidDataException)
            {
                // Keep the verified download and allow explicit retry of a pending release.
            }
        }
    }
}
