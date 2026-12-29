using System.Security.Cryptography;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record RadioIdentity(int Kind, string? PublicKey, uint Generation, string Author, uint AuthorGeneration)
{
    public string Protocol => Kind == 1 ? "MeshCore" : "Meshtastic";
}

public sealed record RadioRestorePreview(RadioIdentity Target, RadioIdentity Backup, string Digest)
{
    public RadioIdentity Expected => Target with
    {
        PublicKey = Backup.PublicKey,
        Generation = checked(Target.Generation + 1)
    };
}

public sealed class RadioBackup(ManagementSession session)
{
    private static uint Generation(object? number) => number is 0 ? 0 : DeviceAuthor.GenerationNumber(number);

    public async Task<RadioIdentity> ReadAsync(int kind, CancellationToken token)
    {
        if (kind is not (1 or 2)) throw new ArgumentOutOfRangeException(nameof(kind));
        var author = await DeviceAuthor.ProveAsync(session, token);
        var result = await session.RequestAsync(7, [author.Generation, kind], token);
        if (result is not object?[] row || row is not [int actual, int present, var generation, var publicKey] ||
            actual != kind || present is not (0 or 1) ||
            (present == 0 ? publicKey != null : publicKey is not byte[] { Length: 32 } key || key.All(x => x == 0)))
            throw new InvalidDataException("Radio identity");
        return new(kind, publicKey is byte[] bytes ? Convert.ToHexString(bytes) : null, Generation(generation),
            author.PublicKey, author.Generation);
    }

    private static RadioIdentity Inspect(object?[] signed, byte[]? owner = null, byte[]? request = null)
    {
        if (signed is not [byte[] payload, byte[] signature] || payload.Length > 320 ||
            ManagementWire.DecodeDocument(payload) is not object?[] fields)
            throw new InvalidDataException("TMRF signature");
        try
        {
            if (fields is not [1, "trailmate.radio.identity.backup.v1", int kind, byte[] key, byte[] secret,
                byte[] source, var authorGeneration, var radioGeneration, byte[] exportOwner, byte[] exportId] ||
                kind is not (1 or 2) || key.Length != 32 || key.All(b => b == 0) ||
                secret.Length != (kind == 1 ? 64 : 32) || !secret.AsSpan(0, 32).ContainsAnyExcept((byte)0) ||
                (kind == 1 ? !secret.AsSpan(32).ContainsAnyExcept((byte)0) :
                    (secret[0] & 7) != 0 || (secret[31] & 0xc0) != 0x40) ||
                source.Length != 64 || !source.AsSpan(0, 32).ContainsAnyExcept((byte)0) ||
                !source.AsSpan(32).ContainsAnyExcept((byte)0) || exportOwner.Length != 16 || exportId.Length != 16 ||
                owner != null && !owner.SequenceEqual(exportOwner) || request != null && !request.SequenceEqual(exportId))
                throw new InvalidDataException("TMRF payload");
            var author = new DeviceAuthor(Convert.ToHexString(source), "", "", DeviceAuthor.GenerationNumber(authorGeneration));
            author.Verify(signature, [.. "TrailMate.Radio.Identity.Backup.v1\0"u8, .. payload]);
            return new(kind, Convert.ToHexString(key), Generation(radioGeneration), author.PublicKey, author.Generation);
        }
        finally { IdentityArchive.Clear(fields); }
    }

    public async Task<byte[]> ExportAsync(int kind, string password, bool consent, CancellationToken token)
    {
        if (!consent) throw new InvalidOperationException("Consent required");
        IdentityArchive.ValidatePassword(password, true);
        var current = await ReadAsync(kind, token);
        if (current.PublicKey == null) throw new InvalidOperationException("No radio identity");
        var request = RandomNumberGenerator.GetBytes(16);
        var result = await session.RequestAsync(8, [current.AuthorGeneration, kind, true], token, request);
        if (result is not object?[] signed) throw new InvalidDataException("TMRF export");
        try
        {
            if (Inspect(signed, session.Owner, request) != current) throw new InvalidDataException("Radio changed");
            var plain = ManagementWire.Encode(signed);
            try { return await Task.Run(() => IdentityArchive.Encrypt(plain, password, radio: true), token); }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        finally { IdentityArchive.Clear(signed); }
    }

    private static object?[] Open(byte[] file, string password)
    {
        var plain = IdentityArchive.Decrypt(file, password, radio: true);
        try { return ManagementWire.DecodeDocument(plain) as object?[] ?? throw new InvalidDataException("TMRF"); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public async Task<RadioRestorePreview> PreviewAsync(int kind, byte[] file, string password, CancellationToken token)
    {
        var signed = await Task.Run(() => Open(file, password), token);
        RadioIdentity backup;
        try { backup = Inspect(signed); }
        finally { IdentityArchive.Clear(signed); }
        if (backup.Kind != kind) throw new InvalidDataException("TMRF protocol");
        var current = await ReadAsync(kind, token);
        return new(current, backup, Convert.ToHexString(SHA256.HashData(file)));
    }

    public async Task<bool> RestoreAsync(RadioRestorePreview preview, byte[] file, string password,
        bool consent, Action<RadioIdentity> remember, CancellationToken token)
    {
        if (!consent || preview.Digest != Convert.ToHexString(SHA256.HashData(file)))
            throw new InvalidOperationException("Confirm the selected radio backup");
        var expected = preview.Expected;
        var signed = await Task.Run(() => Open(file, password), token);
        try
        {
            var target = preview.Target;
            if (Inspect(signed) != preview.Backup || await ReadAsync(target.Kind, token) != target)
                throw new InvalidDataException("Radio identity changed");
            token.ThrowIfCancellationRequested();
            remember(expected);
            var result = await session.RequestAsync(9, [target.AuthorGeneration, Convert.FromHexString(target.Author),
                signed[0], signed[1], target.Generation, target.PublicKey == null ? null :
                    Convert.FromHexString(target.PublicKey), true], token);
            if (result is not object?[] row || row is not [int state, int kind, var next, byte[] key] ||
                state is not (0 or 1) || kind != target.Kind || Generation(next) != expected.Generation ||
                Convert.ToHexString(key) != expected.PublicKey) throw new InvalidDataException("Unknown radio restore outcome");
            return state == 0;
        }
        finally { IdentityArchive.Clear(signed); }
    }
}
