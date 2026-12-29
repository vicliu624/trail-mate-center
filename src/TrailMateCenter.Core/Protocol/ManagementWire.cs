using System.Text;

namespace TrailMateCenter.Protocol;

public sealed class ManagementException(int status) : IOException($"HostLink management status {status}")
{
    public int Status { get; } = status;
}

// The firmware uses a bounded subset of MessagePack. Never deserialize arbitrary CLR types.
internal static class ManagementWire
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal static byte[] Encode(params object?[] fields) => EncodeBounded(fields, 512);
    internal static byte[] EncodeDraft(params object?[] fields) => EncodeBounded(fields, 32768);

    private static byte[] EncodeBounded(object?[] fields, int maximum)
    {
        using var stream = new MemoryStream();
        void Byte(int value) => stream.WriteByte((byte)value);
        void Big(ulong n, int width)
        {
            for (int i = width - 1; i >= 0; i--) Byte((int)(n >> (8 * i)));
        }
        void Length(int count, int small, int large)
        {
            if (count > maximum) throw new InvalidDataException();
            Byte(count < 256 ? small : large);
            Big((ulong)count, count < 256 ? 1 : 2);
        }
        void Write(object? value, int depth)
        {
            if (depth > 12 || stream.Length > maximum) throw new InvalidDataException();
            switch (value)
            {
                case null: Byte(0xc0); break;
                case bool flag: Byte(flag ? 0xc3 : 0xc2); break;
                case int negative when negative < 0:
                    if (negative >= -32) Byte(negative);
                    else
                    {
                        int width = negative >= sbyte.MinValue ? 1 : negative >= short.MinValue ? 2 : 4;
                        Byte(width == 1 ? 0xd0 : width == 2 ? 0xd1 : 0xd2);
                        Big(unchecked((uint)negative), width);
                    }
                    break;
                case int or uint or ushort or byte or long or ulong:
                    ulong n = Convert.ToUInt64(value);
                    if (n < 128) Byte((int)n);
                    else if (n <= 255) { Byte(0xcc); Big(n, 1); }
                    else if (n <= 65535) { Byte(0xcd); Big(n, 2); }
                    else if (n <= uint.MaxValue) { Byte(0xce); Big(n, 4); }
                    else { Byte(0xcf); Big(n, 8); }
                    break;
                case byte[] binary:
                    Length(binary.Length, 0xc4, 0xc5);
                    stream.Write(binary);
                    break;
                case string text:
                    var bytes = Utf8.GetBytes(text);
                    if (bytes.Length < 32) Byte(0xa0 + bytes.Length);
                    else Length(bytes.Length, 0xd9, 0xda);
                    stream.Write(bytes);
                    break;
                case object?[] items:
                    if (items.Length > 512) throw new InvalidDataException();
                    if (items.Length < 16) Byte(0x90 + items.Length);
                    else { Byte(0xdc); Big((ulong)items.Length, 2); }
                    foreach (var item in items) Write(item, depth + 1);
                    break;
                default: throw new InvalidDataException();
            }
        }
        Write(fields, 0);
        if (stream.Length > maximum) throw new InvalidDataException("HostLink payload too large");
        return stream.ToArray();
    }

    internal static object? DecodeReply(byte[] data) => Decode(data, true);
    internal static object? DecodeDocument(byte[] data) => Decode(data, false);
    internal static object? DecodeDraft(byte[] data) => Decode(data, false, 32768);

    // Signed manifest and attachment files use deterministic CMP1. The larger
    // bound applies only to complete files, never to the transport decoder.
    internal static object?[] DecodeTrackFile(byte[] data)
    {
        if (Decode(data, false, 294912) is not object?[] fields ||
            !data.AsSpan().SequenceEqual(EncodeBounded(fields, 294912)))
            throw new InvalidDataException("Noncanonical track file");
        return fields;
    }

    private static object? Decode(byte[] data, bool reply, int maximum = 512)
    {
        if (data.Length > maximum) throw new InvalidDataException();
        int offset = reply ? 38 : 0;
        int Next() => offset < data.Length ? data[offset++] : throw new InvalidDataException();
        ulong Big(int width)
        {
            ulong n = 0;
            while (width-- > 0) n = (n << 8) | (byte)Next();
            return n;
        }
        byte[] Take(int count)
        {
            if (count > data.Length - offset) throw new InvalidDataException();
            offset += count;
            return data[(offset - count)..offset];
        }
        object? Read(int depth)
        {
            if (depth > 12) throw new InvalidDataException();
            int tag = Next();
            switch (tag)
            {
                case < 128: return tag;
                case >= 0xe0: return tag - 256;
                case 0xd0: return (int)unchecked((sbyte)Next());
                case 0xd1: return (int)unchecked((short)Big(2));
                case 0xd2: return unchecked((int)Big(4));
                case >= 0x90 and <= 0x9f:
                case 0xdc:
                    int count = tag == 0xdc ? (int)Big(2) : tag - 0x90;
                    if (count > data.Length - offset) throw new InvalidDataException();
                    var items = new object?[count];
                    for (int i = 0; i < count; i++) items[i] = Read(depth + 1);
                    return items;
                case >= 0xa0 and <= 0xbf: return Utf8.GetString(Take(tag - 0xa0));
                case 0xc0: return null;
                case 0xc2: case 0xc3: return tag == 0xc3;
                case 0xc4: case 0xc5: return Take((int)Big(tag == 0xc4 ? 1 : 2));
                case >= 0xcc and <= 0xcf:
                    var value = Big(1 << (tag - 0xcc));
                    if (value <= int.MaxValue) return (int)value;
                    return value;
                case 0xd9: case 0xda: return Utf8.GetString(Take((int)Big(tag == 0xd9 ? 1 : 2)));
                default: throw new InvalidDataException();
            }
        }
        if (reply)
        {
            if (Read(0) is not int status) throw new InvalidDataException();
            if (status != 0) throw new ManagementException(status);
        }
        var body = Read(0);
        if (offset != data.Length) throw new InvalidDataException();
        return body;
    }
}
