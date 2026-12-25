using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;

namespace PhotosWindows.Imaging.Tests;

/// <summary>The version that works on eight pixels at a time against the simple one, which is the definition.</summary>
[Collection("Tone")] // both switch the same setting
public class ToneVectorTests
{
    [Fact]
    public void Every_control_gives_the_same_picture_in_both_versions()
    {
        var random = new Random(20261224);
        double worstMean = 0;
        for (var round = 0; round < 400; round++)
        {
            double Value(double min) => random.Next(3) == 0 ? 0 : min + random.NextDouble() * (1 - min);
            var recipe = EditRecipe.Identity with
            {
                Exposure = Value(-1) * 2, Temperature = Value(-1), Tint = Value(-1), Highlights = Value(-1), Shadows = Value(-1), Brightness = Value(-1), Contrast = Value(-1),
                Vibrance = Value(-1), Saturation = Value(-1), BlackAndWhite = Value(0), Vignette = Value(0), Sharpness = Value(0),
            };
            var (width, height) = (random.Next(1, 90), random.Next(1, 60));
            var (max, mean) = Compare(Picture(random, width, height, transparent: round % 4 == 0), width, height, recipe);
            Assert.True(max <= 1, $"{max} levels, round {round}, {recipe}");
            if (recipe.Brightness == 0) Assert.Equal(0, max); // the only step that is not exactly the same operation
            worstMean = Math.Max(worstMean, mean);
        }

        Assert.True(worstMean < 0.01, $"mean difference {worstMean}");
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(-0.3)]
    [InlineData(0.6)]
    [InlineData(1)]
    public void Every_colour_is_right_with_brightness_and_shadows(double brightness)
    {
        // 256 × 256 greens and reds for several blues: the power is worked out apart from the rest when shadows change too.
        var recipe = EditRecipe.Identity with { Brightness = brightness, Shadows = 0.4 };
        for (var blue = 0; blue < 256; blue += 51)
        {
            var pixels = new byte[256 * 256 * 4];
            for (var i = 0; i < 256 * 256; i++) (pixels[i * 4], pixels[i * 4 + 1], pixels[i * 4 + 2], pixels[i * 4 + 3]) = ((byte)blue, (byte)(i >> 8), (byte)i, 255);
            var (max, mean) = Compare(pixels, 256, 256, recipe);
            Assert.True(max <= 1 && mean < 0.001, $"{max} {mean}");
        }
    }

    [Theory]
    [InlineData(0.4)]
    [InlineData(0.77)]
    [InlineData(1.3)]
    [InlineData(2.5)]
    public unsafe void The_power_is_the_one_of_the_library(double power)
    {
        if (!Avx2.IsSupported || !Fma.IsSupported) return; // the simple version is used there
        var table = new ToneProcessor.PowerTable(power);
        var random = new Random(5);
        var values = stackalloc float[8];
        fixed (double* inverse = table.Inverse, value = table.Value, series = table.Series)
        {
            for (var round = 0; round < 50_000; round++)
            {
                // From 1 down to 2^-23, and both ends of the range.
                for (var i = 0; i < 8; i++) values[i] = (float)Math.Pow(2, -23 * random.NextDouble());
                if (round % 100 == 0) (values[0], values[1], values[2]) = (0, 1, MathF.BitDecrement(1));
                var actual = ToneProcessor.PowerTable.Of(Vector256.Load(values), inverse, value, series);
                for (var i = 0; i < 8; i++)
                {
                    var expected = Math.Pow(values[i], power);
                    Assert.True(Math.Abs(actual[i] - expected) <= expected * 1e-7, $"{values[i]:R}^{power}: {actual[i]:R}, not {expected:R}");
                }
            }
        }
    }

    [Fact]
    public void Sharpening_in_groups_of_rows_is_the_same_as_from_a_copy()
    {
        var random = new Random(3);
        foreach (var (width, height) in new[] { (3, 3), (4, 5), (9, 17), (33, 18), (64, 200), (101, 517) })
        {
            var source = Picture(random, width, height, transparent: height % 2 == 1);
            var expected = (byte[])source.Clone();
            const float K = 0.7f * 0.9f;
            for (var y = 1; y < height - 1; y++)
            {
                for (var x = 1; x < width - 1; x++)
                {
                    for (var c = 0; c < 3; c++)
                    {
                        var i = (y * width + x) * 4 + c;
                        var value = source[i] * (1 + 4 * K) - K * (source[i - 4] + source[i + 4] + source[i - width * 4] + source[i + width * 4]);
                        expected[i] = (byte)Math.Clamp((int)MathF.Round(value), 0, source[(y * width + x) * 4 + 3]);
                    }
                }
            }

            foreach (var vectors in new[] { false, true })
            {
                var actual = Apply(source, width, height, EditRecipe.Identity with { Sharpness = 0.7 }, vectors);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"{width}×{height}, vectors {vectors}");
            }
        }
    }

    [Fact]
    public unsafe void In_place_and_from_one_picture_to_another_give_the_same_whatever_the_groups_of_rows()
    {
        var random = new Random(11);
        var before = ToneProcessor.MinBandPixels;
        try
        {
            for (var round = 0; round < 300; round++)
            {
                var (width, height) = (random.Next(1, 70), random.Next(1, 90));
                var recipe = EditRecipe.Identity with
                {
                    Exposure = random.Next(2) * 0.4, Shadows = random.Next(2) * 0.5, Brightness = random.Next(2) * 0.3, Vignette = random.Next(2) * 0.6, Sharpness = random.Next(3) * 0.5,
                };
                var source = Picture(random, width, height, transparent: round % 3 == 0);
                ToneProcessor.MinBandPixels = int.MaxValue; // one group
                var expected = Apply(source, width, height, recipe, vectors: true);

                ToneProcessor.MinBandPixels = random.Next(1, 400);
                Assert.True(expected.AsSpan().SequenceEqual(Apply(source, width, height, recipe, vectors: true)), $"in place, round {round}: {width}×{height}, {recipe}");

                // The source is a piece of a wider picture, which must stay as it was.
                var stride = (width + 5) * 4;
                var wide = new byte[stride * height];
                random.NextBytes(wide);
                for (var y = 0; y < height; y++) source.AsSpan(y * width * 4, width * 4).CopyTo(wide.AsSpan(y * stride));
                var same = (byte[])wide.Clone();
                var actual = new byte[source.Length];
                fixed (byte* from = wide, to = actual) ToneProcessor.Apply(from, stride, to, width, height, recipe);
                Assert.True(expected.AsSpan().SequenceEqual(actual), $"to another, round {round}: {width}×{height}, {recipe}");
                Assert.True(same.AsSpan().SequenceEqual(wide));
            }
        }
        finally
        {
            ToneProcessor.MinBandPixels = before;
        }
    }

    [Fact]
    public async Task The_direct_way_of_the_editor_gives_the_same_as_drawing_the_photo_first()
    {
        var random = new Random(12);
        IImageRenderer renderer = new SkiaImageRenderer([]);
        var direct = 0;
        for (var round = 0; round < 300; round++)
        {
            var (width, height) = (random.Next(2, 120), random.Next(2, 90));
            var source = new RasterImage(width, height, Picture(random, width, height, transparent: false), random.Next(3) == 0 ? random.Next(2, 9) : 1);
            var (w, h) = (0.2 + random.NextDouble() * 0.8, 0.2 + random.NextDouble() * 0.8);
            var recipe = EditRecipe.Identity with
            {
                Crop = random.Next(3) == 0 ? NormalizedRect.Full : new NormalizedRect(random.NextDouble() * (1 - w), random.NextDouble() * (1 - h), w, h),
                QuarterTurns = random.Next(4) == 0 ? random.Next(4) : 0, FlipHorizontal = random.Next(6) == 0,
                Exposure = random.Next(2) * 0.4, Vignette = random.Next(2) * 0.6, Sharpness = random.Next(2) * 0.5,
            };
            using var bitmap = SkiaImageRenderer.ToBitmap(source);
            var geometry = new RenderGeometry(width, height, source.Orientation, recipe.Normalize(), 1600);
            var whole = new PixelArea(0, 0, width, height);
            if (geometry.PlainPiece(whole) is not null) direct++;
            using var drawn = geometry.Draw(bitmap, whole);
            var expected = Apply(drawn.GetPixelSpan().ToArray(), drawn.Width, drawn.Height, recipe with { Vignette = 0, Sharpness = 0 }, vectors: true);
            ToneProcessor.Apply(expected, drawn.Width, drawn.Height, EditRecipe.Identity with { Vignette = recipe.Vignette, Sharpness = recipe.Sharpness }, geometry.Placement);

            var actual = await renderer.RenderPixelsAsync(source, recipe, 1600, CancellationToken.None);
            Assert.Equal((drawn.Width, drawn.Height), (actual.Width, actual.Height));
            Assert.True(expected.AsSpan().SequenceEqual(actual.Pixels), $"round {round}: {width}×{height}, {source.Orientation}, {recipe}");
        }

        Assert.InRange(direct, 60, 250); // both ways were tried
    }

    /// <summary>The editor keeps the photo turned and cropped, and does only the colours again. What is saved is done in one go.</summary>
    [Fact]
    public async Task First_the_shape_and_then_the_colours_is_the_same_as_both_at_once()
    {
        var random = new Random(31);
        IImageRenderer renderer = new SkiaImageRenderer([]);
        for (var round = 0; round < 300; round++)
        {
            var (width, height) = (random.Next(2, 160), random.Next(2, 120));
            var source = new RasterImage(width, height, Picture(random, width, height, transparent: false), random.Next(3) == 0 ? random.Next(2, 9) : 1);
            var (w, h) = (0.2 + random.NextDouble() * 0.8, 0.2 + random.NextDouble() * 0.8);
            var recipe = EditRecipe.Identity with
            {
                Crop = random.Next(3) == 0 ? NormalizedRect.Full : new NormalizedRect(random.NextDouble() * (1 - w), random.NextDouble() * (1 - h), w, h),
                QuarterTurns = random.Next(4), FlipHorizontal = random.Next(2) == 0, FlipVertical = random.Next(2) == 0, StraightenDegrees = random.Next(2) * (random.NextDouble() * 20 - 10),
                Exposure = random.Next(2) * 0.4, Brightness = random.Next(2) * -0.3, Shadows = random.Next(2) * 0.5, Vibrance = random.Next(2) * 0.6, Vignette = random.Next(2) * 0.6, Sharpness = random.Next(2) * 0.5,
            };
            var size = random.Next(40, 200);
            var together = await renderer.RenderPixelsAsync(source, recipe, size, CancellationToken.None);
            var shaped = await renderer.RenderPixelsAsync(source, recipe.ShapeOnly(), size, CancellationToken.None);
            var both = await renderer.RenderPixelsAsync(shaped, recipe.ColoursOnly(), size, CancellationToken.None);
            Assert.Equal((together.Width, together.Height), (both.Width, both.Height));
            Assert.True(shaped.IsOpaque);
            Assert.True(together.Pixels.AsSpan().SequenceEqual(both.Pixels), $"round {round}: {width}×{height}, {source.Orientation}, {size}, {recipe}");
        }
    }

    [Fact]
    public void A_part_of_the_picture_has_the_vignette_of_its_place()
    {
        var random = new Random(9);
        var recipe = EditRecipe.Identity with { Vignette = 0.8 };
        var whole = Picture(random, 120, 80, transparent: false);
        var part = new byte[50 * 30 * 4];
        for (var y = 0; y < 30; y++) whole.AsSpan(((y + 21) * 120 + 37) * 4, 50 * 4).CopyTo(part.AsSpan(y * 50 * 4));
        ToneProcessor.Apply(whole, 120, 80, recipe);
        ToneProcessor.Apply(part, 50, 30, recipe, new RenderPlacement(37, 21, 120, 80));
        for (var y = 0; y < 30; y++) Assert.True(whole.AsSpan(((y + 21) * 120 + 37) * 4, 50 * 4).SequenceEqual(part.AsSpan(y * 50 * 4, 50 * 4)));
    }

    private static (int Max, double Mean) Compare(byte[] source, int width, int height, EditRecipe recipe)
    {
        var simple = Apply(source, width, height, recipe, false);
        var vectors = Apply(source, width, height, recipe, true);
        var (max, sum) = (0, 0L);
        for (var i = 0; i < simple.Length; i++)
        {
            var d = Math.Abs(simple[i] - vectors[i]);
            max = Math.Max(max, d);
            sum += d;
        }

        return (max, sum / (double)simple.Length);
    }

    private static byte[] Apply(byte[] source, int width, int height, EditRecipe recipe, bool vectors)
    {
        var copy = (byte[])source.Clone();
        ToneProcessor.UseVectors = vectors && Avx2.IsSupported;
        try
        {
            ToneProcessor.Apply(copy, width, height, recipe);
        }
        finally
        {
            ToneProcessor.UseVectors = Avx2.IsSupported;
        }

        return copy;
    }

    private static byte[] Picture(Random random, int width, int height, bool transparent)
    {
        var pixels = new byte[width * height * 4];
        random.NextBytes(pixels);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            if (random.Next(20) == 0) pixels.AsSpan(i, 3).Fill(random.Next(2) == 0 ? (byte)0 : (byte)255);
            if (!transparent || random.Next(10) > 0)
            {
                pixels[i + 3] = 255;
                continue;
            }

            for (var c = 0; c < 3; c++) pixels[i + c] = Math.Min(pixels[i + c], pixels[i + 3]); // premultiplied
        }

        return pixels;
    }
}
