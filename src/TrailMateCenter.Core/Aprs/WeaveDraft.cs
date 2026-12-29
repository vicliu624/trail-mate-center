using System.Diagnostics;
using System.IO.Ports;
using System.Text;
using System.Text.RegularExpressions;

namespace TrailMateCenter.Aprs;

// This command offers an in-memory draft only. It cannot select RF, operate
// PTT, save a message or authorize transmission on the companion.
public static class WeaveDraft
{
    internal static byte[] Encode(string recipient, string text, out uint checksum)
    {
        recipient = recipient.ToUpperInvariant();
        if (!Regex.IsMatch(recipient, @"^[A-Z0-9]{1,6}(?:-(?:[0-9]|1[0-5]))?\z") ||
            text.Length is 0 or > 67 || text.Any(c => c is < ' ' or > '~' or '|' or '~' or '{'))
            throw new ArgumentException("CALL[-SSID] · ASCII 1–67 · × | ~ {");
        string data = recipient + "\t" + text;
        checksum = WeavePackets.Crc(Encoding.ASCII.GetBytes(data));
        return Encoding.ASCII.GetBytes($"WVDRAFT\t{checksum:X8}\t{data}\n");
    }

    public static Task OfferAsync(string portName, string recipient, string text, CancellationToken token)
    {
        var bytes = Encode(recipient, text, out var crc);
        return Task.Run(() =>
        {
            using var port = new SerialPort(portName, 115200)
            {
                DtrEnable = false,
                RtsEnable = false,
                ReadTimeout = 250,
                WriteTimeout = 1500
            };
            port.Open();
            port.DiscardInBuffer();
            Offer(port.BaseStream, bytes, crc, token);
        }, token);
    }

    internal static void Offer(Stream stream, byte[] bytes, uint crc, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        string Reply(string prefix)
        {
            var line = new StringBuilder();
            var one = new byte[1];
            while (clock.Elapsed.TotalSeconds < 6)
            {
                token.ThrowIfCancellationRequested();
                try { if (stream.Read(one, 0, 1) == 0) throw new EndOfStreamException(); }
                catch (TimeoutException) { continue; }
                if (one[0] == 10)
                {
                    var reply = line.ToString();
                    line.Clear();
                    if (reply.StartsWith("WIFI_USB ERROR ", StringComparison.Ordinal)) throw new IOException(reply);
                    if (reply.StartsWith(prefix, StringComparison.Ordinal)) return reply;
                    continue;
                }
                if (line.Length > 1024) throw new InvalidDataException("APRS-Weave");
                if (one[0] != 13) line.Append((char)one[0]);
            }
            throw new TimeoutException("APRS-Weave USB");
        }
        stream.Write("WVSTATUS\n"u8);
        Reply("WIFI_USB STATUS wifi=");
        token.ThrowIfCancellationRequested();
        stream.Write(bytes);
        if (Reply("WEAVE_DRAFT ") != $"WEAVE_DRAFT PENDING {crc:X8}")
            throw new InvalidDataException("Draft acknowledgement");
    }
}
