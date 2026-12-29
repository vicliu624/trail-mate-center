using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class TrackPackageTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory();
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(64);
    private readonly List<int> _kinds = [];
    private readonly List<byte> _uploaded = [];
    private byte[]? _signedHash, _resourceId, _indexId, _mappingId, _digest, _uploadId;
    private int _installs, _queries;
    private bool _lost, _wrong;

    public TrackPackageTests() => Ed25519.GeneratePublicKey(_seed, 0, _key, 32);
    public void Dispose() => _folder.Delete(true);

    private static byte[] Fixture(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "SignedTracks.json");
        return Convert.FromBase64String(JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllBytes(path))![name]);
    }

    [Fact]
    public void WebsiteExportsVerifyWithOriginalSignerAndOptionalOmissions()
    {
        var first = TrackArchive.Parse(Fixture("v1"));
        var second = TrackArchive.Parse(Fixture("v2"));
        Assert.Equal(first.ObjectId, second.ObjectId);
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.Equal(first.Author, second.Author);
        Assert.Equal("Peak 山", first.Title);
        Assert.True(first.Complete);
        Assert.False(second.Complete);
        Assert.True(second.Resources[0].Required && second.Resources[0].Included);
        Assert.False(second.Resources[1].Required || second.Resources[1].Included);
        Assert.Equal(2, Assert.Single(second.Preview()).Length);
    }

    [Theory]
    [InlineData("kml")]
    [InlineData("signature")]
    [InlineData("resource")]
    [InlineData("index")]
    [InlineData("missing")]
    public void CorruptArchiveNeverReachesUpload(string name) =>
        Assert.Throws<InvalidDataException>(() => TrackArchive.Parse(Fixture(name)));

    private Task<byte[]> Exchange(byte[] frame, CancellationToken token)
    {
        int op = frame[38];
        frame[38] = 0;
        var args = Assert.IsType<object?[]>(ManagementWire.DecodeReply(frame));
        var owner = frame[4..20];
        var hash = SHA256.HashData(_key)[..16];
        var address = SHA256.HashData((byte[])[.. SHA256.HashData("lxmf.delivery"u8)[..10], .. hash])[..16];
        object?[] reply;
        switch (op)
        {
            case 0: reply = [1, 512, 320, 1, new object[] { 1, 2, 32, 33, 35, 100, 101 }, 7]; break;
            case 1: reply = [_key, hash, address, 3]; break;
            case 2:
                var signature = new byte[64];
                byte[] proof = [.. "trailmate.hostlink.author/v1\0"u8, .. ManagementWire.Encode(1, owner, args[0], _key, 3)];
                Ed25519.Sign(_seed, 0, proof, 0, proof.Length, signature, 0);
                reply = [_key, hash, address, 3, signature];
                break;
            case 32:
                _uploaded.Clear();
                _uploadId = (byte[])args[0]!;
                _digest = (byte[])args[3]!;
                _kinds.Add((int)args[1]!);
                reply = [_uploadId, 96, 0, 0];
                break;
            case 33:
                Assert.Equal(_uploadId, (byte[])args[0]!);
                Assert.Equal(_uploaded.Count, args[1]);
                _uploaded.AddRange((byte[])args[2]!);
                reply = [_uploadId, 96, _uploaded.Count, 0];
                break;
            case 35:
                Assert.Equal(_digest, SHA256.HashData(_uploaded.ToArray()));
                switch (_kinds.Last())
                {
                    case 11: _signedHash = _digest; break;
                    case 8: _indexId = _uploadId; break;
                    case 9: _resourceId = _uploadId; break;
                    case 10:
                        _mappingId = _uploadId;
                        var map = Assert.IsType<object?[]>(ManagementWire.DecodeDraft(_uploaded.ToArray()));
                        Assert.Equal(_indexId, (byte[])map[1]!);
                        Assert.Equal((byte[])[.. _resourceId!, .. new byte[16]], (byte[])map[2]!);
                        break;
                }
                reply = [_uploadId, 96, _uploaded.Count, 1];
                break;
            case 100:
                ++_installs;
                Assert.Equal(8, args.Length);
                Assert.Equal(3, args[3]);
                Assert.Equal(_mappingId, (byte[]?)args[5]);
                if (_lost) throw new TimeoutException();
                reply = [args[0], 1, args[6], args[7], "/routes/p-" + Convert.ToHexString((byte[])args[7]!).ToLowerInvariant() + ".kml"];
                break;
            case 101:
                ++_queries;
                Assert.Equal(4, args.Length);
                reply = [args[0],1,args[2],_wrong ? new byte[32] : args[3],
                    "/routes/p-"+Convert.ToHexString((byte[])args[3]!).ToLowerInvariant()+".kml"];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, owner, frame[22..38], 0, reply));
    }

    [Theory]
    [InlineData("v1")]
    [InlineData("v2")]
    [InlineData("lost")]
    [InlineData("wrong")]
    public async Task VerifyDeviceProofWithoutResubmittingUncertainInstall(string scenario)
    {
        var package = TrackArchive.Parse(Fixture(scenario == "v1" ? "v1" : "v2"));
        TrackPackageInstaller Open() => new(new ManagementSession(Exchange, default), _folder.FullName);
        _lost = scenario == "lost";
        _wrong = scenario == "wrong";
        await Assert.ThrowsAsync<InvalidOperationException>(() => Open().InstallAsync(package, false, null, default));
        Assert.Empty(_kinds);
        var task = Open().InstallAsync(package, true, null, default);
        if (_lost)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => task);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Open().InstallAsync(package, true, null, default));
            Assert.Equal(InstallState.Installed, (await Open().CheckAsync(default))!.State);
        }
        else if (_wrong) await Assert.ThrowsAsync<InvalidDataException>(() => task);
        else Assert.Equal(InstallState.Installed, (await task).State);
        Assert.Equal(1, _queries);
        Assert.Equal(1, _installs);
        Assert.Equal(SHA256.HashData(package.Signed), _signedHash);
        Assert.Equal(scenario == "v1" ? new[] { 3, 11 } : new[] { 3, 11, 8, 9, 10 }, _kinds);
    }
}
