using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

// TMIDENC1 uses the same binary header and authenticated data as the device website.
internal static class IdentityArchive
{
    internal const int MaxBytes = 504;
    private const int Iterations = 600000;

    internal static void ValidatePassword(string password, bool exporting)
    {
        if (string.IsNullOrEmpty(password) || exporting && password.EnumerateRunes().Count() < 12 ||
            new UTF8Encoding(false, true).GetByteCount(password) > 1024)
            throw new ArgumentException("TMID password");
    }

    private static AesGcm Cipher(string password, byte[] file)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(password, file.AsSpan(12, 16), Iterations, HashAlgorithmName.SHA256, 32);
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static byte[] Encrypt(byte[] plain, string password, bool radio = false)
    {
        ValidatePassword(password, true);
        if (plain.Length is 0 or > 448) throw new InvalidDataException("TMID");
        var file = new byte[56 + plain.Length];
        (radio ? "TMRFENC1"u8 : "TMIDENC1"u8).CopyTo(file);
        BinaryPrimitives.WriteUInt32BigEndian(file.AsSpan(8), Iterations);
        RandomNumberGenerator.Fill(file.AsSpan(12, 28));
        using var cipher = Cipher(password, file);
        cipher.Encrypt(file.AsSpan(28, 12), plain, file.AsSpan(40, plain.Length), file.AsSpan(file.Length - 16),
            file.AsSpan(0, 40));
        return file;
    }

    internal static byte[] Decrypt(byte[] file, string password, bool radio = false)
    {
        ValidatePassword(password, false);
        if (file.Length is <= 56 or > MaxBytes || !file.AsSpan().StartsWith(radio ? "TMRFENC1"u8 : "TMIDENC1"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(8)) != Iterations)
            throw new InvalidDataException("TMIDENC1");
        using var cipher = Cipher(password, file);
        var result = new byte[file.Length - 56];
        cipher.Decrypt(file.AsSpan(28, 12), file.AsSpan(40, result.Length), file.AsSpan(file.Length - 16), result,
            file.AsSpan(0, 40));
        return result;
    }

    internal static (DeviceAuthor Author, int Format) Verify(byte[] payload, byte[] signature)
    {
        if (payload.Length > 320 || ManagementWire.DecodeDocument(payload) is not object?[] fields)
            throw new InvalidDataException("TMID payload");
        try
        {
            if (fields is not [1, "trailmate.identity.backup.v1", int format, byte[] key, byte[] secret,
                    byte[] hash, byte[] destination, var generation] || format is not (0 or 1) ||
                secret.Length != (format == 0 ? 96 : 64) || !secret.AsSpan(0, 32).ContainsAnyExcept((byte)0) ||
                !secret.AsSpan(32).ContainsAnyExcept((byte)0)) throw new InvalidDataException("TMID key format");
            var author = DeviceAuthor.Parse([key, hash, destination, generation]);
            author.Verify(signature, [.. "TrailMate.Identity.Backup.v1\0"u8, .. payload]);
            return (author, format);
        }
        finally { Clear(fields); }
    }

    internal static void Clear(object?[] fields)
    {
        foreach (var field in fields)
        {
            if (field is byte[] bytes) CryptographicOperations.ZeroMemory(bytes);
            if (field is object?[] nested) Clear(nested);
        }
    }
}
