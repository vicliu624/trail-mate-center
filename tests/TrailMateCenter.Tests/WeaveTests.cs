using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using TrailMateCenter.Aprs;
using TrailMateCenter.Services;
using TrailMateCenter.Storage;
using TrailMateCenter.Transport;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class WeaveTests
{
    private sealed class Usb(byte[] bytes) : MemoryStream(bytes)
    {
        public List<string> Commands { get; } = [];
        public override void Write(ReadOnlySpan<byte> buffer) => Commands.Add(Encoding.ASCII.GetString(buffer));
    }

    [Fact]
    public void UsbCommandsValidateFrameAndCrc()
    {
        Assert.Equal(0xcbf43926u, WeavePackets.Crc("123456789"u8));
        byte[] pixels = new byte[153600];
        pixels[1] = 0xf8;
        string header = "boot\nWIFI_USB STATUS wifi=1 ip=192.0.2.10\nWIFI_USB IS phase=5 error=0\n" +
            $"WEAVE_RGB565 320 240 640 153600 {WeavePackets.Crc(pixels):X8}\n";
        byte[] input = [.. Encoding.ASCII.GetBytes(header), .. pixels, .. "\nWEAVE_CAPTURE_DONE\n"u8];
        using var usb = new Usb(input);
        var result = WeaveUsb.Query(usb, true, default);
        Assert.Equal(new[] { "WVSTATUS\n", "WVISSTATUS\n", "WVSCREEN\n" }, usb.Commands);
        Assert.Contains("phase=5", result.Internet);
        Assert.Equal(pixels, result.Screen);
        input[header.Length + 12] ^= 1;
        Assert.Throws<InvalidDataException>(() => WeaveUsb.Query(new Usb(input), true, default));
    }

    private static byte[] Journal()
    {
        byte[] record = new byte[888];
        "WVK1"u8.CopyTo(record);
        record[4] = record[5] = record[6] = record[8] = record[16] = record[24] = 1;
        var line = "TEST-1>APRS,WIDE1-1:!3430.00S/07015.00W>test"u8;
        record[40] = (byte)line.Length;
        line.CopyTo(record.AsSpan(44));
        BinaryPrimitives.WriteUInt32LittleEndian(record.AsSpan(884), WeavePackets.Crc(record.AsSpan(0, 884)));
        return record;
    }

    [AvaloniaFact]
    public async Task ImportedRfPacketCanBeMappedWithoutTransmission()
    {
        await using var client = new AprsIsClient();
        WeavePacket? located = null;
        var vm = new WeaveViewModel(new SerialPortEnumerator(), client, _ => false, p => located = p);
        var window = new Window { Content = new WeaveView { DataContext = vm }, Width = 960, Height = 740 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var bytes = Journal();
            await vm.ImportAsync(new MemoryStream(bytes), default);
            vm.LocateCommand.Execute(null);
            Assert.Equal(-34.5, located!.Latitude);
            Assert.Equal(-70.25, located.Longitude);
            Assert.Equal("Weave RF", located.Origin);
            Assert.Equal(0, client.Status.QueueLength);
            await Assert.ThrowsAsync<InvalidDataException>(() => vm.ImportAsync(new MemoryStream([.. bytes, .. bytes]), default));
            bytes[56] ^= 1;
            await Assert.ThrowsAsync<InvalidDataException>(() => vm.ImportAsync(new MemoryStream(bytes), default));
            Assert.Single(vm.Packets);
        }
        finally { window.Close(); }
    }

    [Theory]
    [InlineData("verified", "12345", true)]
    [InlineData("unverified", "12345", false)]
    [InlineData("verified", "-1", false)]
    public async Task LoopbackOnlySendsAfterPositiveLogin(string status, string pass, bool allow)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var token = deadline.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await using var client = new AprsIsClient();
        var received = new TaskCompletionSource<WeavePacket>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Packet += (_, packet) => { if (packet.Origin == "Center RX") received.TrySetResult(packet); };
        client.ApplySettings(new AprsSettings
        {
            Enabled = true,
            ServerHost = "127.0.0.1",
            ServerPort = ((IPEndPoint)listener.LocalEndpoint).Port,
            IgateCallsign = "TEST",
            IgateSsid = 1,
            Passcode = pass
        });
        using var server = await listener.AcceptTcpClientAsync(token);
        var stream = server.GetStream();
        var reader = new StreamReader(stream, Encoding.ASCII);
        await stream.WriteAsync("# test server\r\n"u8.ToArray(), token);
        Assert.StartsWith("user TEST-1 pass " + pass, await reader.ReadLineAsync(token));
        client.Enqueue("TEST-1>APRS:>hello", null);
        var outbound = reader.ReadLineAsync(token).AsTask();
        Assert.False(outbound.IsCompleted);
        var incoming = $"# logresp TEST-1 {status}, server TEST\r\n" + new string('x', 512) + "\r\n" +
            "PEER>APRS:!3100.00N/12100.00E>\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(incoming), token);
        var packet = await received.Task.WaitAsync(token);
        Assert.Equal(31d, packet.Latitude);
        Assert.Equal(121d, packet.Longitude);
        if (allow) Assert.Equal("TEST-1>APRS:>hello", await outbound);
        else
        {
            client.ApplySettings(new AprsSettings());
            Assert.Null(await outbound);
        }
    }

    [Fact]
    public void RejectWrongLoginAndInjectedFilter()
    {
        var settings = new AprsSettings { IgateCallsign = "TEST", Passcode = "12345" };
        Assert.Throws<InvalidDataException>(() => AprsIsFeed.LoginResult("# logresp OTHER verified", settings));
        Assert.Throws<InvalidDataException>(() => AprsIsFeed.Login(settings with { Filter = "x\r\nBAD" }));
    }
}
