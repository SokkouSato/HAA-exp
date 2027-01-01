using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Haa.Core.Formation;
using Haa.Wpf.Infrastructure;

namespace Haa.Wpf.Tests;

public static class AtlasIconTests
{
    public static void Register(TestRunner runner)
    {
        runner.Add("AtlasIcon.LoadFrozenIconCropsTileFromPngAtlas", LoadFrozenIconCropsTileFromPngAtlas);
    }

    private static void LoadFrozenIconCropsTileFromPngAtlas()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"haa-atlas-{Guid.NewGuid():N}.png");
        try
        {
            static byte[] TileBytes(byte b, byte g, byte r)
            {
                var px = new byte[8 * 8 * 4];
                for (int i = 0; i < px.Length; i += 4)
                {
                    px[i] = b;
                    px[i + 1] = g;
                    px[i + 2] = r;
                    px[i + 3] = 255;
                }
                return px;
            }

            // 16x8 sheet: tile (0,0) blue, tile (1,0) red.
            var sheet = new WriteableBitmap(16, 8, 96, 96, PixelFormats.Bgra32, null);
            sheet.WritePixels(new Int32Rect(0, 0, 8, 8), TileBytes(255, 0, 0), 32, 0);
            sheet.WritePixels(new Int32Rect(8, 0, 8, 8), TileBytes(0, 0, 255), 32, 0);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(sheet));
            using (var fs = File.Create(tempFile))
            {
                encoder.Save(fs);
            }

            var path = $"{FormationCatalog.AtlasIconPathPrefix}{tempFile}|1|0|8|8";
            var icon = BitmapHelper.LoadFrozenIcon(path, 16);
            Assert.NotNull(icon);
            Assert.True(icon!.PixelWidth == 8 && icon.PixelHeight == 8,
                $"Expected an 8x8 tile, got {icon.PixelWidth}x{icon.PixelHeight}");

            var bgra = new FormatConvertedBitmap(icon, PixelFormats.Bgra32, null, 0);
            var px2 = new byte[8 * 8 * 4];
            bgra.CopyPixels(px2, 32, 0);
            Assert.True(px2[0] == 0 && px2[1] == 0 && px2[2] == 255,
                $"Expected the red tile, got B={px2[0]} G={px2[1]} R={px2[2]}");

            var downscaled = BitmapHelper.LoadFrozenIcon(path, 4);
            Assert.NotNull(downscaled);
            Assert.True(downscaled!.PixelWidth == 4,
                $"Expected a 4px downscale, got {downscaled.PixelWidth}");

            var outOfBounds = BitmapHelper.LoadFrozenIcon(
                $"{FormationCatalog.AtlasIconPathPrefix}{tempFile}|5|0|8|8", 16);
            Assert.True(outOfBounds is null, "Expected null for an out-of-bounds atlas tile");

            var missingSheet = BitmapHelper.LoadFrozenIcon(
                $"{FormationCatalog.AtlasIconPathPrefix}{tempFile}.missing|0|0|8|8", 16);
            Assert.True(missingSheet is null, "Expected null for a missing atlas sheet");

            var again = BitmapHelper.LoadFrozenIcon(path, 16);
            Assert.True(ReferenceEquals(icon, again), "Expected the cached frozen tile instance");
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }
}
