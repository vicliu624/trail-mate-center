using System.Text;
using TrailMateCenter.Aprs;

namespace TrailMateCenter.Tests;

public sealed class WeaveDraftTests
{
    private sealed class Duplex(string replies) : MemoryStream(Encoding.ASCII.GetBytes(replies))
    {
        public List<string> Requests { get; } = [];
        public override void Write(ReadOnlySpan<byte> data) => Requests.Add(Encoding.ASCII.GetString(data));
        public override void Write(byte[] bytes, int offset, int count) => Write(bytes.AsSpan(offset, count));
    }

    [Fact]
    public void RequiresStatusAndMatchingReceipt()
    {
        var folder = Environment.GetEnvironmentVariable("TRAILMATE_WEAVE_DIR");
        string expected = folder == null ? "WVDRAFT\tB0A7CB0A\tTEST-1\tVisit ridge" :
            File.ReadAllText(Path.Combine(folder, "weave-draft-wire.txt")).TrimEnd('\r', '\n');
        var bytes = WeaveDraft.Encode("test-1", "Visit ridge", out var crc);
        using var stream = new Duplex("WIFI_USB STATUS wifi=1\r\nWEAVE_DRAFT PENDING B0A7CB0A\n");
        WeaveDraft.Offer(stream, bytes, crc, default);
        Assert.Equal(new[] { "WVSTATUS\n", expected + "\n" }, stream.Requests);
        using var mismatch = new Duplex("WIFI_USB STATUS wifi=0\nWEAVE_DRAFT PENDING 12345678\n");
        Assert.Throws<InvalidDataException>(() => WeaveDraft.Offer(mismatch, bytes, crc, default));
        using var other = new Duplex("unrelated\n");
        Assert.Throws<EndOfStreamException>(() => WeaveDraft.Offer(other, bytes, crc, default));
        Assert.Single(other.Requests);
    }

    [Theory]
    [InlineData("TEST-16", "a")]
    [InlineData("TEST\n", "a")]
    [InlineData("TEST", "x\nWVSTOP")]
    [InlineData("TEST", "abc{1")]
    [InlineData("TEST", "测试")]
    public void RejectsInvalidInput(string call, string message) =>
        Assert.Throws<ArgumentException>(() => WeaveDraft.Encode(call, message, out _));
}
