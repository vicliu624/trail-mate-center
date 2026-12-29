namespace TrailMateCenter.Protocol;

// Preserve complete wire slices. Generated protobuf setters would normalize
// duplicate singular values and re-encode unrelated fields on every edit.
internal sealed record ModuleWire(int Number, int Wire, ulong Scalar, byte[] Content, byte[] Raw)
{
    internal static List<ModuleWire> Read(byte[] bytes)
    {
        if (bytes.Length > 673) throw new InvalidDataException("Module exceeds 673 bytes");
        int offset = 0;
        ulong Varint()
        {
            ulong value = 0;
            for (int i = 0; i < 10; i++)
            {
                if (offset >= bytes.Length) throw new InvalidDataException("Truncated protobuf varint");
                byte b = bytes[offset++];
                if (i == 9 && b > 1) throw new InvalidDataException("Protobuf varint overflow");
                value |= (ulong)(b & 127) << (i * 7);
                if (b < 128) return value;
            }
            throw new InvalidDataException();
        }
        byte[] Take(ulong count)
        {
            if (count > (ulong)(bytes.Length - offset)) throw new InvalidDataException("Truncated module");
            int start = offset;
            offset += (int)count;
            return bytes[start..offset];
        }
        List<ModuleWire> Scan(int end, int depth)
        {
            if (depth > 16) throw new InvalidDataException("Protobuf nesting");
            var result = new List<ModuleWire>();
            while (offset < bytes.Length)
            {
                int start = offset;
                ulong tag = Varint();
                if (tag < 8 || tag > uint.MaxValue) throw new InvalidDataException("Protobuf tag");
                int number = (int)(tag >> 3), wire = (int)(tag & 7);
                ulong scalar = 0;
                byte[] content = [];
                switch (wire)
                {
                    case 0: scalar = Varint(); break;
                    case 1: Take(8); break;
                    case 2: content = Take(Varint()); break;
                    case 3: Scan(number, depth + 1); break;
                    case 4 when end == number: return result;
                    case 5: Take(4); break;
                    default: throw new InvalidDataException("Protobuf wire type");
                }
                result.Add(new(number, wire, scalar, content, bytes[start..offset]));
            }
            if (end != 0) throw new InvalidDataException("Unclosed protobuf group");
            return result;
        }
        return Scan(0, 0);
    }

    private static byte[] Integer(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            var part = (byte)(value & 127);
            value >>= 7;
            bytes.Add(value == 0 ? part : (byte)(part | 128));
        } while (value != 0);
        return bytes.ToArray();
    }

    internal static byte[] Numeric(int number, ulong value) =>
        [.. Integer((ulong)number << 3), .. Integer(value)];

    internal static byte[] Bytes(int number, byte[] bytes) =>
        [.. Integer(((ulong)number << 3) | 2), .. Integer((ulong)bytes.Length), .. bytes];

    internal static byte[] Replace(byte[] bytes, int number, int? row, byte[]? replacement)
    {
        var output = new List<byte>();
        int index = 0;
        bool replaced = false;
        foreach (var item in Read(bytes))
        {
            if (item.Number != number || row != null && index++ != row.Value)
            {
                output.AddRange(item.Raw);
                continue;
            }
            if (!replaced && replacement != null) output.AddRange(replacement);
            replaced = true;
        }
        if (!replaced && replacement != null) output.AddRange(replacement);
        if (output.Count > 673) throw new InvalidDataException("Module exceeds 673 bytes");
        return output.ToArray();
    }
}
