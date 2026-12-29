using System.Security.Cryptography;
using System.Text.Json;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public enum InstallState { Uploading, Submitted, Installed, Missing, Rejected, Discarded }
public sealed record RouteCheckpoint(byte[] Id, byte[] Hash, int Length, DeviceAuthor Author, InstallState State)
{
    public string DevicePath => "/routes/" + Convert.ToHexString(Hash).ToLowerInvariant() + ".kml";
}

public sealed class RouteInstaller(ManagementSession session, string folder)
{
    private string Journal(DeviceAuthor author) => Path.Combine(folder, author.Fingerprint + ".json");

    private FileStream Acquire(DeviceAuthor author)
    {
        Directory.CreateDirectory(folder);
        return new FileStream(Journal(author) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private RouteCheckpoint? Load(DeviceAuthor author)
    {
        string path = Journal(author);
        if (!File.Exists(path)) return null;
        var saved = JsonSerializer.Deserialize<RouteCheckpoint>(File.ReadAllBytes(path));
        if (saved == null || saved.Author.PublicKey != author.PublicKey || saved.Id?.Length != 16 ||
            saved.Id.All(x => x == 0) || saved.Hash?.Length != 32 || saved.Length is < 1 or > DeviceTracks.MaxBytes ||
            !Enum.IsDefined(saved.State)) throw new InvalidDataException("Route journal");
        return saved;
    }

    private RouteCheckpoint Save(RouteCheckpoint record)
    {
        var path = Journal(record.Author);
        using (var stream = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, record);
            stream.Flush(true);
        }
        File.Move(path + ".new", path, true);
        return record;
    }

    private async Task<RouteCheckpoint> SubmitAsync(int op, RouteCheckpoint record, DeviceAuthor author,
        CancellationToken token)
    {
        var reply = await TransferRequests.Request(session, op, [record.Id, record.Hash, record.Length, author.Generation], token);
        if (reply is not [byte[] id, byte[] hash, int size, string path, int state] ||
            !record.Id.SequenceEqual(id) || !record.Hash.SequenceEqual(hash) || size != record.Length ||
            path != record.DevicePath || state < 0 || state > (op == 85 ? 1 : 2))
            throw new InvalidDataException("Route receipt");
        return Save(record with
        {
            State = state switch
            {
                0 => InstallState.Submitted,
                1 => InstallState.Installed,
                _ => InstallState.Missing
            }
        });
    }

    public async Task<RouteCheckpoint> InstallAsync(byte[] source, IProgress<TransferProgress>? progress,
        CancellationToken token)
    {
        var content = source.ToArray();
        await Task.Run(() => TrackGeometry.Read(content, 0), token);
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 1, 2, 32, 33, 35, 85, 95 }.All(caps.Operations.Contains))
            throw new NotSupportedException("Route installation");
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var lease = Acquire(author);
        var saved = Load(author);
        if (saved?.State == InstallState.Submitted) throw new InvalidOperationException("Check installation status");
        var hash = SHA256.HashData(content);
        var record = saved?.State == InstallState.Uploading ? saved :
            Save(new(RandomNumberGenerator.GetBytes(16), hash, content.Length, author, InstallState.Uploading));
        if (record.Author != author || record.Length != content.Length || !record.Hash.SequenceEqual(hash))
            throw new InvalidOperationException("Resume the original KML upload or discard it first");
        await new DeviceUpload(session).UploadAsync(3, record.Id, content, hash, progress, token);
        if (await DeviceAuthor.ProveAsync(session, token) != author) throw new InvalidOperationException("Author changed");
        token.ThrowIfCancellationRequested();
        record = Save(record with { State = InstallState.Submitted });
        try { return await SubmitAsync(85, record, author, token); }
        catch (ManagementException ex) when (ex.Status is >= 1 and <= 10)
        {
            Save(record with { State = InstallState.Rejected });
            throw;
        }
    }

    public async Task<RouteCheckpoint?> CheckAsync(CancellationToken token)
    {
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var lease = Acquire(author);
        var saved = Load(author);
        if (saved == null || saved.State is InstallState.Uploading or InstallState.Discarded or InstallState.Rejected)
            return saved;
        return await SubmitAsync(95, saved, author, token);
    }

    public async Task DiscardAsync(CancellationToken token)
    {
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var lease = Acquire(author);
        var saved = Load(author);
        if (saved == null || saved.Author != author || saved.State != InstallState.Uploading)
            throw new InvalidOperationException("No matching paused upload");
        var result = await TransferRequests.Request(session, 37, [saved.Id, 3, saved.Length, saved.Hash], token);
        if (result.Length != 0) throw new InvalidDataException("Cleanup receipt");
        Save(saved with { State = InstallState.Discarded });
    }
}
