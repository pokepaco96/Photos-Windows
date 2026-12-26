using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using SkiaSharp;

namespace PhotosWindows.Imaging.Tests;

/// <summary>
/// The viewer shows only the visible part of a photo at 100 %. That part must be, pixel for pixel, the one of the whole
/// photo: otherwise it would jump, change colour or show seams over the picture underneath.
/// </summary>
public class RegionTests
{
    private const int W = 331, H = 217;

    private static async Task<SKBitmap> WholeAsync(string path, FormatFamily family, EditRecipe recipe, int? max)
    {
        var image = await new SkiaImageRenderer([]).RenderAsync(path, family, recipe, max, new EncodeOptions(OutputFormat.Png), CancellationToken.None);
        return TestImages.DecodeBytes(image.Encoded);
    }

    private static async Task AssertSamePixelsAsync(string path, FormatFamily family, EditRecipe recipe, NormalizedRect region, int? max, int tolerance, int skipBorder)
    {
        using var whole = await WholeAsync(path, family, recipe, max);
        var part = await new SkiaImageRenderer([]).RenderRegionAsync(path, family, recipe, region, max ?? 100_000, CancellationToken.None);
        int x0 = (int)Math.Floor(region.X * whole.Width), y0 = (int)Math.Floor(region.Y * whole.Height);
        Assert.InRange(part.Width, (int)(region.Width * whole.Width), (int)(region.Width * whole.Width) + 2);
        Assert.InRange(part.Height, (int)(region.Height * whole.Height), (int)(region.Height * whole.Height) + 2);
        for (var y = skipBorder; y < part.Height - skipBorder; y++)
        {
            for (var x = skipBorder; x < part.Width - skipBorder; x++)
            {
                var i = (y * part.Width + x) * 4;
                var got = new SKColor(part.Pixels[i + 2], part.Pixels[i + 1], part.Pixels[i], part.Pixels[i + 3]);
                var expected = whole.GetPixel(x0 + x, y0 + y);
                Assert.True(TestImages.Near(got, expected, tolerance), $"({x},{y}) of the part: {got}, whole photo: {expected}");
            }
        }
    }

    private static string Photo(TempDir dir, SKEncodedImageFormat format, int orientation = 1)
    {
        using var bitmap = TestImages.Gradient(W, H, 7);
        if (format == SKEncodedImageFormat.Jpeg)
        {
            var jpeg = File.ReadAllBytes(TestImages.SaveJpeg(bitmap, dir.File($"p{orientation}.jpg")));
            // APP1 with only the EXIF orientation, right after the start of the file.
            byte[] exif = [0xFF, 0xE1, 0, 34, .. "Exif"u8, 0, 0, .. "MM"u8, 0, 42, 0, 0, 0, 8, 0, 1, 0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, (byte)orientation, 0, 0, 0, 0, 0, 0];
            File.WriteAllBytes(dir.File($"p{orientation}.jpg"), [.. jpeg.AsSpan(0, 2), .. exif, .. jpeg.AsSpan(2)]);
            return dir.File($"p{orientation}.jpg");
        }

        using var image = SKImage.FromBitmap(bitmap);
        var path = dir.File("p." + format);
        File.WriteAllBytes(path, image.Encode(format, 100).ToArray());
        return path;
    }

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg, FormatFamily.Jpeg)]
    [InlineData(SKEncodedImageFormat.Png, FormatFamily.Png)]
    [InlineData(SKEncodedImageFormat.Webp, FormatFamily.WebP)]
    public async Task A_part_has_the_same_pixels_as_the_whole_photo(SKEncodedImageFormat format, FormatFamily family)
    {
        using var dir = new TempDir();
        var path = Photo(dir, format);
        foreach (var region in new[] { new NormalizedRect(0, 0, 1, 1), new NormalizedRect(0.31, 0.42, 0.2, 0.33), new NormalizedRect(0.9, 0.9, 0.1, 0.1), new NormalizedRect(0, 0.995, 0.004, 0.005) })
        {
            await AssertSamePixelsAsync(path, family, EditRecipe.Identity, region, null, 0, 0);
        }
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)] [InlineData(6)] [InlineData(7)] [InlineData(8)]
    public async Task It_follows_the_orientation_and_the_edits(int orientation)
    {
        using var dir = new TempDir();
        var path = Photo(dir, SKEncodedImageFormat.Jpeg, orientation);
        var region = new NormalizedRect(0.22, 0.35, 0.4, 0.3);
        await AssertSamePixelsAsync(path, FormatFamily.Jpeg, EditRecipe.Identity, region, null, 0, 0);
        await AssertSamePixelsAsync(path, FormatFamily.Jpeg, new EditRecipe { QuarterTurns = 1, FlipVertical = true, Crop = new(0.1, 0.2, 0.7, 0.6), Exposure = 0.3, Vignette = 0.8 }, region, null, 0, 0);
        // Sharpening leaves the outermost pixels of what it gets as they are: one pixel around the part.
        await AssertSamePixelsAsync(path, FormatFamily.Jpeg, new EditRecipe { FlipHorizontal = true, Sharpness = 0.7 }, region, null, 0, 1);
    }

    [Fact]
    public async Task It_works_straightened_and_scaled()
    {
        using var dir = new TempDir();
        var path = Photo(dir, SKEncodedImageFormat.Jpeg);
        await AssertSamePixelsAsync(path, FormatFamily.Jpeg, new EditRecipe { StraightenDegrees = 7 }, new NormalizedRect(0.3, 0.3, 0.3, 0.4), null, 2, 1);
        // PNG: a whole JPEG at this size is decoded at 6/8 by the codec, so its pixels are not made from the same ones.
        await AssertSamePixelsAsync(Photo(dir, SKEncodedImageFormat.Png), FormatFamily.Png, EditRecipe.Identity, new NormalizedRect(0.2, 0.5, 0.3, 0.4), 240, 1, 0);
    }

    [Fact]
    public async Task Only_the_visible_part_is_kept_in_memory()
    {
        using var dir = new TempDir();
        using (var big = new SKBitmap(new SKImageInfo(8000, 6000, SKColorType.Bgra8888, SKAlphaType.Opaque)))
        {
            big.Erase(SKColors.SteelBlue);
            TestImages.SaveJpeg(big, dir.File("48mp.jpg"), 80);
        }

        var renderer = new SkiaImageRenderer([]);
        await renderer.RenderRegionAsync(dir.File("48mp.jpg"), FormatFamily.Jpeg, EditRecipe.Identity, new NormalizedRect(0, 0, 0.01, 0.01), 100_000, CancellationToken.None);
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        process.Refresh();
        var (before, peak) = (process.PrivateMemorySize64, 0L);
        var work = renderer.RenderRegionAsync(dir.File("48mp.jpg"), FormatFamily.Jpeg, EditRecipe.Identity, new NormalizedRect(0.4, 0.8, 0.2, 0.2), 100_000, CancellationToken.None);
        while (!work.IsCompleted)
        {
            process.Refresh();
            peak = Math.Max(peak, process.PrivateMemorySize64 - before);
            await Task.Delay(2);
        }

        var part = await work;
        Assert.Equal((1600, 1200), (part.Width, part.Height));
        Assert.True(peak < 90L << 20, $"{peak >> 20} MB for a 7 MB part (the whole photo needs 183 MB)");
    }

    [Theory]
    [InlineData(1.0, 1.0)]
    [InlineData(0.995, 0.2)]
    [InlineData(-3, 5)]
    public void A_crop_at_the_very_edge_is_kept_inside(double x, double y)
    {
        var crop = new NormalizedRect(x, y, 0.5, 0.5).Clamp();
        Assert.InRange(crop.X, 0, 0.99);
        Assert.InRange(crop.X + crop.Width, 0.01, 1);
        Assert.InRange(crop.Y + crop.Height, 0.01, 1);
    }
}
