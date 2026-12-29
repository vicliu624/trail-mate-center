using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.ViewModels;

namespace TrailMateCenter.Tests;

public sealed class TrackPublisherTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _author = RandomNumberGenerator.GetBytes(64);
    private readonly byte[] _directory = RandomNumberGenerator.GetBytes(64);
    private readonly byte[] _epoch = RandomNumberGenerator.GetBytes(16);
    private readonly List<byte> _file = [];
    private byte[]? _manifest, _kml, _object, _revision, _operation;
    private int _kind, _commits;
    private bool _badSignature, _lost, _badStatus;
    public TrackPublisherTests() => Ed25519.GeneratePublicKey(_seed, 0, _author, 32);
    public void Dispose() => _folder.Delete(true);
    private TrackPublisher Open() => new(new ManagementSession(Exchange, default), _folder.FullName);

    private byte[] Sign(byte[] message)
    {
        var bytes = new byte[64];
        Ed25519.Sign(_seed, 0, message, 0, message.Length, bytes, 0);
        return bytes;
    }

    private static byte[] Address(byte[] key) =>
        SHA256.HashData((byte[])[.. SHA256.HashData("lxmf.delivery"u8)[..10], .. SHA256.HashData(key)[..16]])[..16];

    private Task<byte[]> Exchange(byte[] frame, CancellationToken token)
    {
        int op = frame[38];
        frame[38] = 0;
        var body = Assert.IsType<object?[]>(ManagementWire.DecodeReply(frame));
        var owner = frame[4..20];
        object?[] result;
        switch (op)
        {
            case 0: result = [1, 512, 320, 1, new object[] { 1, 2, 32, 33, 35, 48, 50, 83, 89, 96 }, 7]; break;
            case 1: result = [_author, SHA256.HashData(_author)[..16], Address(_author), 2]; break;
            case 2:
                result = [_author,SHA256.HashData(_author)[..16],Address(_author),2,
                    Sign([.."trailmate.hostlink.author/v1\0"u8,..ManagementWire.Encode(1,owner,body[0],_author,2)])];
                break;
            case 32:
                _kind = (int)body[1]!;
                _file.Clear();
                result = [body[0], 128, 0, 0];
                break;
            case 33:
                Assert.Equal(_file.Count, body[1]);
                _file.AddRange((byte[])body[2]!);
                result = [body[0], 128, _file.Count, 0];
                break;
            case 35:
                if (_kind == 3) _kml = _file.ToArray();
                else if (_kind == 4) _manifest = _file.ToArray();
                else throw new InvalidOperationException();
                result = [body[0], 128, _file.Count, 1];
                break;
            case 96:
                _operation ??= (byte[])body[0]!;
                Assert.Equal(_operation, (byte[])body[0]!);
                Assert.Equal(2, body[3]);
                Assert.Null(body[4]);
                var record = ManagementWire.DecodeTrackFile(_manifest!);
                Assert.Equal(_author, (byte[])record[1]!);
                Assert.Equal(SHA256.HashData(_kml!), (byte[])((object[])record[13]!)[0]);
                _object = SHA256.HashData((byte[])[.. "TrailMate.Track.ID.v1\0"u8, .. _author, .. (byte[])record[2]!]);
                _revision = SHA256.HashData((byte[])[.. "TrailMate.Track.Revision.v1\0"u8, .. _manifest!]);
                var signature = Sign([.. "TrailMate.Track.Manifest.v1\0"u8, .. _manifest!]);
                if (_badSignature) signature[0] ^= 1;
                result = [_operation, 1, _object, _revision, 1, signature];
                break;
            case 89:
                result = [null, new object[] { new object[] { Address(_directory), _directory, _epoch, "Directory", 1, 8388608, 320, 10 } }];
                break;
            case 83:
                _commits++;
                Assert.Equal(_operation, (byte[])body[0]!);
                Assert.Equal(_object, (byte[])body[1]!);
                Assert.Equal(_revision, (byte[])body[2]!);
                Assert.Equal(Address(_directory), (byte[])body[5]!);
                if (_lost) throw new TimeoutException();
                result = [.. body, 1];
                break;
            case 48:
            case 50:
                Assert.Equal(1, body[2]);
                Assert.Equal(_operation, (byte[])body[0]!);
                result = [body[0],_object,_revision,2,1,Address(_directory),_epoch,
                    _badStatus ? new byte[32] : SHA256.HashData(_kml!),_kml!.Length,_kml.Length,
                    op == 48 ? 4 : 6,1,SHA256.HashData(_author),0];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, owner, frame[22..38], 0, result));
    }

    [Theory]
    [InlineData("confirmed")]
    [InlineData("cancel")]
    [InlineData("lost")]
    [InlineData("wrong")]
    [InlineData("signature")]
    public async Task LocalSignatureAndDirectoryConfirmationAreIndependent(string scenario)
    {
        var route = new RouteDocument("Route 山", "Test", [[new(179, 10), new(-179, 11)]]);
        var publisher = Open();
        _badSignature = scenario == "signature";
        _badStatus = scenario == "wrong";
        _lost = scenario == "lost";
        if (_badSignature)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => publisher.SignAsync(route, true, null, default));
            _badSignature = false;
        }
        var signed = await publisher.SignAsync(route, true, null, default);
        var manifest = ManagementWire.DecodeTrackFile(signed.Manifest);
        Assert.Equal(new object[] { 1790000000, 100000000, -1790000000, 110000000 }, (object[])manifest[11]!);
        Assert.Equal(0, _commits);
        var zip = signed.Archive(route.Bytes);
        Assert.Equal("Route 山", TrackArchive.Parse(zip).Title);
        var folder = Environment.GetEnvironmentVariable("TRAILMATE_TRACK_DIR");
        if (folder != null && scenario == "confirmed") File.WriteAllBytes(Path.Combine(folder, "center-signed.zip"), zip);
        var target = Assert.Single(await publisher.DirectoriesAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(signed, target, false, default));
        var commit = publisher.PublishAsync(signed, target, true, default);
        TrackPlan? stop = null;
        if (_lost) await Assert.ThrowsAsync<TimeoutException>(() => commit);
        else
        {
            var admitted = await commit;
            Assert.Equal(TrackPhase.Admitted, admitted.Phase);
            if (scenario == "cancel") stop = admitted;
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => publisher.PublishAsync(signed, target, true, default));
        var query = Open().CheckAsync(default, stop);
        if (_badStatus) await Assert.ThrowsAsync<InvalidDataException>(() => query);
        else Assert.Equal(stop == null ? TrackPhase.Confirmed : TrackPhase.Cancelled, (await query)!.Phase);
        Assert.Equal(1, _commits);
    }

    [Fact]
    public void RouteEditorKeepsSegmentsSeparateAndRejectsBrokenLines()
    {
        var vm = new OutdoorViewModel(new ManagementSession(Exchange, default), (_, _) => { });
        vm.RouteTitle = "Trip";
        vm.Coordinates = "121,31\n121.01,31\n\n-80,-30\n-80,-30.01";
        var document = vm.Draft();
        Assert.Equal(2, document.Segments.Count);
        Assert.InRange(document.Distance, 1900u, 2300u);
        vm.Coordinates = "1,2\n1,91";
        Assert.Throws<InvalidDataException>(() => vm.Draft());
    }
}
