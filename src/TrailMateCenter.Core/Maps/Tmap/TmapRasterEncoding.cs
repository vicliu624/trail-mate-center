using K4os.Compression.LZ4;

namespace TrailMateCenter.Maps.Tmap;

internal static class TmapRasterEncoding
{
    internal static int InputBound(int decoded) => checked(decoded + decoded / 255 + 16);

    internal static (int Stored, int Decoded, ushort PixelCodec) Describe(ReadOnlySpan<byte> entry, TmapRasterStorage mode)
    {
        var stored = TmapFormat.U32(entry, 8); var decoded = TmapFormat.U32(entry, 12);
        var wire = TmapFormat.U16(entry, 16);
        var codec = (ushort)(mode == TmapRasterStorage.Lz4 && wire >= 3 ? wire - 2 : wire);
        if ((mode == TmapRasterStorage.Raw ? wire is not (1 or 2) : wire is not (3 or 4)) ||
            decoded != (codec == 1 ? 131072U : 262144U) || stored == 0 ||
            (mode == TmapRasterStorage.Raw ? stored != decoded : stored > InputBound((int)decoded)) || TmapFormat.U16(entry, 18) != 0)
            throw new InvalidDataException("Invalid raster storage mode, codec or lengths.");
        return ((int)stored, (int)decoded, codec);
    }

    internal static byte[] Decode(ReadOnlySpan<byte> entry, byte[] stored, TmapRasterStorage mode)
    {
        var info = Describe(entry, mode);
        if (stored.Length != info.Stored) throw new InvalidDataException("Truncated raster block.");
        var pixels = mode == TmapRasterStorage.Raw ? stored : new byte[info.Decoded];
        if (mode == TmapRasterStorage.Lz4 && LZ4Codec.Decode(stored, pixels) != pixels.Length)
            throw new InvalidDataException("Invalid LZ4 raster block.");
        if (TmapFormat.Crc32C(pixels) != TmapFormat.U32(entry, 20)) throw new InvalidDataException("Tile pixel CRC mismatch.");
        return pixels;
    }

    internal static byte[] Encode(byte[] pixels, TmapRasterStorage mode)
    {
        if (mode == TmapRasterStorage.Raw) return pixels;
        if (mode != TmapRasterStorage.Lz4) throw new ArgumentOutOfRangeException(nameof(mode));
        var output = new byte[LZ4Codec.MaximumOutputSize(pixels.Length)];
        var count = LZ4Codec.Encode(pixels, output);
        if (count <= 0) throw new InvalidDataException("LZ4 raster encoding failed.");
        return output.AsSpan(0, count).ToArray();
    }
}
