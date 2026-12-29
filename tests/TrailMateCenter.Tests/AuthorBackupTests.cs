using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class AuthorBackupTests
{
    private const string Password = "TMID test password";
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(64);
    private int _generation = 3;
    private int _writes;
    private bool _badProof;
    private bool _prepared;
    private int _format;
    private int _radioGeneration;
    private bool _wrongRequest;
    private readonly byte[] _radio = RandomNumberGenerator.GetBytes(32);

    public AuthorBackupTests() => Ed25519.GeneratePublicKey(_seed, 0, _key, 32);

    private byte[] Sign(byte[] bytes)
    {
        byte[] signature = new byte[64];
        Ed25519.Sign(_seed, 0, bytes, 0, bytes.Length, signature, 0);
        return signature;
    }

    private Task<byte[]> Device(byte[] frame, CancellationToken token)
    {
        var owner = frame[4..20];
        var op = frame[38];
        frame[38] = 0;
        var args = Assert.IsType<object?[]>(ManagementWire.DecodeReply(frame));
        var hash = SHA256.HashData(_key)[..16];
        var prefix = SHA256.HashData("lxmf.delivery"u8)[..10];
        var address = SHA256.HashData((byte[])[.. prefix, .. hash])[..16];
        object?[] result;
        switch (op)
        {
            case 0: result = [1, 512, 320, 1, new object[] { 0, 1, 2, 4, 5, 6, 7, 8, 9 }, 7]; break;
            case 1: result = [_key, hash, address, _generation]; break;
            case 2:
                var signature = Sign([.. "trailmate.hostlink.author/v1\0"u8,
                    .. ManagementWire.Encode(1, owner, args[0], _key, _generation)]);
                if (_badProof) signature[0] ^= 1;
                result = [_key, hash, address, _generation, signature];
                break;
            case 4:
                Assert.Equal(true, args[1]);
                var secret = Enumerable.Repeat((byte)7, _format == 0 ? 96 : 64).ToArray();
                var payload = ManagementWire.Encode(1, "trailmate.identity.backup.v1", _format,
                    _key, secret, hash, address, _generation);
                result = [payload, Sign([.. "TrailMate.Identity.Backup.v1\0"u8, .. payload])];
                break;
            case 5:
                Assert.True(_prepared);
                Assert.Equal(_generation, args[0]);
                Assert.Equal(_key, (byte[])args[1]!);
                Assert.True((bool)args[4]!);
                _writes++;
                result = [0, ++_generation];
                break;
            case 6: result = [0, 1]; break;
            case 7:
                result = [args[1], 1, _radioGeneration, _radio];
                break;
            case 8:
                var kind = (int)args[1]!;
                var radioSecret = Enumerable.Repeat((byte)8, kind == 1 ? 64 : 32).ToArray();
                if (kind == 2) radioSecret[31] = 64;
                var exportId = frame[22..38];
                if (_wrongRequest) exportId[0] ^= 1;
                var radioPayload = ManagementWire.Encode(1, "trailmate.radio.identity.backup.v1",
                    kind, _radio, radioSecret, _key, _generation, _radioGeneration, owner, exportId);
                result = [radioPayload, Sign([.. "TrailMate.Radio.Identity.Backup.v1\0"u8, .. radioPayload])];
                break;
            case 9:
                Assert.True(_prepared);
                Assert.Equal(_generation, args[0]);
                Assert.Equal(_key, (byte[])args[1]!);
                Assert.Equal(_radioGeneration, args[4]);
                Assert.Equal(_radio, (byte[])args[5]!);
                Assert.True((bool)args[6]!);
                var signed = Assert.IsType<object?[]>(ManagementWire.DecodeDocument((byte[])args[2]!));
                _writes++;
                result = [0, signed[2], ++_radioGeneration, _radio];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, owner, frame[22..38], 0, result));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task SignedArchiveRequiresConsentAndPostRestartProof(int format)
    {
        _format = format;
        var service = new AuthorBackup(new ManagementSession(Device, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExportAsync(Password, false, default));
        var file = await service.ExportAsync(Password, true, default);
        var interop = Environment.GetEnvironmentVariable("TRAILMATE_TEST_IDENTITY_DIR");
        if (!string.IsNullOrEmpty(interop))
        {
            var web = File.ReadAllBytes(Path.Combine(interop, $"site-{format}.tmid"));
            Assert.Equal(format, (await service.PreviewAsync(web, Password, default)).Format);
            File.WriteAllBytes(Path.Combine(interop, $"center-{format}.tmid"), file);
        }
        var preview = await service.PreviewAsync(file, Password, default);
        Assert.Equal(format, preview.Format);
        Assert.Equal(preview.Target, preview.Backup);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RestoreAsync(preview, file, Password, false, _ => { }, default));
        Assert.True(await service.RestoreAsync(preview, file, Password, true,
            author => _prepared = author == preview.Expected, default));
        Assert.Equal(1, _writes);
        Assert.Equal(preview.Expected, await DeviceAuthor.ProveAsync(new ManagementSession(Device, default), default));
    }

    [Fact]
    public async Task WrongPasswordCorruptionOrChangedDeviceNeverWrites()
    {
        var service = new AuthorBackup(new ManagementSession(Device, default));
        var file = await service.ExportAsync(Password, true, default);
        var preview = await service.PreviewAsync(file, Password, default);
        _generation++;
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.RestoreAsync(preview, file, Password, true, _ => { }, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => service.PreviewAsync(file, "wrong", default));
        file[^1] ^= 1;
        await Assert.ThrowsAnyAsync<CryptographicException>(() => service.PreviewAsync(file, Password, default));
        _badProof = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => service.ExportAsync(Password, true, default));
        Assert.Equal(0, _writes);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RadioArchivesBindProtocolSessionRequestAndGeneration(int kind)
    {
        var backup = new RadioBackup(new ManagementSession(Device, default));
        _wrongRequest = true;
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.ExportAsync(kind, Password, true, default));
        _wrongRequest = false;
        var file = await backup.ExportAsync(kind, Password, true, default);
        var interop = Environment.GetEnvironmentVariable("TRAILMATE_TEST_IDENTITY_DIR");
        if (!string.IsNullOrEmpty(interop))
        {
            var web = File.ReadAllBytes(Path.Combine(interop, $"site-{kind}.tmrf"));
            Assert.Equal(kind, (await backup.PreviewAsync(kind, web, Password, default)).Backup.Kind);
            File.WriteAllBytes(Path.Combine(interop, $"center-{kind}.tmrf"), file);
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.PreviewAsync(3 - kind, file, Password, default));
        var preview = await backup.PreviewAsync(kind, file, Password, default);
        _radioGeneration++;
        await Assert.ThrowsAsync<InvalidDataException>(() => backup.RestoreAsync(preview, file, Password, true,
            _ => { }, default));
        Assert.Equal(0, _writes);
        preview = await backup.PreviewAsync(kind, file, Password, default);
        Assert.True(await backup.RestoreAsync(preview, file, Password, true,
            expected => _prepared = expected == preview.Expected, default));
        var reconnected = new RadioBackup(new ManagementSession(Device, default));
        Assert.Equal(preview.Expected, await reconnected.ReadAsync(kind, default));
        Assert.Equal(1, _writes);
    }
}
