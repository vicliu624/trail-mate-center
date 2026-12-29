using System.Security.Cryptography;

namespace TrailMateCenter.Protocol;

public sealed record ManagementCapabilities(int FrameBytes, int ChunkBytes, int Window,
    IReadOnlyList<int> Operations, int Schema)
{
    // MessagePack [version, session16, request16, operation 0, []].
    internal static byte[] NewRequest()
    {
        byte[] data = new byte[40];
        data[0] = 0x95;
        data[1] = 1;
        data[2] = data[20] = 0xc4;
        data[3] = data[21] = 16;
        RandomNumberGenerator.Fill(data.AsSpan(4, 16));
        RandomNumberGenerator.Fill(data.AsSpan(22, 16));
        data[39] = 0x90;
        return data;
    }

    internal static ManagementCapabilities Parse(byte[] payload)
    {
        int offset = 38;
        int Next() => offset < payload.Length ? payload[offset++] : throw new InvalidDataException();
        int U16() => (Next() << 8) | Next();
        int Number() => Next() switch
        {
            int n and < 128 => n,
            0xcc => Next(),
            0xcd => U16(),
            _ => throw new InvalidDataException()
        };
        int status = Number();
        if (status != 0) throw new InvalidOperationException($"HostLink status {status}");
        if (Next() != 0x96 || Number() != 1) throw new InvalidDataException();
        int frame = Number(), chunk = Number(), window = Number();
        int count = Next() switch
        {
            int tag and >= 0x90 and <= 0x9f => tag - 0x90,
            0xdc => U16(),
            _ => throw new InvalidDataException()
        };
        if (count > payload.Length - offset) throw new InvalidDataException();
        int[] operations = new int[count];
        for (int i = 0; i < count; i++) operations[i] = Number();
        int schema = Number();
        if (offset != payload.Length || frame == 0 || chunk == 0 || window == 0)
            throw new InvalidDataException();
        return new(frame, chunk, window, operations, schema);
    }
}
