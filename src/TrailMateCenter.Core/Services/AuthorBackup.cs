using System.Security.Cryptography;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record AuthorRestorePreview(DeviceAuthor Target, DeviceAuthor Backup, int Format, string FileDigest)
{
    public DeviceAuthor Expected => Backup with { Generation = checked(Target.Generation + 1) };
}

public sealed class AuthorBackup(ManagementSession session)
{
    public async Task<byte[]> ExportAsync(string password, bool consent, CancellationToken token)
    {
        if (!consent) throw new InvalidOperationException("Consent required");
        IdentityArchive.ValidatePassword(password, true);
        var author = await DeviceAuthor.ProveAsync(session, token);
        if (await session.RequestAsync(4, [author.Generation, true], token) is not object?[] signed)
            throw new InvalidDataException("TMID export");
        try
        {
            var verified = Inspect(signed);
            if (verified.Author != author) throw new InvalidDataException("Unexpected backup author");
            var plain = ManagementWire.Encode(signed);
            try { return await Task.Run(() => IdentityArchive.Encrypt(plain, password), token); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { IdentityArchive.Clear(signed); }
    }

    private static (DeviceAuthor Author, int Format) Inspect(object?[] signed)
    {
        if (signed is not [byte[] payload, byte[] signature]) throw new InvalidDataException("TMID signature");
        return IdentityArchive.Verify(payload, signature);
    }

    private static object?[] Open(byte[] file, string password)
    {
        var plain = IdentityArchive.Decrypt(file, password);
        try { return ManagementWire.DecodeDocument(plain) as object?[] ?? throw new InvalidDataException("TMID"); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private async Task CheckFormatAsync(int format, CancellationToken token)
    {
        var caps = await session.DiscoverAsync(token);
        if (!caps.Operations.Contains(5)) throw new NotSupportedException("Identity restore");
        if (format == 0) return;
        if (await session.RequestAsync(6, [], token) is not object?[] formats ||
            formats.Length is < 1 or > 2 || !formats.All(f => f is 0 or 1) ||
            formats.Distinct().Count() != formats.Length || !formats.Contains(format))
            throw new NotSupportedException("Identity key format");
    }

    public async Task<AuthorRestorePreview> PreviewAsync(byte[] file, string password, CancellationToken token)
    {
        var signed = await Task.Run(() => Open(file, password), token);
        (DeviceAuthor Author, int Format) verified;
        try { verified = Inspect(signed); }
        finally { IdentityArchive.Clear(signed); }
        var target = await DeviceAuthor.ProveAsync(session, token);
        await CheckFormatAsync(verified.Format, token);
        return new(target, verified.Author, verified.Format, Convert.ToHexString(SHA256.HashData(file)));
    }

    // Persist the public expectation before writing. A lost response must never trigger replay.
    public async Task<bool> RestoreAsync(AuthorRestorePreview preview, byte[] file, string password,
        bool consent, Action<DeviceAuthor> recordExpectation, CancellationToken token)
    {
        if (!consent || preview.FileDigest != Convert.ToHexString(SHA256.HashData(file)))
            throw new InvalidOperationException("Confirm the selected backup");
        var expected = preview.Expected;
        var signed = await Task.Run(() => Open(file, password), token);
        try
        {
            if (Inspect(signed) != (preview.Backup, preview.Format) ||
                await DeviceAuthor.ProveAsync(session, token) != preview.Target)
                throw new InvalidDataException("Identity changed");
            await CheckFormatAsync(preview.Format, token);
            token.ThrowIfCancellationRequested();
            recordExpectation(expected);
            var result = await session.RequestAsync(5, [preview.Target.Generation,
                Convert.FromHexString(preview.Target.PublicKey), signed[0], signed[1], true], token);
            if (result is not object?[] row || row is not [int state, var generation] || state is not (0 or 1) ||
                DeviceAuthor.GenerationNumber(generation) != expected.Generation)
                throw new InvalidDataException("Unknown restore outcome");
            return state == 0;
        }
        finally { IdentityArchive.Clear(signed); }
    }
}
