using System.Security.Cryptography;
using System.Net.WebSockets;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Data.Sqlite;
using Org.BouncyCastle.Math.EC.Rfc8032;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;
using TrailMateCenter.Transport;
using TrailMateCenter.ViewModels;
using TrailMateCenter.Views;

namespace TrailMateCenter.Tests;

[Collection("Navigation UI")]
public sealed class DeviceFleetTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory();
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(32);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(64);

    public DeviceFleetTests() => Ed25519.GeneratePublicKey(_seed, 0, _key, 32);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(true);
    }

    private sealed class Ports : ISerialPortEnumerator
    {
        public Task<IReadOnlyList<SerialPortInfo>> GetPortsAsync(CancellationToken token) =>
            Task.FromResult<IReadOnlyList<SerialPortInfo>>([new() { PortName = "A" }, new() { PortName = "B" }, new() { PortName = "reserved" }]);
    }

    private DeviceEndpoint Create(string port, byte identity, FakeTransport fake, bool valid = true)
    {
        var store = Enumerable.Repeat(identity, 16).ToArray();
        var hash = SHA256.HashData(_key)[..16];
        var address = SHA256.HashData((byte[])[.. SHA256.HashData("lxmf.delivery"u8)[..10], .. hash])[..16];
        fake.OnWriteAsync = bytes =>
        {
            var codec = new HostLinkCodec();
            codec.Append(bytes.Span);
            var frame = codec.DrainFrames().Single();
            if (frame.Type == HostLinkFrameType.Hello)
            {
                byte[] hello = [1, 0, 0, 2, 0, 4, 0, 0, 1, 65, 1, 66];
                fake.Inject(HostLinkCodec.Encode(new(HostLinkFrameType.HelloAck, frame.Seq, hello)));
                return Task.CompletedTask;
            }
            var data = frame.Payload.ToArray();
            int op = data[38];
            data[38] = 0;
            var owner = data[4..20];
            var fields = Assert.IsType<object?[]>(ManagementWire.DecodeReply(data));
            object?[] result;
            switch (op)
            {
                case 0: result = [1, 512, 320, 1, new object[] { 1, 2, 17, 112, 113, 114 }, 7]; break;
                case 1: result = [_key, hash, address, 1]; break;
                case 2:
                    var signature = new byte[64];
                    byte[] proof = [.. "trailmate.hostlink.author/v1\0"u8, .. ManagementWire.Encode(1, owner, fields[0], _key, 1)];
                    Ed25519.Sign(_seed, 0, proof, 0, proof.Length, signature, 0);
                    if (!valid) signature[0] ^= 1;
                    result = [_key, hash, address, 1, signature];
                    break;
                case 17:
                    byte[] doc = Encoding.UTF8.GetBytes($"TMSET7\nschema.version=u8:7\ndocument.kind=enum:working\nid=u8:{identity}\nEND\n");
                    result = [0, doc.Length, SHA256.HashData(doc), doc];
                    break;
                case 112: result = [1, store, new byte[16], 1, 256, 16, 15, null]; break;
                default: throw new InvalidOperationException();
            }
            fake.Inject(HostLinkCodec.Encode(new(HostLinkFrameType.ManagementResponse, frame.Seq,
                ManagementWire.Encode(1, owner, data[22..38], 0, result))));
            return Task.CompletedTask;
        };
        return new DeviceEndpoint(port, _root.FullName, _ => fake);
    }

    private static void Receive(FakeTransport fake, string value)
    {
        var writer = new HostLinkBufferWriter();
        writer.WriteUInt32(1);
        writer.WriteUInt32(42);
        writer.WriteUInt32(0);
        writer.WriteByte(0);
        writer.WriteUInt32(0);
        writer.WriteString(value);
        fake.Inject(HostLinkCodec.Encode(new(HostLinkFrameType.EvRxMsg, 77, writer.ToArray())));
    }

    [Fact]
    public async Task SameAuthorAndNodeDifferentStoresCannotMixOnPortReassignment()
    {
        var a = new FakeTransport();
        var b = new FakeTransport();
        var first = Create("A", 1, a);
        var second = Create("B", 2, b);
        await Task.WhenAll(first.OpenAsync(default), second.OpenAsync(default));
        Assert.NotNull(first.HistoryKey);
        Assert.NotNull(second.HistoryKey);
        Assert.NotEqual(first.HistoryKey, second.HistoryKey);
        Receive(a, "alpha");
        Receive(b, "beta");
        first.Live.AddOrUpdateNodeInfo(new(42, "A", null, null, 0, DateTimeOffset.UtcNow, 31, 120, null));
        second.Live.AddOrUpdateNodeInfo(new(42, "B", null, null, 0, DateTimeOffset.UtcNow, 32, 121, null));
        await first.DisposeAsync();
        Assert.True(b.IsOpen);
        Receive(b, "beta2");
        await second.DisposeAsync();
        await using var moved = Create("B", 1, new FakeTransport());
        await moved.OpenAsync(default);
        Assert.Equal("alpha", Assert.Single(moved.PriorMessages).Text);
        Assert.Equal("A", Assert.Single(moved.PriorNodes).ShortName);
        await using var other = Create("A", 2, new FakeTransport());
        await other.OpenAsync(default);
        Assert.Equal(2, other.PriorMessages.Count);
        Assert.Equal("B", Assert.Single(other.PriorNodes).ShortName);
        await using var untrusted = Create("C", 1, new FakeTransport(), false);
        await untrusted.OpenAsync(default);
        Assert.Null(untrusted.HistoryKey);
        Assert.Empty(untrusted.PriorMessages);
        Assert.NotNull(untrusted.Warning);
    }

    [AvaloniaFact]
    public async Task SharedToolsReadOnlyTheSelectedUsbEndpoint()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var token = timeout.Token;
        var a = new FakeTransport();
        var b = new FakeTransport();
        await using var fleet = new DeviceFleetViewModel(new Ports(), p => p == "reserved",
            p => p == "A" ? Create(p, 1, a) : Create(p, 2, b))
        { WorkspacePort = 48746 };
        await fleet.RefreshCommand.ExecuteAsync(null);
        fleet.Port = fleet.Available[0];
        await fleet.AddCommand.ExecuteAsync(null);
        var first = fleet.Selected!;
        fleet.Port = Assert.Single(fleet.Available);
        await fleet.AddCommand.ExecuteAsync(null);
        var second = fleet.Selected!;
        Assert.Throws<InvalidOperationException>(() => fleet.ShareSelected(first, "device", "en", first.Session));
        Assert.Throws<InvalidOperationException>(() => fleet.ShareSelected(second, "device", "en", first.Session));

        async Task<ClientWebSocket> Open(DeviceSlot slot)
        {
            var link = fleet.ShareSelected(slot, "device", "zh-Hans", slot.Session);
            var client = new ClientWebSocket();
            client.Options.Proxy = null;
            client.Options.SetRequestHeader("Origin", link.GetLeftPart(UriPartial.Authority));
            client.Options.AddSubProtocol("center." + link.Fragment[8..]);
            await client.ConnectAsync(new Uri($"ws://127.0.0.1:{link.Port}/center-usb"), token);
            return client;
        }
        async Task<string> Read(ClientWebSocket socket)
        {
            async Task<byte[]> Exchange(HostLinkFrame frame)
            {
                var buffer = new byte[522];
                await socket.SendAsync(HostLinkCodec.Encode(frame).AsMemory(), WebSocketMessageType.Binary, true, token);
                var received = await socket.ReceiveAsync(buffer.AsMemory(), token);
                return buffer[..received.Count];
            }
            Assert.Equal(2, (await Exchange(new(HostLinkFrameType.Hello, 1, ReadOnlyMemory<byte>.Empty)))[3]);
            var data = ManagementWire.Encode(1, new byte[16], new byte[16], 17, new object?[] { 0, 320, null });
            var response = await Exchange(new(HostLinkFrameType.ManagementRequest, 2, data));
            var body = Assert.IsType<object?[]>(ManagementWire.DecodeReply(response[8..^2]));
            return Encoding.UTF8.GetString((byte[])body[3]!);
        }

        using var beta = await Open(second);
        var before = a.Writes.Count;
        Assert.Contains("id=u8:2", await Read(beta));
        Assert.Equal(before, a.Writes.Count);
        fleet.Selected = first;
        await Assert.ThrowsAnyAsync<WebSocketException>(async () =>
            await beta.ReceiveAsync(new byte[522].AsMemory(), token));
        using var alpha = await Open(first);
        Assert.Contains("id=u8:1", await Read(alpha));
        await fleet.RemoveCommand.ExecuteAsync(null);
        await Assert.ThrowsAnyAsync<WebSocketException>(async () =>
            await alpha.ReceiveAsync(new byte[522].AsMemory(), token));
        Assert.True(b.IsOpen);
    }

    [AvaloniaFact]
    public async Task LiveDeviceSwitchKeepsSettingsMapAndMessagesSeparate()
    {
        var ports = new Ports();
        var a = new FakeTransport();
        var b = new FakeTransport();
        await using var vm = new DeviceFleetViewModel(ports, p => p == "reserved",
            p => p == "A" ? Create(p, 1, a) : Create(p, 2, b));
        var window = new Window { Content = new DeviceFleetView { DataContext = vm }, Width = 1200, Height = 720 };
        try
        {
            window.Show();
            await vm.RefreshCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.Available.Count);
            vm.Port = vm.Available[0];
            await vm.AddCommand.ExecuteAsync(null);
            var alpha = Assert.Single(vm.Devices);
            vm.Port = Assert.Single(vm.Available);
            await vm.AddCommand.ExecuteAsync(null);
            var beta = vm.Selected!;
            Assert.NotSame(alpha, beta);
            Assert.NotSame(alpha.Map, beta.Map);
            Assert.NotSame(alpha.Chat, beta.Chat);
            Assert.NotEqual(alpha.Session!.Owner, beta.Session!.Owner);
            Assert.Empty(vm.Available);
            var filtered = new AvailablePorts(ports, vm.Occupied);
            Assert.Equal("reserved", Assert.Single(await filtered.GetPortsAsync(default)).PortName);
            await Task.WhenAll(alpha.Settings!.ReadCommand.ExecuteAsync(null), beta.Settings!.ReadCommand.ExecuteAsync(null));
            Assert.Equal("1", alpha.Settings.Fields.Single(f => f.Key == "id").Value);
            Assert.Equal("2", beta.Settings.Fields.Single(f => f.Key == "id").Value);
            Receive(a, "alpha");
            Receive(b, "beta");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("alpha", Assert.Single(alpha.Messages));
            Assert.Contains("beta", Assert.Single(beta.Messages));
            vm.Selected = alpha;
            alpha.Page = 2;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            Assert.Contains(window.GetVisualDescendants().OfType<NativeSettingsView>(), v => v.DataContext == alpha.Settings);
            await vm.RemoveCommand.ExecuteAsync(null);
            Assert.False(a.IsOpen);
            Assert.True(b.IsOpen);
            Assert.Same(beta, vm.Selected);
            Assert.False(vm.Occupied("A"));
        }
        finally { window.Close(); }
    }
}
