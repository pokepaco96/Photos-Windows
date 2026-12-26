using System.Runtime.Intrinsics.X86;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using SkiaSharp;

namespace PhotosWindows.Imaging.Tests;

/// <summary>Changing the size of a photo: by Skia and by our own version, which has to give the same pictures.</summary>
public class ResampleTests(Xunit.Abstractions.ITestOutputHelper output)
{
    /// <summary>
    /// The width or height is almost never a whole number of pixels. The last row or column was painted only in part, over
    /// black: a photo of a white wall ended in a grey line.
    /// </summary>
    [Theory]
    [InlineData(4000, 2667, 2048, 1)] // 1,365.5 → 1,366
    [InlineData(1290, 2796, 2048, 1)] // 944.9 → 945: the size of a phone screenshot
    [InlineData(1290, 2796, 2048, 6)]
    [InlineData(1290, 2796, 360, 1)]
    [InlineData(1000, 667, 300, 3)]
    [InlineData(1290, 2796, 700, 8)] // also when it gets less than half as big
    public void The_last_row_and_column_are_as_bright_as_the_rest(int width, int height, int size, int orientation)
    {
        foreach (var onlySkia in new[] { false, true })
        {
            var picture = Render(White(width, height, orientation), EditRecipe.Identity, size, onlySkia);
            Assert.DoesNotContain(picture.Pixels, value => value != 255);
        }
    }

    [Fact]
    public void Both_versions_give_the_same_picture()
    {
        Skip(!Avx2.IsSupported);
        var random = new Random(5);
        long different = 0, total = 0;
        for (var i = 0; i < 400; i++)
        {
            var (width, height) = (random.Next(5, 420), random.Next(5, 420));
            var source = Noise(random, width, height, 1 + random.Next(8));
            var crop = random.Next(3) == 0 ? new NormalizedRect(0.1, 0.05, 0.7, 0.8) : NormalizedRect.Full;
            var recipe = EditRecipe.Identity with { QuarterTurns = random.Next(4), FlipHorizontal = random.Next(2) == 0, FlipVertical = random.Next(2) == 0, Crop = crop };
            var size = Math.Max(3, (int)(Math.Max(width, height) * Math.Pow(random.NextDouble(), 1.5)));
            var (skia, own) = (Render(source, recipe, size, true), Render(source, recipe, size, false));
            Assert.Equal((skia.Width, skia.Height), (own.Width, own.Height));
            for (var p = 0; p < skia.Pixels.Length; p++)
            {
                var difference = Math.Abs(skia.Pixels[p] - own.Pixels[p]);
                Assert.True(difference <= 1, $"{width}×{height} to {size}, stored {source.Orientation}, {recipe.QuarterTurns} turns, flips {recipe.FlipHorizontal} {recipe.FlipVertical}: byte {p} is {skia.Pixels[p]} and {own.Pixels[p]}");
                different += difference;
            }

            total += skia.Pixels.Length;
        }

        output.WriteLine($"{total:N0} values, {100.0 * different / total:0.000} % one level apart");
        Assert.True(different < total * 0.01);
    }

    private static void Skip(bool condition)
    {
        if (condition) throw new InvalidOperationException("This PC has no AVX2: there is only one version.");
    }

    private static RasterImage Render(RasterImage source, EditRecipe recipe, int size, bool onlySkia)
    {
        using var stored = SkiaImageRenderer.ToBitmap(source);
        var geometry = new RenderGeometry(source.Width, source.Height, source.Orientation, recipe, size);
        using var picture = new SKBitmap(geometry.OutputInfo(stored));
        geometry.Draw(stored, new PixelArea(0, 0, source.Width, source.Height), picture, onlySkia);
        return new RasterImage(picture.Width, picture.Height, SkiaImageRenderer.GetPixelSpan(picture).ToArray());
    }

    private static RasterImage White(int width, int height, int orientation)
    {
        var pixels = new byte[width * height * 4];
        Array.Fill(pixels, (byte)255);
        return new RasterImage(width, height, pixels, orientation);
    }

    /// <summary>The hardest picture there is: every pixel has nothing to do with the next one.</summary>
    private static RasterImage Noise(Random random, int width, int height, int orientation)
    {
        var pixels = new byte[width * height * 4];
        random.NextBytes(pixels);
        for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
        return new RasterImage(width, height, pixels, orientation);
    }
}
