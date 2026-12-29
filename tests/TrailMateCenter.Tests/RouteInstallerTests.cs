using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class RouteInstallerTests
{
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(64);
    private readonly List<byte> _uploaded = [];
    private readonly List<int> _ops = [];
    private readonly byte[] _route = "<kml><LineString><coordinates>121,31 122,32</coordinates></LineString></kml>"u8.ToArray();
    private byte[]? _id;
    private bool _lostChunk;
    private bool _lostSubmit;
    private bool _changeAuthor;
    private bool _deny;

    public RouteInstallerTests() => Ed25519.GeneratePublicKey(_seed, 0, _key, 32);

    private Task<byte[]> Exchange(byte[] data, CancellationToken token)
    {
        var op = data[38];
        _ops.Add(op);
        data[38] = 0;
        var body = Assert.IsType<object?[]>(ManagementWire.DecodeReply(data));
        var owner = data[4..20];
        var digest = SHA256.HashData(_route);
        int status = 0;
        object?[] result;
        int generation = _changeAuthor && _uploaded.Count == _route.Length ? 2 : 1;
        var hash = SHA256.HashData(_key)[..16];
        var address = SHA256.HashData((byte[])[.. SHA256.HashData("lxmf.delivery"u8)[..10], .. hash])[..16];
        switch (op)
        {
            case 0: result = [1, 512, 320, 1, new object[] { 1, 2, 32, 33, 35, 37, 85, 95 }, 7]; break;
            case 1: result = [_key, hash, address, generation]; break;
            case 2:
                byte[] signature = new byte[64];
                byte[] proof = [.. "trailmate.hostlink.author/v1\0"u8,
                    .. ManagementWire.Encode(1, owner, body[0], _key, generation)];
                Ed25519.Sign(_seed, 0, proof, 0, proof.Length, signature, 0);
                result = [_key, hash, address, generation, signature];
                break;
            case 32:
                _id ??= (byte[])body[0]!;
                Assert.Equal(_id, (byte[])body[0]!);
                Assert.Equal(3, body[1]);
                Assert.Equal(_route.Length, body[2]);
                Assert.Equal(digest, (byte[])body[3]!);
                result = [_id, 32, _uploaded.Count, 0];
                break;
            case 33:
                Assert.Equal(_uploaded.Count, body[1]);
                _uploaded.AddRange((byte[])body[2]!);
                if (_lostChunk) { _lostChunk = false; throw new TimeoutException(); }
                result = [_id, 32, _uploaded.Count, 0];
                break;
            case 35:
                Assert.Equal(_route, _uploaded);
                result = [_id, 32, _uploaded.Count, 1];
                break;
            case 37:
                Assert.Equal(_id, (byte[])body[0]!);
                Assert.Equal(digest, (byte[])body[3]!);
                result = [];
                break;
            case 85:
            case 95:
                Assert.Equal(_id, (byte[])body[0]!);
                Assert.Equal(digest, (byte[])body[1]!);
                Assert.Equal(_route.Length, body[2]);
                Assert.Equal(generation, body[3]);
                if (_lostSubmit && op == 85) throw new TimeoutException();
                if (_deny) status = 4;
                result = [_id, digest, _route.Length, "/routes/" + Convert.ToHexString(digest).ToLowerInvariant() + ".kml", 1];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, owner, data[22..38], status, result));
    }

    [Theory]
    [InlineData("resume")]
    [InlineData("discard")]
    [InlineData("changed")]
    [InlineData("lost")]
    [InlineData("denied")]
    public async Task RouteRecoveryMatchesExactUploadAndNeverResubmitsUnknownInstall(string scenario)
    {
        var folder = Directory.CreateTempSubdirectory();
        try
        {
            RouteInstaller Connect() => new(new ManagementSession(Exchange, default), folder.FullName);
            var installer = Connect();
            _lostChunk = scenario is "resume" or "discard";
            _changeAuthor = scenario == "changed";
            _lostSubmit = scenario == "lost";
            _deny = scenario == "denied";
            var work = installer.InstallAsync(_route, null, default);
            if (_changeAuthor)
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => work);
                Assert.DoesNotContain(85, _ops);
                return;
            }
            if (_deny)
            {
                await Assert.ThrowsAsync<ManagementException>(() => work);
                Assert.Equal(InstallState.Rejected, (await installer.CheckAsync(default))!.State);
                return;
            }
            await Assert.ThrowsAsync<TimeoutException>(() => work);
            installer = Connect();
            if (scenario == "discard")
            {
                await installer.DiscardAsync(default);
                Assert.Equal(InstallState.Discarded, (await installer.CheckAsync(default))!.State);
                Assert.DoesNotContain(85, _ops);
                return;
            }
            if (scenario == "lost")
            {
                await Assert.ThrowsAsync<InvalidOperationException>(() => installer.InstallAsync(_route, null, default));
                Assert.Equal(InstallState.Installed, (await installer.CheckAsync(default))!.State);
                Assert.Contains(95, _ops);
            }
            else
            {
                Assert.Equal(InstallState.Uploading, (await installer.CheckAsync(default))!.State);
                Assert.Equal(InstallState.Installed, (await installer.InstallAsync(_route, null, default)).State);
            }
            Assert.Equal(1, _ops.Count(op => op == 85));
        }
        finally { folder.Delete(true); }
    }
}
