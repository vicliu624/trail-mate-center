using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record PackageTask(DeviceAuthor Actor, string Archive, string ObjectId, string Revision, byte[] Operation,
    byte[] Query, byte[] Kml, byte[] Signed, byte[]? Index, byte[]? Mapping, byte[][] Resources, InstallState State)
{
    public string Target => "/routes/p-" + Revision + ".kml";
}

public sealed class TrackPackageInstaller(ManagementSession session, string directory)
{
    private string PathFor(DeviceAuthor actor) => Path.Combine(directory, actor.Fingerprint + ".json");

    private FileStream Lease(DeviceAuthor actor)
    {
        Directory.CreateDirectory(directory);
        return new FileStream(PathFor(actor) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private PackageTask Save(PackageTask task)
    {
        var path = PathFor(task.Actor);
        using (var stream = new FileStream(path + ".new", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, task);
            stream.Flush(true);
        }
        File.Move(path + ".new", path, true);
        return task;
    }

    private PackageTask? Load(DeviceAuthor actor)
    {
        var path = PathFor(actor);
        if (!File.Exists(path)) return null;
        var task = JsonSerializer.Deserialize<PackageTask>(File.ReadAllBytes(path)) ?? throw new InvalidDataException();
        if (task.Actor.PublicKey != actor.PublicKey || task.Archive.Length != 64 ||
            task.ObjectId.Length != 64 || task.Revision.Length != 64 || task.Resources.Length > 64 ||
            (task.Index == null) != (task.Mapping == null) || !Enum.IsDefined(task.State))
            throw new InvalidDataException("Package checkpoint");
        var seen = new HashSet<string>();
        void Check(byte[] id)
        {
            if (id.Length != 16 || id.All(b => b == 0) || !seen.Add(Convert.ToHexString(id)))
                throw new InvalidDataException("Package upload ID");
        }
        Check(task.Operation);
        Check(task.Query);
        Check(task.Kml);
        Check(task.Signed);
        if (task.Index != null) { Check(task.Index); Check(task.Mapping!); }
        foreach (var id in task.Resources) Check(id);
        return task;
    }

    private static byte[] Id() => RandomNumberGenerator.GetBytes(16);

    private async Task<PackageTask> PollAsync(PackageTask task, DeviceAuthor actor, bool query, CancellationToken token)
    {
        byte[] request = query ? task.Query : task.Operation;
        byte[] obj = Convert.FromHexString(task.ObjectId);
        byte[] revision = Convert.FromHexString(task.Revision);
        object?[] args = query ? [request, actor.Generation, obj, revision] :
            [request, task.Kml, task.Signed, actor.Generation, null, task.Mapping, obj, revision];
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalMinutes < 15)
        {
            object?[] row;
            try { row = await TransferRequests.Request(session, query ? 101 : 100, args, token, 0); }
            catch (ManagementException ex) when (ex.Status == 5)
            {
                await Task.Delay(500, token);
                continue;
            }
            if (row is not [byte[] echo, int state, var key, var hash, var path] || !echo.SequenceEqual(request) ||
                state < 0 || state > (query ? 2 : 1)) throw new InvalidDataException("Package response");
            if (state == 0)
            {
                if (key != null || hash != null || path != null) throw new InvalidDataException("Pending package");
                await Task.Delay(500, token);
                continue;
            }
            if (key is not byte[] match || !match.SequenceEqual(obj) || hash is not byte[] digest ||
                !digest.SequenceEqual(revision) || path is not string installed || installed != task.Target)
                throw new InvalidDataException("Package proof mismatch");
            return Save(task with { State = state == 1 ? InstallState.Installed : InstallState.Missing });
        }
        throw new TimeoutException("Package result unconfirmed");
    }

    public async Task<PackageTask?> CheckAsync(CancellationToken token)
    {
        var actor = await DeviceAuthor.ProveAsync(session, token);
        using var lease = Lease(actor);
        var saved = Load(actor);
        return saved == null ? null : await PollAsync(saved, actor, true, token);
    }

    public async Task<PackageTask> InstallAsync(TrackArchive archive, bool consent,
        IProgress<TransferProgress>? progress, CancellationToken token)
    {
        if (!consent) throw new InvalidOperationException("Review the package first");
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 1, 2, 32, 33, 35, 100, 101 }.All(caps.Operations.Contains))
            throw new NotSupportedException("HostLink 100/101");
        var actor = await DeviceAuthor.ProveAsync(session, token);
        using var lease = Lease(actor);
        var previous = Load(actor);
        if (previous?.State == InstallState.Submitted) throw new InvalidOperationException("Check package status first");
        if (previous?.State == InstallState.Uploading && previous.Archive != archive.Digest)
            throw new InvalidOperationException("Resume the original ZIP or check package status");
        var task = previous is { State: InstallState.Uploading or InstallState.Missing } && previous.Archive == archive.Digest
            ? previous : new PackageTask(actor, archive.Digest, archive.ObjectId, archive.Revision, Id(), Id(), Id(), Id(),
                archive.Index == null ? null : Id(), archive.Index == null ? null : Id(),
                archive.Files.Select(_ => Id()).ToArray(), InstallState.Uploading);
        if (task.Actor != actor || task.Revision != archive.Revision || task.ObjectId != archive.ObjectId ||
            (task.Index == null) != (archive.Index == null) || task.Resources.Length != archive.Files.Count)
            throw new InvalidDataException("Package owner or input changed");
        Save(task with { State = InstallState.Uploading });
        var transfer = new DeviceUpload(session);
        Task Send(int kind, byte[] id, byte[] data) =>
            transfer.UploadAsync(kind, id, data, SHA256.HashData(data), progress, token);
        await Send(3, task.Kml, archive.Kml);
        await Send(11, task.Signed, archive.Signed);
        if (archive.Index != null)
        {
            await Send(8, task.Index!, archive.Index);
            var slots = new byte[archive.Files.Count * 16];
            for (int i = 0; i < archive.Files.Count; i++)
            {
                if (archive.Files[i] is not { } data) continue;
                task.Resources[i].CopyTo(slots, i * 16);
                await Send(9, task.Resources[i], data);
            }
            await Send(10, task.Mapping!, ManagementWire.EncodeDraft(1, task.Index!, slots));
        }
        if (await DeviceAuthor.ProveAsync(session, token) != actor) throw new InvalidOperationException("Device changed");
        token.ThrowIfCancellationRequested();
        task = Save(task with { State = InstallState.Submitted });
        var result = await PollAsync(task, actor, false, token);
        return await PollAsync(result, actor, true, token);
    }
}
