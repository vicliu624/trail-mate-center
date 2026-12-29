using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Text;

namespace TrailMateCenter.Aprs;

public sealed record WeaveSample(WeavePacket? Packet, uint Dropped, ulong Boot, ulong Id);

// Receive-only USB adapter. No packet is ever handed to the APRS-IS sender.
public static class WeaveMonitor
{
    public static Task ListenAsync(string name, Action<WeaveSample> observe, CancellationToken token) =>
        Task.Run(() =>
        {
            using var port = new SerialPort(name, 115200)
            {
                DtrEnable = false,
                RtsEnable = false,
                ReadTimeout = 250,
                WriteTimeout = 1500
            };
            port.Open();
            port.DiscardInBuffer();
            Listen(port.BaseStream, observe, token);
        }, token);

    internal static void Listen(Stream stream, Action<WeaveSample> observe, CancellationToken token)
    {
        var clock = Stopwatch.StartNew();
        var frame = new byte[888];
        var one = new byte[1];
        void Fill(byte[] target)
        {
            int offset = 0;
            while (offset < target.Length)
            {
                token.ThrowIfCancellationRequested();
                if (clock.Elapsed.TotalSeconds > 4) throw new TimeoutException("APRS-Weave USB");
                try
                {
                    int n = stream.Read(target, offset, target.Length - offset);
                    if (n == 0) throw new EndOfStreamException();
                    offset += n;
                }
                catch (TimeoutException) { }
            }
        }
        string Line()
        {
            while (true)
            {
                var line = new StringBuilder();
                while (true)
                {
                    Fill(one);
                    if (one[0] == 10) break;
                    if (one[0] != 13) line.Append((char)one[0]);
                    if (line.Length > 1024) throw new InvalidDataException("APRS-Weave header length");
                }
                string text = line.ToString();
                if (text == "WIFI_USB ERROR FRAME") throw new NotSupportedException("WVSTART");
                if (text.StartsWith("WIFI_USB ERROR ", StringComparison.Ordinal)) throw new IOException(text);
                if (text.StartsWith("WEAVE_LIVE", StringComparison.Ordinal)) return text;
            }
        }
        ulong boot = 0, last = 0;
        uint losses = 0;
        token.ThrowIfCancellationRequested();
        stream.Write("WVSTART\n"u8);
        if (Line() != "WEAVE_LIVE_READY 1") throw new InvalidDataException("APRS-Weave live version");
        try
        {
            observe(new(null, 0, 0, 0));
            while (!token.IsCancellationRequested)
            {
                clock.Restart();
                stream.Write("WVPOLL\n"u8);
                if (Line().Split(' ') is not ["WEAVE_LIVE", string size, string dropped] ||
                    size is not ("0" or "888") ||
                    !uint.TryParse(dropped, NumberStyles.None, CultureInfo.InvariantCulture, out uint loss) || loss < losses)
                    throw new InvalidDataException("APRS-Weave live header");
                if (size == "0")
                {
                    if (loss != losses) observe(new(null, loss, boot, last));
                    losses = loss;
                    token.WaitHandle.WaitOne(250);
                    continue;
                }
                Fill(frame);
                if (Line() != "WEAVE_LIVE_DONE") throw new InvalidDataException("APRS-Weave frame incomplete");
                using var buffer = new MemoryStream(frame, false);
                var item = WeavePackets.ImportAsync(buffer, token).GetAwaiter().GetResult().Single();
                ulong id = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(16));
                ulong current = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(frame.AsSpan(24));
                if (id <= last || boot != 0 && current != boot) throw new InvalidDataException("APRS-Weave session changed");
                losses = loss;
                boot = current;
                last = id;
                observe(new(item, loss, boot, last));
            }
        }
        finally
        {
            try { stream.Write("WVSTOP\n"u8); }
            catch (IOException) { }
            catch (TimeoutException) { }
        }
    }
}
