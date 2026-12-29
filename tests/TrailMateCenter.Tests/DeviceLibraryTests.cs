using System.Text;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class DeviceLibraryTests
{
    private readonly byte[] _store = Enumerable.Repeat((byte)1, 16).ToArray();
    private readonly byte[] _context = Enumerable.Repeat((byte)2, 16).ToArray();
    private bool _legacy;
    private bool _wrongTotal;
    private int _historyReads;
    private readonly byte[] _message = Encoding.UTF8.GetBytes(new string('x', 299) + "山");

    private Task<byte[]> Exchange(byte[] frame, CancellationToken token)
    {
        int op = frame[38];
        frame[38] = 0;
        var request = Assert.IsType<object?[]>(ManagementWire.DecodeReply(frame));
        if (op >= 115)
        {
            Assert.Equal(_store, (byte[])request[0]!);
            Assert.Equal(_context, (byte[])request[1]!);
            var fixture = Environment.GetEnvironmentVariable("TRAILMATE_SYNC_ROWS");
            if (!_wrongTotal && !string.IsNullOrEmpty(fixture))
            {
                int row = op switch
                {
                    115 => (int)request[2]!,
                    116 => 2 + (int)request[2]!,
                    117 => (int)request[8]! == 0 ? 4 : 5,
                    _ => throw new InvalidDataException()
                };
                if (op == 117) _historyReads++;
                byte[] native = Convert.FromHexString(File.ReadAllLines(fixture)[row]);
                return Task.FromResult<byte[]>([.. frame[..39], .. native]);
            }
        }
        object?[] result;
        switch (op)
        {
            case 0: result = [1, 512, 320, 1, _legacy ? new object[] { 112 } : new object[] { 112, 115, 116, 117 }, 7]; break;
            case 112: result = [1, _store, _context, 1, 256, 16, 15, null]; break;
            case 115:
                result = (int)request[2]! == 0 ? [0, new object?[] { 42, Array.Empty<byte>(), "", "", "Trail",
                    1, 0, 255, 255, -337000000, 1510000000, -950, null }] : [1, null];
                break;
            case 116:
                result = (int)request[2]! == 0 ? [0, 1, new object[] { 0, 42, Array.Empty<byte>(), "", 10, 2 }] : [1, 1, null];
                break;
            case 117:
                _historyReads++;
                Assert.Equal(9, request.Length);
                Assert.Equal(42, request[4]);
                Assert.Equal(10, request[6]);
                var offset = (int)request[8]!;
                result = [0, _wrongTotal && offset > 0 ? 2 : 1, new object?[] { 42, 123, 0, 0, null, null, _message.Length,
                    offset, _message[offset..Math.Min(offset + 300, _message.Length)], null }];
                break;
            default: throw new InvalidOperationException();
        }
        return Task.FromResult(ManagementWire.Encode(1, frame[4..20], frame[22..38], 0, result));
    }

    [Fact]
    public async Task SyncReadsFullUtf8AndDoesNotMarkRead()
    {
        var library = new DeviceLibrary(new ManagementSession(Exchange, default));
        var peer = Assert.Single(await library.RefreshAsync(null, default));
        Assert.Equal("Trail", peer.Alias);
        Assert.True(peer.Contact);
        Assert.Equal(-337000000, peer.LatE7);
        Assert.Equal(-950, peer.Rssi10);
        var thread = Assert.Single(library.Threads);
        var page = await library.HistoryAsync(thread, 0, null, default);
        Assert.Equal(1, page.Total);
        Assert.Equal(Encoding.UTF8.GetString(_message), Assert.Single(page.Rows).Text);
        Assert.Equal(2, _historyReads);
        Assert.Equal(2, thread.Unread);
    }

    [Fact]
    public async Task HistoryRejectsChangedCountOrDeviceContext()
    {
        _wrongTotal = true;
        var library = new DeviceLibrary(new ManagementSession(Exchange, default));
        await library.RefreshAsync(null, default);
        var thread = Assert.Single(library.Threads);
        await Assert.ThrowsAsync<InvalidDataException>(() => library.HistoryAsync(thread, 0, null, default));
        _context[0] ^= 1;
        await Assert.ThrowsAsync<InvalidDataException>(() => library.HistoryAsync(thread, 0, null, default));
        Assert.Equal(2, _historyReads);
    }

    [Fact]
    public async Task LegacyFirmwareNeverReceivesNewOperations()
    {
        _legacy = true;
        var library = new DeviceLibrary(new ManagementSession(Exchange, default));
        await Assert.ThrowsAsync<NotSupportedException>(() => library.RefreshAsync(null, default));
        Assert.Equal(0, _historyReads);
    }
}
