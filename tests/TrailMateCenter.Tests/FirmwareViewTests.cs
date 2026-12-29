using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Logging.Abstractions;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.Storage;
using TrailMateCenter.Transport;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class FirmwareViewTests
{
    private sealed class Ports(FakeTransport transport) : ISerialPortEnumerator
    {
        public Task<IReadOnlyList<SerialPortInfo>> GetPortsAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<SerialPortInfo>>([new SerialPortInfo
            {
                PortName = transport.IsOpen ? "COM7" : "COM8", PnpDeviceId = @"USB\VID_303A\AABBCC112233"
            }]);
    }

    private sealed class Release : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] image = Enumerable.Repeat((byte)255, 120000).ToArray();
            foreach (int start in new[] { 0, 65536 })
            {
                image[start] = 0xe9;
                image[start + 12] = 9;
                image[start + 13] = 0;
            }
            Convert.FromHexString("AA50010200900000005000006E767300").CopyTo(image, 32768);
            var release = JsonSerializer.Serialize(new
            {
                tag_name = "v1.2.3",
                draft = false,
                prerelease = false,
                assets = new[] { new { name = "trail-mate-tdeck-webflash.bin", size = image.Length,
                    digest = "sha256:" + Convert.ToHexString(SHA256.HashData(image)),
                    browser_download_url = "https://github.com/vicliu624/trail-mate/releases/download/v1.2.3/trail-mate-tdeck-webflash.bin" } }
            });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri!.Host == "github.com" ? new ByteArrayContent(image) : new StringContent(release)
            });
        }
    }

    [AvaloniaFact]
    public async Task SwitchPortsAndConfirmBeforeWriting()
    {
        var fake = new FakeTransport();
        fake.OnWriteAsync = data =>
        {
            var codec = new HostLinkCodec();
            codec.Append(data.Span);
            var frame = codec.DrainFrames().Single();
            if (frame.Type == HostLinkFrameType.Hello)
            {
                byte[] hello = [1, 0, 0, 2, 0, 4, 0, 0, 1, 65, 1, 66];
                fake.Inject(HostLinkCodec.Encode(new(HostLinkFrameType.HelloAck, frame.Seq, hello)));
            }
            else
            {
                var raw = frame.Payload.ToArray();
                object[] body = raw[38] == 0 ? [1, 512, 320, 1, new object[] { 0, 10 }, 7] : [true];
                fake.Inject(HostLinkCodec.Encode(new(HostLinkFrameType.ManagementResponse, frame.Seq,
                    ManagementWire.Encode(1, raw[4..20], raw[22..38], 0, body))));
            }
            return Task.CompletedTask;
        };
        await using var client = new HostLinkClient(NullLogger<HostLinkClient>.Instance, new LogStore(), new SessionStore(), _ => fake);
        await client.ConnectAsync(new SerialEndpoint("COM7"), new ConnectionOptions { AutoReconnect = false }, default);
        int writes = 0;
        string mac = "AA:BB:CC:11:22:34";
        var tool = new FirmwareFlasher(args =>
        {
            if (args[0] == "version") return Task.FromResult("5.2.0");
            Assert.False(fake.IsOpen);
            Assert.Contains("COM8", args);
            if (args.Contains("read-mac")) return Task.FromResult("MAC: " + mac);
            writes++;
            return Task.FromResult("Hash of data verified.\nHash of data verified.");
        });
        using var http = new HttpClient(new Release());
        var vm = new FirmwareViewModel(client, new Ports(fake), new FirmwareCatalog(http), tool);
        var view = new FirmwareView { DataContext = vm };
        var window = new Window { Content = view, Width = 900, Height = 800 };
        try
        {
            window.Show();
            view.GetVisualDescendants().OfType<Expander>().Single().IsExpanded = true;
            Dispatcher.UIThread.RunJobs();
            await vm.CheckCommand.ExecuteAsync(null);
            vm.Selected = Assert.Single(vm.Assets);
            await vm.DownloadCommand.ExecuteAsync(null);
            Assert.True(vm.Verified, vm.Status);
            vm.BootConsent = true;
            await vm.EnterCommand.ExecuteAsync(null);
            Assert.False(fake.IsOpen, vm.Status);
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.True(vm.Reserved);
            vm.Port = Assert.Single(vm.AvailablePorts);
            await vm.InspectCommand.ExecuteAsync(null);
            Assert.False(vm.Inspected);
            mac = "AA:BB:CC:11:22:33";
            await vm.InspectCommand.ExecuteAsync(null);
            Assert.True(vm.Inspected, vm.Status);
            await vm.FlashCommand.ExecuteAsync(null);
            Assert.Equal(0, writes);
            vm.Confirmation = "tdeck " + mac;
            vm.FlashConsent = true;
            await vm.FlashCommand.ExecuteAsync(null);
            Assert.Equal(1, writes);
            Assert.False(vm.Reserved);
            Assert.False(vm.Inspected);
        }
        finally { window.Close(); }
    }
}
