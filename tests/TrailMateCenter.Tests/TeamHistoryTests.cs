using System.Buffers.Binary;
using System.Text;
using TrailMateCenter.Protocol;
using TrailMateCenter.Services;

namespace TrailMateCenter.Tests;

public sealed class TeamHistoryTests
{
    private static byte[] Record(byte version, byte kind, byte[] payload)
    {
        var h = new byte[version == 1 ? 16 : 20];
        h[0] = 67;
        h[1] = 72;
        h[2] = version;
        h[3] = 1;
        h[8] = 42;
        if (version == 2) h[12] = kind;
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(h.Length - 4), (ushort)payload.Length);
        return [.. h, .. payload];
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReassemblesMixedVersionsAndRejectsChangedMedia(bool change)
    {
        var team = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var text = new string('x', 283) + "山";
        var location = new byte[19];
        BinaryPrimitives.WriteInt32LittleEndian(location, -337000000);
        BinaryPrimitives.WriteInt32LittleEndian(location.AsSpan(4), 1510000000);
        var command = new byte[14];
        command[0] = 2;
        byte[] data = [.. Record(1, 1, Encoding.UTF8.GetBytes(text)), .. Record(2, 2, location), .. Record(2, 3, command)];
        var session = new ManagementSession((raw, token) =>
        {
            int code = raw[38];
            raw[38] = 0;
            var args = Assert.IsType<object?[]>(ManagementWire.DecodeReply(raw));
            object?[] result;
            switch (code)
            {
                case 0: result = [1, 512, 320, 1, new object[] { 112, 118 }, 7]; break;
                case 112: result = [1, new byte[16], new byte[16], 1, 256, 16, 15, new object[] { team, 9, 2 }]; break;
                case 118:
                    Assert.Equal(team, (byte[])args[2]!);
                    Assert.Equal(9, args[3]);
                    int start = (int)args[4]!;
                    Assert.Equal(start == 0 ? 0 : data.Length, args[5]);
                    Assert.Equal(start == 0 ? 0 : 7, args[6]);
                    result = [team, 9, start, data.Length, start > 0 && change ? 8 : 7,
                        data[start..Math.Min(data.Length, start + 300)]];
                    break;
                default: throw new InvalidOperationException();
            }
            return Task.FromResult(ManagementWire.Encode(1, raw[4..20], raw[22..38], 0, result));
        }, default);
        var task = TeamHistory.ReadAsync(session, null, default);
        if (change) { await Assert.ThrowsAsync<InvalidDataException>(() => task); return; }
        var history = await task;
        Assert.Equal("0102030405060708", history.Team);
        Assert.Equal(3, history.Rows.Count);
        Assert.Equal("MoveTo", history.Rows[0].Kind);
        Assert.Equal(-337000000, history.Rows[1].LatitudeE7);
        Assert.Equal(1510000000, history.Rows[1].LongitudeE7);
        Assert.Equal(text, history.Rows[2].Text);
        Assert.Equal(42u, history.Rows[2].Peer);
    }

    [Fact]
    public void TruncationAndUnrecognizedPayloadsAreNotSilentlyIgnored()
    {
        Assert.Empty(TeamHistory.Parse([]));
        Assert.Throws<InvalidDataException>(() => TeamHistory.Parse(Record(2, 1, [1, 2])[..^1]));
        Assert.Throws<InvalidDataException>(() => TeamHistory.Parse(Record(2, 3, new byte[14])));
        Assert.Throws<InvalidDataException>(() => TeamHistory.Parse(Record(2, 2, new byte[10])));
        Assert.Throws<InvalidDataException>(() => TeamHistory.Parse(Record(2, 9, [])));
    }
}
