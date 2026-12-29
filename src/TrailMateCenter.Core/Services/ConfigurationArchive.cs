using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrailMateCenter.Services;

// Compatible with the web application's encrypted TMSET7 backups. Import only
// produces a local candidate. Firmware validation and commit remain separate.
public static class ConfigurationArchive
{
    public const int Maximum = 56 + 11 + 1024 + 32768;
    private const int Cost = 600000;

    private static AesGcm OpenCipher(string password, byte[] header, bool exporting)
    {
        IdentityArchive.ValidatePassword(password, exporting);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, header.AsSpan(12, 16), Cost, HashAlgorithmName.SHA256, 32);
        try { return new AesGcm(key, 16); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static byte[] Export(IEnumerable<DeviceConfiguration.Setting> fields, DeviceAuthor? author, string password)
    {
        var document = Document(fields, true);
        var source = JsonSerializer.SerializeToUtf8Bytes(new
        {
            version = 1,
            createdAt = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", System.Globalization.CultureInfo.InvariantCulture),
            authorFingerprint = author?.Fingerprint.ToLowerInvariant(),
            authorGeneration = author?.Generation
        });
        byte[] plain = new byte[11 + source.Length + document.Length];
        try
        {
            "TMBKMETA1"u8.CopyTo(plain);
            BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(9), checked((ushort)source.Length));
            source.CopyTo(plain, 11);
            document.CopyTo(plain, 11 + source.Length);
            var result = new byte[56 + plain.Length];
            "TMBKENC1"u8.CopyTo(result);
            BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(8), Cost);
            RandomNumberGenerator.Fill(result.AsSpan(12, 28));
            using var cipher = OpenCipher(password, result, true);
            cipher.Encrypt(result.AsSpan(28, 12), plain, result.AsSpan(40, plain.Length),
                result.AsSpan(result.Length - 16), result.AsSpan(0, 40));
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(document);
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    internal static byte[] Document(IEnumerable<DeviceConfiguration.Setting> fields, bool backup)
    {
        var text = new StringBuilder("TMSET7\n");
        int count = 0;
        foreach (var field in fields)
        {
            var value = field.Key == "document.kind" ? (backup ? "backup" : "working") : field.Value;
            if (value.IndexOfAny(['\r', '\n', '\0']) >= 0 || ++count > 384)
                throw new InvalidDataException("TMSET7 record");
            var line = $"{field.Key}={field.Type}:{value}";
            if (Encoding.UTF8.GetByteCount(line) >= 384) throw new InvalidDataException(field.Key);
            text.Append(line).Append('\n');
        }
        byte[] bytes = Encoding.UTF8.GetBytes(text.Append("END\n").ToString());
        if (bytes.Length > 32768) throw new InvalidDataException("TMSET7 size");
        return bytes;
    }

    public static (DeviceConfiguration.Setting[] Fields, string? Fingerprint) Import(byte[] file, string password)
    {
        if (file.Length is <= 56 or > Maximum || !file.AsSpan().StartsWith("TMBKENC1"u8) ||
            BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(8)) != Cost)
            throw new InvalidDataException("TMBKENC1");
        var plain = new byte[file.Length - 56];
        try
        {
            using var cipher = OpenCipher(password, file, false);
            cipher.Decrypt(file.AsSpan(28, 12), file.AsSpan(40, plain.Length), file.AsSpan(file.Length - 16), plain,
                file.AsSpan(0, 40));
            int start = 0;
            string? fingerprint = null;
            if (plain.AsSpan().StartsWith("TMBKMETA1"u8))
            {
                if (plain.Length < 11) throw new InvalidDataException("TMBKMETA1");
                int size = BinaryPrimitives.ReadUInt16BigEndian(plain.AsSpan(9));
                if (size is < 1 or > 1024 || size + 11 >= plain.Length) throw new InvalidDataException("TMBKMETA1");
                using var metadata = JsonDocument.Parse(plain.AsMemory(11, size));
                var root = metadata.RootElement;
                if (root.GetProperty("version").GetInt32() != 1) throw new InvalidDataException("TMBKMETA1");
                if (root.TryGetProperty("authorFingerprint", out var fp)) fingerprint = fp.GetString();
                if (fingerprint != null && !Regex.IsMatch(fingerprint, "^[0-9a-f]{64}$"))
                    throw new InvalidDataException("TMBKMETA1");
                start = size + 11;
            }
            if (plain.Length - start > 32768) throw new InvalidDataException("TMSET7 size");
            var lines = new UTF8Encoding(false, true).GetString(plain, start, plain.Length - start)
                .Replace("\r\n", "\n").Split('\n');
            int end = lines.Length - (lines[^1].Length == 0 ? 2 : 1);
            if (end is < 3 or > 385 || lines[0] != "TMSET7" || lines[end] != "END") throw new InvalidDataException("TMSET7");
            var fields = new Dictionary<string, DeviceConfiguration.Setting>();
            foreach (var line in lines[1..end])
            {
                var match = Regex.Match(line, @"^([A-Za-z0-9_.-]+)=([A-Za-z0-9]+):([^\r\n\0]*)\z");
                string name = match.Groups[1].Value;
                if (!match.Success || Encoding.UTF8.GetByteCount(line) >= 384 ||
                    !fields.TryAdd(name, new(name, match.Groups[2].Value, match.Groups[3].Value)))
                    throw new InvalidDataException("TMSET7 record");
            }
            if (fields.GetValueOrDefault("schema.version")?.Value != "7" ||
                fields.GetValueOrDefault("document.kind") is not { Type: "enum", Value: "backup" })
                throw new InvalidDataException("Expected TMSET7 backup");
            return (fields.Values.ToArray(), fingerprint);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
