using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TrailMateCenter.Services;

public sealed record FirmwareAsset(string Tag, string Target, string Chip, int Length, string Sha256, Uri Url)
{
    public string Label => $"{Target} · {Chip} · {Tag}";
}

public sealed class FirmwareCatalog(HttpClient http)
{
    private const string Latest = "https://api.github.com/repos/vicliu624/trail-mate/releases/latest";
    private static readonly Dictionary<string, string> Boards = new()
    {
        ["wio-tracker-l2"] = "esp32s3",
        ["tlora-pager-sx1262"] = "esp32s3",
        ["tlora-pager-lr1121"] = "esp32s3",
        ["tdeck"] = "esp32s3",
        ["tdeck-pro-a7682e"] = "esp32s3",
        ["tdeck-pro-pcm512a"] = "esp32s3",
        ["lilygo-twatch-s3"] = "esp32s3",
        ["t-display-p4-tft"] = "esp32p4",
        ["t-display-p4-amoled"] = "esp32p4"
    };

    private static Uri AssetUri(string tag, string target) =>
        new($"https://github.com/vicliu624/trail-mate/releases/download/{tag}/trail-mate-{target}-webflash.bin");

    internal static void Validate(FirmwareAsset asset)
    {
        if (!Regex.IsMatch(asset.Tag, @"^v?[0-9]+(?:\.[0-9]+){1,3}(?:-[A-Za-z0-9.-]+)?\z") ||
            !Boards.TryGetValue(asset.Target, out var chip) || chip != asset.Chip ||
            asset.Length is <= 65560 or > 16777216 || !Regex.IsMatch(asset.Sha256, @"^[0-9a-fA-F]{64}\z") ||
            asset.Url != AssetUri(asset.Tag, asset.Target)) throw new InvalidDataException("Invalid firmware metadata");
    }

    private async Task<HttpResponseMessage> OpenAsync(Uri uri, CancellationToken token)
    {
        for (int hop = 0; hop < 4; hop++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                uri.Host is not ("api.github.com" or "github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                throw new InvalidDataException("Unexpected release host");
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            request.Headers.UserAgent.ParseAdd("TrailMateCenter/1.0");
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                if ((int)response.StatusCode is < 300 or >= 400 || response.Headers.Location == null)
                    throw new HttpRequestException($"GitHub HTTP {(int)response.StatusCode}");
                uri = new Uri(uri, response.Headers.Location);
            }
        }
        throw new InvalidDataException("Too many redirects");
    }

    public async Task<IReadOnlyList<FirmwareAsset>> LatestAsync(CancellationToken token)
    {
        using var response = await OpenAsync(new Uri(Latest), token);
        await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024);
        using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(token));
        var root = json.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("Stable release required");
        var tag = root.GetProperty("tag_name").GetString()!;
        var result = new List<FirmwareAsset>();
        foreach (var row in root.GetProperty("assets").EnumerateArray())
        {
            var name = row.GetProperty("name").GetString()!;
            if (!name.StartsWith("trail-mate-", StringComparison.Ordinal) ||
                !name.EndsWith("-webflash.bin", StringComparison.Ordinal) || name.Length <= 24) continue;
            var target = name[11..^13];
            if (!Boards.TryGetValue(target, out var chip)) continue;
            string? digest = row.GetProperty("digest").GetString();
            if (digest == null || !digest.StartsWith("sha256:", StringComparison.Ordinal)) continue;
            var asset = new FirmwareAsset(tag, target, chip, row.GetProperty("size").GetInt32(), digest[7..],
                new Uri(row.GetProperty("browser_download_url").GetString()!));
            Validate(asset);
            if (result.Any(x => x.Target == target)) throw new InvalidDataException("Duplicate firmware");
            result.Add(asset);
        }
        if (result.Count == 0) throw new InvalidDataException("No verified release assets");
        return result;
    }

    public async Task<byte[]> DownloadAsync(FirmwareAsset asset, IProgress<int>? progress, CancellationToken token)
    {
        Validate(asset);
        using var response = await OpenAsync(asset.Url, token);
        if (response.Content.Headers.ContentLength is long length && length != asset.Length)
            throw new InvalidDataException("Firmware size mismatch");
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var bytes = new byte[asset.Length];
        int offset = 0;
        while (offset < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(offset), token);
            if (read == 0) throw new EndOfStreamException();
            offset += read;
            progress?.Report(offset * 100 / bytes.Length);
        }
        if (await stream.ReadAsync(new byte[1], token) != 0) throw new InvalidDataException("Trailing firmware data");
        Verify(asset, bytes);
        return bytes;
    }

    internal static void Verify(FirmwareAsset asset, byte[] bytes)
    {
        Validate(asset);
        if (bytes.Length != asset.Length || !SHA256.HashData(bytes).AsSpan().SequenceEqual(Convert.FromHexString(asset.Sha256)))
            throw new InvalidDataException("Firmware SHA-256 mismatch");
        int boot = asset.Chip == "esp32p4" ? 0x2000 : 0;
        int chip = asset.Chip == "esp32p4" ? 18 : 9;
        foreach (int offset in new[] { boot, 0x10000 })
            if (bytes[offset] != 0xe9 || bytes[offset + 12] != chip || bytes[offset + 13] != 0)
                throw new InvalidDataException("Unexpected ESP image or chip");
        if (bytes[0x8000] != 0xaa || bytes[0x8001] != 0x50 ||
            bytes.AsSpan(0x9000, 0x5000).ContainsAnyExcept((byte)0xff))
            throw new InvalidDataException("Unexpected partition layout");
    }
}
