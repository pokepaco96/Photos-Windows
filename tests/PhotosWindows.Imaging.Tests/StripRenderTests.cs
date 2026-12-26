using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using SkiaSharp;

namespace PhotosWindows.Imaging.Tests;

/// <summary>Pictures drawn in strips at the same time, and given as pixels: the same bytes as in one go and encoded.</summary>
[Collection("Tone")]
public class StripRenderTests
{
    private static readonly EditRecipe Edited = EditRecipe.Identity with { Exposure = 0.3, Contrast = 0.2, Vignette = 0.4, Sharpness = 0.3 };

    private static RasterImage Picture(int width, int height, int orientation = 1, bool transparent = false)
    {
        var random = new Random(width + height);
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(transparent ? SKColors.Transparent : SKColors.SkyBlue);
            using var paint = new SKPaint { IsAntialias = true };
            for (var i = 0; i < 150; i++)
            {
                paint.Color = new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256), transparent ? (byte)random.Next(256) : (byte)255);
                canvas.DrawCircle(random.Next(width), random.Next(height), random.Next(2, 60), paint);
            }
        }

        return new RasterImage(width, height, SkiaImageRenderer.GetPixelSpan(bitmap).ToArray(), orientation);
    }

    public static TheoryData<int, int?, double, bool> Cases()
    {
        var cases = new TheoryData<int, int?, double, bool>();
        foreach (var transparent in new[] { false, true })
        {
            foreach (var size in new int?[] { null, 700, 480, 190 }) cases.Add(1, size, 0, transparent); // same size, little and big reductions
            cases.Add(6, 480, 0, transparent);
            cases.Add(3, 700, 7.5, transparent); // straightened
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Strips_give_the_same_bytes_as_one_pass(int orientation, int? size, double straighten, bool transparent)
    {
        var source = Picture(800, 610, orientation, transparent);
        var recipe = Edited with { StraightenDegrees = straighten, Crop = new NormalizedRect(0.05, 0.1, 0.8, 0.75) };
        var renderer = new SkiaImageRenderer([]);
        var normal = RenderGeometry.MinStripPixels;
        try
        {
            RenderGeometry.MinStripPixels = int.MaxValue;
            var whole = await renderer.RenderPixelsAsync(source, recipe, size, CancellationToken.None);
            RenderGeometry.MinStripPixels = 4000;
            for (var i = 0; i < 5; i++)
            {
                var strips = await renderer.RenderPixelsAsync(source, recipe, size, CancellationToken.None);
                Assert.Equal((whole.Width, whole.Height), (strips.Width, strips.Height));
                Assert.True(whole.Pixels.AsSpan().SequenceEqual(strips.Pixels));
            }
        }
        finally
        {
            RenderGeometry.MinStripPixels = normal;
        }
    }

    [Theory]
    [InlineData(false, 500)]
    [InlineData(true, 500)]
    [InlineData(false, null)]
    public async Task Pixels_are_the_picture_that_would_have_been_encoded(bool transparent, int? size)
    {
        var source = Picture(640, 420, 6, transparent);
        var renderer = new SkiaImageRenderer([]);
        var pixels = await renderer.RenderPixelsAsync(source, Edited, size, CancellationToken.None);
        var png = await renderer.RenderAsync(source, Edited, size, new EncodeOptions(OutputFormat.Png), CancellationToken.None);
        var decoded = await renderer.DecodeOrientedAsync(png.Encoded, 10_000, CancellationToken.None);
        Assert.Equal((png.Width, png.Height), (pixels.Width, pixels.Height));
        Assert.True(decoded.Pixels.AsSpan().SequenceEqual(pixels.Pixels));
        // And encoding them afterwards gives the same file: this is how the viewer saves what it has shown.
        var direct = await renderer.RenderAsync(source, Edited, size, EncodeOptions.ThumbnailJpeg, CancellationToken.None);
        var later = await ((IImageRenderer)renderer).EncodeAsync(pixels, EncodeOptions.ThumbnailJpeg, CancellationToken.None);
        if (!transparent) Assert.True(direct.Encoded.AsSpan().SequenceEqual(later.Encoded));
        else Assert.InRange(Difference(await renderer.DecodeOrientedAsync(direct.Encoded, 10_000, CancellationToken.None), await renderer.DecodeOrientedAsync(later.Encoded, 10_000, CancellationToken.None)), 0, 1); // rounding; colours multiplied twice gave 10.4
    }

    /// <summary>Mean difference between two pictures, in levels.</summary>
    private static double Difference(RasterImage a, RasterImage b) => a.Pixels.Zip(b.Pixels).Average(p => Math.Abs(p.First - p.Second));

    /// <summary>Audit of 2026-12-25: they came already multiplied by the transparency, and what is shown multiplies them again.</summary>
    [Fact]
    public async Task Transparent_colours_are_given_whole()
    {
        var pixels = new byte[4 * 64 * 64];
        for (var i = 0; i < pixels.Length; i += 4) (pixels[i], pixels[i + 1], pixels[i + 2], pixels[i + 3]) = (40, 120, 200, 128);
        var given = await new SkiaImageRenderer([]).RenderPixelsAsync(new RasterImage(64, 64, pixels), EditRecipe.Identity, null, CancellationToken.None);
        for (var c = 0; c < 4; c++) Assert.InRange(given.Pixels[4 * 1000 + c], pixels[c] - 2, pixels[c] + 2);
    }
}
