using System.Buffers.Binary;
using System.Text;
using TrailMateCenter.Aprs;

namespace TrailMateCenter.Tests;

public sealed class WeaveMonitorTests
{
    private sealed class Duplex(byte[] input) : MemoryStream(input)
    {
        public List<string> Requests { get; } = [];
        public override void Write(ReadOnlySpan<byte> data) => Requests.Add(Encoding.ASCII.GetString(data));
        public override int Read(byte[] target, int offset, int count) => base.Read(target, offset, Math.Min(count, 11));
    }

    private static byte[] Sample()
    {
        var folder = Environment.GetEnvironmentVariable("TRAILMATE_WEAVE_DIR");
        if (folder != null) return File.ReadAllBytes(Path.Combine(folder, "weave-sample-live.bin"));
        using var stream = new MemoryStream();
        stream.Write("WEAVE_LIVE_READY 1\n"u8);
        for (int i = 1; i <= 8; i++)
        {
            var bytes = new byte[888];
            "WVK1"u8.CopyTo(bytes);
            bytes[4] = 1;
            bytes[5] = (byte)(i % 2 == 0 ? 2 : 1);
            bytes[8] = bytes[16] = (byte)i;
            bytes[24] = 1;
            var line = "TEST-1>APRS:!3430.00S/07015.00W>field"u8;
            bytes[40] = (byte)line.Length;
            line.CopyTo(bytes.AsSpan(44));
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(884), WeavePackets.Crc(bytes.AsSpan(0, 884)));
            stream.Write("WEAVE_LIVE 888 2\n"u8);
            stream.Write(bytes);
            stream.Write("\nWEAVE_LIVE_DONE\n"u8);
        }
        return stream.ToArray();
    }

    [Fact]
    public void PollsBoundedFeedAndStopsWithoutSendingAnyTraffic()
    {
        using var stream = new Duplex(Sample());
        using var cancel = new CancellationTokenSource();
        var packets = new List<WeaveSample>();
        WeaveMonitor.Listen(stream, row =>
        {
            if (row.Packet == null) return;
            packets.Add(row);
            if (packets.Count == 8) cancel.Cancel();
        }, cancel.Token);
        Assert.Equal(8, packets.Count);
        for (int i = 0; i < packets.Count; i++)
        {
            Assert.Equal((ulong)i + 1, packets[i].Id);
            Assert.Equal(2u, packets[i].Dropped);
            Assert.Equal(i % 2 == 0 ? "Weave RF" : "Weave IS", packets[i].Packet!.Origin);
            Assert.Equal(-34.5, packets[i].Packet!.Latitude);
            Assert.Equal(-70.25, packets[i].Packet!.Longitude);
        }
        Assert.Equal("WVSTART\n", stream.Requests[0]);
        Assert.All(stream.Requests.Skip(1).Take(8), s => Assert.Equal("WVPOLL\n", s));
        Assert.Equal("WVSTOP\n", stream.Requests[9]);
        Assert.Equal(10, stream.Requests.Count);
    }

    [Fact]
    public void RejectsCorruptSampleAndStopsSubscription()
    {
        var bytes = Sample();
        bytes[110] ^= 1;
        using var stream = new Duplex(bytes);
        Assert.Throws<InvalidDataException>(() => WeaveMonitor.Listen(stream, s => Assert.Null(s.Packet), default));
        Assert.Equal("WVSTOP\n", stream.Requests.Last());
    }

    [Fact]
    public void LegacyFirmwareDoesNotStartPolling()
    {
        using var stream = new Duplex("WIFI_USB ERROR FRAME\r\n"u8.ToArray());
        Assert.Throws<NotSupportedException>(() => WeaveMonitor.Listen(stream, _ => { }, default));
        Assert.Equal("WVSTART\n", Assert.Single(stream.Requests));
    }
}
