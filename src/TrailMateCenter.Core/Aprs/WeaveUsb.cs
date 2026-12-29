using System.Diagnostics;
using System.Globalization;
using System.IO.Ports;
using System.Text;

namespace TrailMateCenter.Aprs;

public sealed record WeaveSnapshot(string Wifi, string Internet, byte[]? Screen);

public static class WeaveUsb
{
    public static Task<WeaveSnapshot> ReadAsync(string name, bool screen, CancellationToken token) =>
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
            return Query(port.BaseStream, screen, token);
        }, token);

    internal static WeaveSnapshot Query(Stream stream, bool screen, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        int Read(byte[] target, int offset, int count)
        {
            while (timer.Elapsed.TotalSeconds < (screen ? 40 : 7))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    var n = stream.Read(target, offset, count);
                    if (n == 0) throw new EndOfStreamException();
                    return n;
                }
                catch (TimeoutException) { }
            }
            throw new TimeoutException("APRS-Weave USB");
        }
        string Until(string prefix)
        {
            var single = new byte[1];
            while (true)
            {
                var line = new StringBuilder();
                while (true)
                {
                    Read(single, 0, 1);
                    if (single[0] == 10) break;
                    if (line.Length >= 1024) throw new InvalidDataException("Weave line length");
                    if (single[0] != 13) line.Append((char)single[0]);
                }
                var text = line.ToString();
                if (text.StartsWith("WIFI_USB ERROR ", StringComparison.Ordinal)) throw new IOException(text);
                if (text.StartsWith(prefix, StringComparison.Ordinal)) return text;
            }
        }
        stream.Write("WVSTATUS\n"u8);
        var wifi = Until("WIFI_USB STATUS wifi=");
        stream.Write("WVISSTATUS\n"u8);
        var internet = Until("WIFI_USB IS phase=");
        byte[]? data = null;
        if (screen)
        {
            stream.Write("WVSCREEN\n"u8);
            var header = Until("WEAVE_RGB565 ").Split(' ');
            if (header is not ["WEAVE_RGB565", "320", "240", "640", "153600", string digest] ||
                digest.Length != 8 || !uint.TryParse(digest, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var crc))
                throw new InvalidDataException("Weave RGB565 header");
            data = new byte[153600];
            for (int i = 0; i < data.Length;) i += Read(data, i, data.Length - i);
            if (Until("WEAVE_CAPTURE_DONE") != "WEAVE_CAPTURE_DONE" || WeavePackets.Crc(data) != crc)
                throw new InvalidDataException("Weave RGB565 CRC");
        }
        return new(wifi[9..], internet[9..], data);
    }
}
