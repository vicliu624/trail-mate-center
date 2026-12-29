using System.Security.Cryptography;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;

namespace TrailMateCenter.Services;

public sealed record DeviceAuthor(string PublicKey, string IdentityHash, string Delivery, uint Generation)
{
    public string Fingerprint => Convert.ToHexString(SHA256.HashData(Convert.FromHexString(PublicKey)));

    internal static uint GenerationNumber(object? value) => value switch
    {
        int n when n > 0 => (uint)n,
        ulong n when n is > 0 and <= uint.MaxValue => (uint)n,
        _ => throw new InvalidDataException("Author generation")
    };

    internal static DeviceAuthor Parse(object?[] row)
    {
        if (row is not [byte[] key, byte[] hash, byte[] destination, var generation] || key.Length != 64 ||
            !SHA256.HashData(key).AsSpan(0, 16).SequenceEqual(hash))
            throw new InvalidDataException("Author identity");
        byte[] prefix = SHA256.HashData("lxmf.delivery"u8)[..10];
        byte[] address = SHA256.HashData((byte[])[.. prefix, .. hash]);
        if (!address.AsSpan(0, 16).SequenceEqual(destination))
            throw new InvalidDataException("LXMF destination");
        return new(Convert.ToHexString(key), Convert.ToHexString(hash), Convert.ToHexString(destination),
            GenerationNumber(generation));
    }

    internal void Verify(byte[] signature, byte[] message)
    {
        try
        {
            if (signature.Length != 64 ||
                !Ed25519.Verify(signature, 0, Convert.FromHexString(PublicKey), 32, message, 0, message.Length))
                throw new InvalidDataException("Author signature");
        }
        finally { CryptographicOperations.ZeroMemory(message); }
    }

    public static async Task<DeviceAuthor> ProveAsync(ManagementSession session, CancellationToken token)
    {
        var author = Parse(await session.RequestAsync(1, [], token) as object?[] ?? throw new InvalidDataException());
        var challenge = RandomNumberGenerator.GetBytes(32);
        var result = await session.RequestAsync(2, [challenge, author.Generation], token);
        if (result is not object?[] proof || proof is not [byte[] key, _, _, _, byte[] signature] ||
            Parse(proof[..4]) != author) throw new InvalidDataException("Author changed");
        var fields = ManagementWire.Encode(1, session.Owner, challenge, key, author.Generation);
        author.Verify(signature, [.. "trailmate.hostlink.author/v1\0"u8, .. fields]);
        return author;
    }
}
