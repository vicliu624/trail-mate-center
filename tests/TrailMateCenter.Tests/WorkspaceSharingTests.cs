using System.Net.WebSockets;
using TrailMateCenter.Models;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class WorkspaceSharingTests
{
    [Theory]
    [InlineData("device", false)]
    [InlineData("tracks", true)]
    [InlineData("geocaching", false)]
    public void PublicationReceiptsAreScopedToTrackTools(string tool, bool allowed)
    {
        var caps = new ManagementCapabilities(512, 320, 1, [0, 32], 7);
        var request = ManagementWire.Encode(1, new byte[16], new byte[16], 32,
            new object[] { new byte[16], 7, 120, new byte[32] });
        var owner = Enumerable.Repeat((byte)1, 16).ToArray();
        if (allowed) Assert.Equal(32, WorkspaceProtocol.CheckRequest(tool, request, owner, caps));
        else Assert.Throws<InvalidDataException>(() => WorkspaceProtocol.CheckRequest(tool, request, owner, caps));
    }

    private readonly DeviceInfo _info = new("TrailMate", "test", 1, new Capabilities
    {
        MaxFrameLength = 512,
        CapabilitiesMask = HostLinkCapabilities.CapManagement
    });
    private readonly List<int> _calls = [];

    private Task<byte[]> Exchange(byte[] data, CancellationToken token)
    {
        int op = data[38];
        _calls.Add(op);
        object[] result = op switch
        {
            0 => [1, 512, 320, 1, new object[] { 0, 1, 2, 3, 4, 5, 8, 9, 10, 17, 21, 32, 64, 80, 112 }, 7],
            17 => [0, 1, new byte[32], new byte[] { 42 }],
            80 => [1, null!, null!],
            64 => [1, 0, 0, null!],
            _ => throw new InvalidOperationException("Unexpected forwarded request")
        };
        return Task.FromResult(ManagementWire.Encode(1, data[4..20], data[22..38], 0, result));
    }

    private static byte[] Request(int operation, byte[]? owner = null, object?[]? args = null) =>
        HostLinkCodec.Encode(new(HostLinkFrameType.ManagementRequest, 5,
            ManagementWire.Encode(1, owner ?? new byte[16], new byte[16], operation, args ?? [])));

    private static byte[] Hello => HostLinkCodec.Encode(new(HostLinkFrameType.Hello, 1, ReadOnlyMemory<byte>.Empty));

    [Theory]
    [InlineData("device", 17, 80)]
    [InlineData("tracks", 80, 64)]
    [InlineData("geocaching", 64, 17)]
    public async Task WorkspaceIsLimitedToItsOperations(string tool, int allowed, int denied)
    {
        var session = new ManagementSession(Exchange, default);
        var bridge = new WorkspaceProtocol(tool, session, _info);
        Assert.Equal(3, (await bridge.RespondAsync(Request(allowed), default))[3]);
        Assert.Empty(_calls);
        Assert.Equal(2, (await bridge.RespondAsync(Hello, default))[3]);
        var caps = await bridge.RespondAsync(Request(0), default);
        var decoded = Assert.IsType<object?[]>(ManagementWire.DecodeReply(caps[8..^2]));
        var codes = Assert.IsType<object?[]>(decoded[4]);
        Assert.Contains(allowed, codes);
        foreach (int code in new[] { denied, 4, 5, 8, 9, 10, 112 })
        {
            Assert.DoesNotContain(code, codes);
            Assert.Equal(3, (await bridge.RespondAsync(Request(code), default))[3]);
        }
        Assert.Equal(3, (await bridge.RespondAsync(Request(allowed, session.Owner), default))[3]);
        Assert.Equal(3, (await bridge.RespondAsync(Request(32, args: [new byte[16], 99, 2, new byte[32]]), default))[3]);
        Assert.Equal(0x21, (await bridge.RespondAsync(Request(allowed), default))[3]);
        Assert.Equal(new[] { 0, allowed }, _calls);
        session.Stop();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bridge.RespondAsync(Hello, default));
    }

    [Fact]
    public async Task LoopbackRequiresCorrectOriginAndOneTimeGrant()
    {
        using var host = new HostLinkWorkspace(48742);
        var session = new ManagementSession(Exchange, default);
        var link = host.Share("device", "en", new WorkspaceProtocol("device", session, _info));
        Assert.DoesNotContain("center=", link.PathAndQuery);
        var endpoint = new Uri($"ws://127.0.0.1:{host.Origin.Port}/center-usb");
        var origin = host.Origin.GetLeftPart(UriPartial.Authority);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var token = limit.Token;
        async Task<ClientWebSocket> Open(string from, string ticket)
        {
            var client = new ClientWebSocket();
            client.Options.Proxy = null;
            client.Options.SetRequestHeader("Origin", from);
            client.Options.AddSubProtocol("center." + ticket);
            try { await client.ConnectAsync(endpoint, token); return client; }
            catch { client.Dispose(); throw; }
        }
        var secret = link.Fragment[8..];
        await Assert.ThrowsAsync<WebSocketException>(() => Open("https://example.org", secret));
        await Assert.ThrowsAsync<WebSocketException>(() => Open(origin, new string('0', 64)));
        using var socket = await Open(origin, secret);
        await Assert.ThrowsAsync<WebSocketException>(() => Open(origin, secret));
        var buffer = new byte[522];
        async Task<int> RoundTrip(byte[] request)
        {
            await socket.SendAsync(request.AsMemory(), WebSocketMessageType.Binary, true, token);
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            Assert.True(result.EndOfMessage);
            return buffer[3];
        }
        Assert.Equal(2, await RoundTrip(Hello));
        Assert.Equal(0x21, await RoundTrip(Request(17)));
        host.Revoke();
        await Assert.ThrowsAnyAsync<WebSocketException>(async () => await socket.ReceiveAsync(buffer.AsMemory(), token));
        Assert.Equal(new[] { 0, 17 }, _calls);
    }
}
