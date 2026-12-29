using System.Diagnostics;
using System.Security.Cryptography;

namespace TrailMateCenter.Services;

public sealed class DeviceUpload(ManagementSession session)
{
    public async Task UploadAsync(int kind, byte[] id, byte[] source, byte[] hash,
        IProgress<TransferProgress>? progress, CancellationToken token)
    {
        if (id.Length != 16 || id.All(b => b == 0) || source.Length is 0 or > DeviceTracks.MaxBytes ||
            !SHA256.HashData(source).SequenceEqual(hash)) throw new InvalidDataException("Upload binding");
        var length = source.Length;
        (int Limit, int Offset, bool Sealed) Status(object?[] row)
        {
            if (row is not [byte[] echo, int limit, int offset, int state] || !echo.SequenceEqual(id) ||
                limit is < 1 or > 320 || offset < 0 || offset > length || state is not (0 or 1) ||
                state == 1 && offset != length) throw new InvalidDataException("Upload status");
            return (limit, offset, state == 1);
        }
        var current = Status(await TransferRequests.Request(session, 32, [id, kind, length, hash], token, 30));
        progress?.Report(new(32, current.Offset, length));
        while (current.Offset < length)
        {
            var end = Math.Min(length, current.Offset + current.Limit);
            current = Status(await TransferRequests.Request(session, 33,
                [id, current.Offset, source[current.Offset..end]], token));
            if (current.Offset != end || current.Sealed) throw new InvalidDataException("Chunk acknowledgement");
            progress?.Report(new(33, end, length));
        }
        var clock = Stopwatch.StartNew();
        while (!current.Sealed)
        {
            progress?.Report(new(35, length, length));
            current = Status(await TransferRequests.Request(session, 35, [id], token, 900));
            if (current.Offset != length) throw new InvalidDataException("Incomplete upload");
            if (!current.Sealed)
            {
                if (clock.Elapsed.TotalMinutes >= 15) throw new TimeoutException("Upload validation");
                await Task.Delay(100, token);
            }
        }
    }
}
