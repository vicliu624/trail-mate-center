using SkiaSharp;
using TrailMateCenter.Maps.Tmap;

namespace TrailMateCenter.Tests;

public sealed class TmapTerrainShadeTests
{
    [Theory]
    [InlineData(8, 100, 80)]
    [InlineData(16, 2000, 2000)]
    public async Task LinearHeightPlaneMatchesAnalyticalIlluminationAcrossEveryPixel(int zoom, int x, int y)
    {
        var root = Path.Combine(Path.GetTempPath(), "center-terrain-plane-" + Guid.NewGuid().ToString("N"));
        var sourceZoom = Math.Min(zoom, 15); var scale = 1 << (zoom - sourceZoom);
        try
        {
            for (var tx = x / scale - 1; tx <= x / scale + 1; tx++)
                for (var ty = y / scale - 1; ty <= y / scale + 1; ty++)
                {
                    using var input = new SKBitmap(256, 256);
                    for (var py = 0; py < 256; py++) for (var px = 0; px < 256; px++)
                        {
                            var height = 1000 + ((tx + ty) * 256d + px + py) / 64;
                            var encoded = checked((int)((height + 32768) * 256));
                            input.SetPixel(px, py, new SKColor((byte)(encoded >> 16), (byte)(encoded >> 8), (byte)encoded));
                        }
                    var path = Path.Combine(root, "tmap-elevation-cache", sourceZoom.ToString(), tx.ToString(), ty + ".png");
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var image = SKImage.FromBitmap(input); using var data = image.Encode(SKEncodedImageFormat.Png, 100);
                    using var file = File.Create(path); data.SaveTo(file);
                }
            using var sources = new TmapRasterSources(root);
            using var bitmap = new SKBitmap(new SKImageInfo(256, 256, SKColorType.Rgba8888, SKAlphaType.Opaque));
            bitmap.Erase(new SKColor(200, 100, 50));
            await sources.Shade(bitmap, zoom, x, y, CancellationToken.None);
            for (var py = 0; py < 256; py++)
            {
                var latitude = Math.Atan(Math.Sinh(Math.PI * (1 - 2 * (y * 256d + py + .5) / (256d * (1 << zoom)))));
                var spacing = 156543.03392804097 / (1 << zoom) * Math.Cos(latitude);
                var slope = 1d / 64 / scale / spacing;
                var light = (slope + .7071067811865476) / Math.Sqrt(1 + 2 * slope * slope);
                var factor = .65 + .45 * light;
                var expected = new SKColor((byte)(200 * factor), (byte)(100 * factor), (byte)(50 * factor));
                for (var px = 0; px < 256; px++) Assert.Equal(expected, bitmap.GetPixel(px, py));
            }
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
}
