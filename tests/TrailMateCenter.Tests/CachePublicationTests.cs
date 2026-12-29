using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class CachePublicationTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _author = RandomNumberGenerator.GetBytes(64);
    private readonly byte[] _directory = RandomNumberGenerator.GetBytes(64);
    private readonly byte[] _epoch = RandomNumberGenerator.GetBytes(16);
    private readonly byte[] _id = RandomNumberGenerator.GetBytes(16);
    private byte[]? _operation;
    private byte[]? _digest;
    private bool _badDirectory, _badHash, _lost, _wrongEvidence;
    private int _commits;
    private int _phase = 2;
    private int _generation = 4;

    public CachePublicationTests() => Ed25519.GeneratePublicKey(_seed, 0, _author, 32);
    public void Dispose() => _folder.Delete(true);

    private static byte[] Address(string name, byte[] key) =>
        SHA256.HashData((byte[])[.. SHA256.HashData(Encoding.UTF8.GetBytes(name))[..10], .. SHA256.HashData(key)[..16]])[..16];

    private CacheDraft Draft() => new(new CacheEntry(Convert.ToHexString(_id), 3, "Test", 0, -100, 200,
        null, null, 0, 0, 0), "Description", "Hint", 2, 3, 1);

    private CachePublication Open() => new(new ManagementSession(Exchange, default), _folder.FullName);

    private Task<byte[]> Exchange(byte[] raw, CancellationToken token)
    {
        int op = raw[38];
        raw[38] = 0;
        var body = Assert.IsType<object?[]>(ManagementWire.DecodeReply(raw));
        var owner = raw[4..20];
        var target = Address("lxmf.delivery", _directory);
        object?[] result;
        switch (op)
        {
            case 0: result = [1, 512, 320, 1, new object[] { 1, 2, 48, 50, 67, 68, 70 }, 7]; break;
            case 1:
                result = [_author, SHA256.HashData(_author)[..16], Address("lxmf.delivery", _author), _generation];
                break;
            case 2:
                byte[] proof = [.. "trailmate.hostlink.author/v1\0"u8, .. ManagementWire.Encode(1, owner, body[0], _author, _generation)];
                byte[] signature = new byte[64];
                Ed25519.Sign(_seed, 0, proof, 0, proof.Length, signature, 0);
                result = [_author, SHA256.HashData(_author)[..16], Address("lxmf.delivery", _author), _generation, signature];
                break;
            case 70:
                if (_badDirectory) target[0] ^= 1;
                result = (int)body[0]! == 0 ? [0,1,new object[] { target,Address("trailmate.geocache.directory",_directory),
                    _directory,_epoch,9,"Test Directory",1,10,300 }] : [1, 1, null];
                break;
            case 67:
                Assert.Equal(_id, (byte[])body[0]!);
                Assert.Equal(3, body[1]);
                Assert.Equal(target, (byte[])body[2]!);
                Assert.Equal(_generation, body[3]);
                _operation = (byte[])body[4]!;
                _digest = SHA256.HashData(ManagementWire.EncodeDraft(null, null,
                    new object[] { 0, -100, 200, "Test", "Description", "Hint", 2, 3, 1 }, 3));
                if (_badHash) _digest[0] ^= 1;
                result = [_operation, _id, 3, _author, target, _epoch, _digest, 0, 1, 60000];
                break;
            case 68:
                _commits++;
                Assert.Equal(_operation, (byte[])body[0]!);
                Assert.Equal(_digest, (byte[])body[1]!);
                Assert.Contains(Convert.ToHexString(_operation!), File.ReadAllText(_folder.GetFiles("*.json").Single().FullName));
                if (_lost) throw new TimeoutException();
                result = [_operation, _id, 3, target, _digest, 1, 1];
                break;
            case 48:
            case 50:
                Assert.Equal(_operation, (byte[])body[0]!);
                if (op == 50) _phase = 4;
                result = [_operation, _phase, new byte[32], new byte[32], 1, 1, _wrongEvidence ? 0 : 1, null];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, owner, raw[22..38], 0, result));
    }

    [Fact]
    public async Task RequiresConsentAndConfirmedDirectoryEvidence()
    {
        var service = Open();
        var review = await service.PrepareAsync(Draft(), Assert.Single(await service.DirectoriesAsync(default)), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitAsync(review, false, default));
        Assert.Equal(0, _commits);
        var admission = await service.CommitAsync(review, true, default);
        Assert.False(admission.Terminal);
        Assert.Equal(CachePhase.Admitted, admission.Phase);
        var waiting = await service.CheckAsync(default);
        Assert.Equal(CachePhase.Waiting, waiting!.Phase);
        _phase = 3;
        _wrongEvidence = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.CheckAsync(default));
        _wrongEvidence = false;
        var confirmed = await Open().CheckAsync(default);
        Assert.Equal(CachePhase.Confirmed, confirmed!.Phase);
        Assert.True(confirmed.Terminal);
        Assert.Equal(1, _commits);
    }

    [Fact]
    public async Task UncertainSubmissionCanOnlyQueryOrStopOriginalJob()
    {
        var service = Open();
        var review = await service.PrepareAsync(Draft(), Assert.Single(await service.DirectoriesAsync(default)), default);
        _lost = true;
        await Assert.ThrowsAsync<TimeoutException>(() => service.CommitAsync(review, true, default));
        var next = Open();
        var target = Assert.Single(await next.DirectoriesAsync(default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => next.PrepareAsync(Draft(), target, default));
        var active = await next.CheckAsync(default);
        Assert.Equal(CachePhase.Waiting, active!.Phase);
        Assert.Equal(CachePhase.Stopped, (await next.CheckAsync(default, active))!.Phase);
        Assert.Equal(1, _commits);
    }

    [Fact]
    public async Task ChangedDirectoryContentOrAuthorCannotCommit()
    {
        var service = Open();
        _badDirectory = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.DirectoriesAsync(default));
        _badDirectory = false;
        var directory = Assert.Single(await service.DirectoriesAsync(default));
        _badHash = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.PrepareAsync(Draft(), directory, default));
        _badHash = false;
        var review = await service.PrepareAsync(Draft(), directory, default);
        _generation++;
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CommitAsync(review, true, default));
        Assert.Equal(0, _commits);
    }
}
