using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.Transport;

namespace TrailMateCenter.Tests;

public sealed class FirmwareTests
{
    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
            => Task.FromResult(respond(request.RequestUri!));
    }

    private static FirmwareAsset Asset(string board, byte[] data) => new("v1.2.3", board,
        board == "tdeck" ? "esp32s3" : "esp32p4", data.Length, Convert.ToHexString(SHA256.HashData(data)),
        new Uri($"https://github.com/vicliu624/trail-mate/releases/download/v1.2.3/trail-mate-{board}-webflash.bin"));

    private static byte[] Image(bool p4)
    {
        var bytes = Enumerable.Repeat((byte)255, 0x20000).ToArray();
        foreach (int offset in new[] { p4 ? 0x2000 : 0, 0x10000 })
        {
            bytes[offset] = 0xe9;
            bytes[offset + 12] = (byte)(p4 ? 18 : 9);
            bytes[offset + 13] = 0;
        }
        Convert.FromHexString("AA50010200900000005000006E767300").CopyTo(bytes, 0x8000);
        return bytes;
    }

    [Fact]
    public async Task CatalogRestrictsOriginAndChecksSizeAndHash()
    {
        var data = Image(false);
        var asset = Asset("tdeck", data);
        string release = JsonSerializer.Serialize(new
        {
            tag_name = asset.Tag,
            draft = false,
            prerelease = false,
            assets = new[] { new { name = "trail-mate-tdeck-webflash.bin", size = data.Length,
                digest = "sha256:" + asset.Sha256, browser_download_url = asset.Url.AbsoluteUri } }
        });
        using var client = new HttpClient(new Handler(uri => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = uri.Host == "api.github.com" ? new StringContent(release) : new ByteArrayContent(data)
        }));
        var catalog = new FirmwareCatalog(client);
        Assert.Equal(asset, Assert.Single(await catalog.LatestAsync(default)));
        Assert.Equal(data, await catalog.DownloadAsync(asset, null, default));
        data[^1] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.DownloadAsync(asset, null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.DownloadAsync(
            asset with { Url = new Uri("https://example.org/fw.bin") }, null, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => catalog.DownloadAsync(
            asset with { Length = asset.Length + 1 }, null, default));
        using var redirect = new HttpClient(new Handler(_ => new HttpResponseMessage(HttpStatusCode.Redirect)
        {
            Headers = { Location = new Uri("http://localhost/") }
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => new FirmwareCatalog(redirect).LatestAsync(default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task VerifiedFlashSkipsNvsAndRequiresSameMac(bool p4)
    {
        var bytes = Image(p4);
        var asset = Asset(p4 ? "t-display-p4-tft" : "tdeck", bytes);
        var port = new SerialPortInfo { PortName = "COM123", PnpDeviceId = "usb-123" };
        string mac = "AA:BB:CC:11:22:33";
        int writes = 0;
        var tool = new FirmwareFlasher(args =>
        {
            if (args[0] == "version") return Task.FromResult("esptool v5.2.0");
            if (args.Contains("read-mac")) return Task.FromResult("MAC:    " + mac);
            writes++;
            Assert.Contains("write-flash", args);
            Assert.DoesNotContain("--erase-all", args);
            Assert.Equal(p4 ? "0x2000" : "0x0", args[^4]);
            Assert.Equal(bytes[(p4 ? 0x2000 : 0)..0x9000], File.ReadAllBytes(args[^3]));
            Assert.Equal("0xe000", args[^2]);
            Assert.Equal(bytes[0xe000..], File.ReadAllBytes(args[^1]));
            return Task.FromResult("Hash of data verified.\nHash of data verified.");
        });
        var reviewed = await tool.InspectAsync(asset, port);
        string confirmation = $"{asset.Target} {reviewed.Mac}";
        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.FlashAsync(asset, bytes, port, reviewed, ""));
        mac = "AA:BB:CC:11:22:34";
        await Assert.ThrowsAsync<InvalidOperationException>(() => tool.FlashAsync(asset, bytes, port, reviewed, confirmation));
        Assert.Equal(0, writes);
        mac = reviewed.Mac;
        await tool.FlashAsync(asset, bytes, port, reviewed, confirmation);
        Assert.Equal(1, writes);
        bytes[0x9000] = 0;
        Assert.Throws<InvalidDataException>(() => FirmwareCatalog.Verify(Asset(asset.Target, bytes), bytes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BootloaderRequiresExplicitTrueAndChecksReply(bool accepted)
    {
        int boots = 0;
        var session = new ManagementSession((raw, token) =>
        {
            if (raw[38] == 10)
            {
                boots++;
                Assert.Equal(new byte[] { 0x91, 0xc3 }, raw[39..]);
            }
            object[] result = raw[38] == 0 ? [1, 512, 320, 1, new object[] { 0, 10 }, 7] : [accepted];
            return Task.FromResult(ManagementWire.Encode(1, raw[4..20], raw[22..38], 0, result));
        }, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => FirmwareFlasher.EnterRomAsync(session, false));
        Assert.Equal(0, boots);
        if (accepted) await FirmwareFlasher.EnterRomAsync(session, true);
        else await Assert.ThrowsAsync<InvalidDataException>(() => FirmwareFlasher.EnterRomAsync(session, true));
        Assert.Equal(1, boots);
    }
}
