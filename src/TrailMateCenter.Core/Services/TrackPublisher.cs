using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed class TrackPublisher(ManagementSession session, string directory)
{
    private readonly List<TrackDirectory> _targets = [];
    private string Journal(DeviceAuthor author) => Path.Combine(directory, author.Fingerprint + ".json");

    private FileStream Lock(DeviceAuthor author)
    {
        Directory.CreateDirectory(directory);
        return new FileStream(Journal(author) + ".lock", FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
    }

    private TrackPlan? Load(DeviceAuthor author)
    {
        var path = Journal(author);
        if (!File.Exists(path)) return null;
        var plan = JsonSerializer.Deserialize<TrackPlan>(File.ReadAllBytes(path));
        if (plan == null || author != plan.Author) throw new InvalidDataException("Track author or generation changed");
        plan.Verify();
        return plan;
    }

    private TrackPlan Save(TrackPlan plan)
    {
        plan.Verify();
        var path = Journal(plan.Author);
        using (var file = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, plan);
            file.Flush(true);
        }
        File.Move(path + ".tmp", path, true);
        return plan;
    }

    private string Source(TrackPlan plan) => Path.Combine(directory, Convert.ToHexString(plan.FileHash) + ".kml");

    public byte[] ReadSource(TrackPlan plan)
    {
        plan.Verify();
        var data = File.ReadAllBytes(Source(plan));
        if (data.Length != plan.FileLength || !plan.FileHash.SequenceEqual(SHA256.HashData(data)))
            throw new InvalidDataException("Saved KML changed");
        return data;
    }

    public async Task<TrackPlan> SignAsync(RouteDocument route, bool consent,
        IProgress<TransferProgress>? progress, CancellationToken token)
    {
        if (!consent) throw new InvalidOperationException("Confirm local signing");
        var caps = await session.DiscoverAsync(token);
        if (!new[] { 1, 2, 32, 33, 35, 96 }.All(caps.Operations.Contains)) throw new NotSupportedException("HostLink 96");
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var guard = Lock(author);
        var old = Load(author);
        if (old?.Pending == true) throw new InvalidOperationException("Check previous publication");
        var plan = old?.Phase == TrackPhase.Signing ? old : route.CreatePlan(author);
        var record = ManagementWire.DecodeTrackFile(plan.Manifest);
        var content = route.Bytes.ToArray();
        if (!SHA256.HashData(content).SequenceEqual(plan.FileHash) || plan.Title != route.Title ||
            (string)record[10]! != route.Description) throw new InvalidOperationException("Resume original route");
        var path = Source(plan);
        await File.WriteAllBytesAsync(path + ".tmp", content, token);
        File.Move(path + ".tmp", path, true);
        Save(plan);
        var upload = new DeviceUpload(session);
        await upload.UploadAsync(3, plan.KmlUpload, content, plan.FileHash, progress, token);
        await upload.UploadAsync(4, plan.ManifestUpload, plan.Manifest, SHA256.HashData(plan.Manifest), progress, token);
        if (await DeviceAuthor.ProveAsync(session, token) != author) throw new InvalidOperationException("Author changed");
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed.TotalSeconds < 90)
        {
            object?[] response;
            try
            {
                response = await TransferRequests.Request(session, 96,
                    [plan.Operation, plan.KmlUpload, plan.ManifestUpload, author.Generation, null], token, 0);
            }
            catch (ManagementException e) when (e.Status == 5) { await Task.Delay(500, token); continue; }
            if (response is [byte[] waiting, 0, null, null, 0, null] && waiting.SequenceEqual(plan.Operation))
            {
                await Task.Delay(500, token);
                continue;
            }
            if (response is not [byte[] id, 1, byte[] obj, byte[] revision, 1, byte[] signature] ||
                !id.SequenceEqual(plan.Operation) || !obj.SequenceEqual(plan.ObjectId) || !revision.SequenceEqual(plan.Revision))
                throw new InvalidDataException("Invalid signing response");
            return Save(plan with { Phase = TrackPhase.Signed, Signature = signature });
        }
        throw new TimeoutException("Track signature not confirmed");
    }

    public async Task<IReadOnlyList<TrackDirectory>> DirectoriesAsync(CancellationToken token)
    {
        _targets.Clear();
        var result = new List<TrackDirectory>();
        for (int index = 0; index < 8; index++)
        {
            var page = await TransferRequests.Request(session, 89, [index], token, 30);
            if (page is not [var next, object?[] rows] || rows.Length > 1 ||
                next != null && (next is not int cursor || cursor != index + 1 || cursor > 7 || rows.Length != 1))
                throw new InvalidDataException("Track directory cursor");
            if (rows.Length == 1)
            {
                if (rows[0] is not object?[] row || row is not [byte[] address, byte[] key, byte[] epoch, string name,
                    int ready, int limit, int chunk, int queries] || key.Length != 64 || epoch.Length != 16 ||
                    epoch.All(x => x == 0) || string.IsNullOrWhiteSpace(name) || Encoding.UTF8.GetByteCount(name) > 40 ||
                    name.Any(char.IsControl) || ready is not (0 or 1) ||
                    (ready == 0 ? limit != 0 || chunk != 0 || queries != 0 :
                        limit is < 1 or > DeviceTracks.MaxBytes || chunk is < 1 or > 1024 || queries is < 1 or > 32))
                    throw new InvalidDataException("Track directory");
                byte[] prefix = SHA256.HashData("lxmf.delivery"u8)[..10];
                if (!address.SequenceEqual(SHA256.HashData((byte[])[.. prefix, .. SHA256.HashData(key)[..16]])[..16]))
                    throw new InvalidDataException("Track directory identity");
                var target = new TrackDirectory(name, Convert.ToHexString(address), Convert.ToHexString(epoch), limit);
                if (result.Any(d => d.Delivery == target.Delivery)) throw new InvalidDataException("Duplicate directory");
                if (ready == 1) result.Add(target);
            }
            if (next == null)
            {
                _targets.AddRange(result);
                return result;
            }
        }
        throw new InvalidDataException("Track directory overflow");
    }

    private static bool Matches(object?[] row, TrackPlan plan, TrackDirectory target) =>
        row[0] is byte[] id && id.SequenceEqual(plan.Operation) &&
        row[1] is byte[] obj && obj.SequenceEqual(plan.ObjectId) &&
        row[2] is byte[] rev && rev.SequenceEqual(plan.Revision) &&
        TransferRequests.Unsigned(row[3]) == plan.Author.Generation && row[4] is 1 &&
        row[5] is byte[] destination && Convert.ToHexString(destination) == target.Delivery &&
        row[6] is byte[] epoch && Convert.ToHexString(epoch) == target.Epoch;

    public async Task<TrackPlan> PublishAsync(TrackPlan reviewed, TrackDirectory target, bool consent, CancellationToken token)
    {
        if (!consent || !_targets.Contains(target)) throw new InvalidOperationException("Review directory");
        var caps = await session.DiscoverAsync(token);
        if (!caps.Operations.Contains(48) || !caps.Operations.Contains(83)) throw new NotSupportedException("HostLink 48/83");
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var guard = Lock(author);
        var plan = Load(author);
        if (plan == null || plan.Phase != TrackPhase.Signed || reviewed.Id != plan.Id ||
            !reviewed.Revision.SequenceEqual(plan.Revision) || target.MaxBytes < plan.FileLength)
            throw new InvalidOperationException("Review the signed revision again");
        token.ThrowIfCancellationRequested();
        plan = Save(plan with { Phase = TrackPhase.Submitted, Directory = target });
        var reply = await TransferRequests.Request(session, 83, [plan.Operation,plan.ObjectId,plan.Revision,
            author.Generation,1,Convert.FromHexString(target.Delivery),Convert.FromHexString(target.Epoch)], token, 90);
        if (reply.Length != 8 || !Matches(reply, plan, target) || reply[7] is not 1)
            throw new InvalidDataException("Unconfirmed track submission");
        return Save(plan with { Phase = TrackPhase.Admitted });
    }

    public async Task<TrackPlan?> CheckAsync(CancellationToken token, TrackPlan? stop = null)
    {
        var author = await DeviceAuthor.ProveAsync(session, token);
        using var guard = Lock(author);
        var plan = Load(author);
        if (plan == null || !plan.Pending) return plan;
        if (stop != null && stop.Id != plan.Id) throw new InvalidOperationException("Track task changed");
        var row = await TransferRequests.Request(session, stop == null ? 48 : 50, [plan.Operation, author.Generation, 1], token);
        if (row.Length != 14 || plan.Directory == null || !Matches(row, plan, plan.Directory) ||
            row[7] is not byte[] file || !file.SequenceEqual(plan.FileHash) || row[8] is not int size ||
            size != plan.FileLength || row[9] is not int offset || offset < 0 || offset > size ||
            row[10] is not int phase || phase is < 0 or > 6 || phase == 0 && offset != 0 ||
            phase is 2 or 3 or 4 && offset != size || row[12] is not byte[] fingerprint ||
            Convert.ToHexString(fingerprint) != author.Fingerprint || row[13] is not (0 or 1))
            throw new InvalidDataException("Track publication evidence");
        ulong sequence = TransferRequests.Unsigned(row[11]);
        if (sequence == 0 || sequence < plan.Sequence) throw new InvalidDataException("Track job sequence");
        return Save(plan with { Sequence = sequence, Phase = (TrackPhase)((int)TrackPhase.Accepted + phase) });
    }
}
