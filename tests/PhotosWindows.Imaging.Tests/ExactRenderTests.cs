using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using SkiaSharp;

namespace PhotosWindows.Imaging.Tests;

/// <summary>At full size every pixel is one of the original's: nothing may be resampled (exports were slightly blurred).</summary>
public class ExactRenderTests
{
    /// <summary>Every pixel different from its neighbours, so any mixing of two of them shows.</summary>
    private static RasterImage Noise(int w, int h, int orientation = 1, byte? alpha = 255)
    {
        var px = new byte[w * h * 4];
        new Random(w * 31 + h).NextBytes(px);
        if (alpha is { } a) for (var i = 3; i < px.Length; i += 4) px[i] = a;
        return new RasterImage(w, h, px, orientation);
    }

    private static uint Pixel(RasterImage image, int x, int y) => BitConverter.ToUInt32(image.Pixels, (y * image.Width + x) * 4);

    private static async Task<SKBitmap> RenderAsync(RasterImage source, EditRecipe recipe) => TestImages.DecodeBytes(
        (await new SkiaImageRenderer([]).RenderAsync(source, recipe, null, new EncodeOptions(OutputFormat.Png), CancellationToken.None)).Encoded);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    [InlineData(8)]
    public async Task Every_camera_orientation_only_moves_pixels(int orientation)
    {
        var source = Noise(23, 17, orientation);
        using var result = await RenderAsync(source, EditRecipe.Identity);
        var turned = orientation >= 5;
        Assert.Equal(turned ? (17, 23) : (23, 17), (result.Width, result.Height));
        for (var y = 0; y < 17; y++)
        {
            for (var x = 0; x < 23; x++)
            {
                var (ox, oy) = orientation switch
                {
                    2 => (22 - x, y),
                    3 => (22 - x, 16 - y),
                    4 => (x, 16 - y),
                    5 => (y, x),
                    6 => (16 - y, x),
                    7 => (16 - y, 22 - x),
                    8 => (y, 22 - x),
                    _ => (x, y),
                };
                Assert.Equal(Pixel(source, x, y), (uint)result.GetPixel(ox, oy));
            }
        }
    }

    [Fact]
    public async Task A_crop_at_full_size_copies_the_pixels_inside_it()
    {
        var source = Noise(40, 30);
        using var result = await RenderAsync(source, new EditRecipe { Crop = new NormalizedRect(0.26, 0.11, 0.5, 0.5) });
        Assert.Equal((20, 15), (result.Width, result.Height));
        for (var y = 0; y < 15; y++) for (var x = 0; x < 20; x++) Assert.Equal(Pixel(source, x + 10, y + 3), (uint)result.GetPixel(x, y));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(64)]
    [InlineData(99)]
    public void Transparency_is_found_wherever_it_is(int pixels)
    {
        var px = new byte[pixels * 4];
        new Random(pixels).NextBytes(px);
        for (var i = 3; i < px.Length; i += 4) px[i] = 255;
        Assert.True(SkiaImageRenderer.IsOpaque(px));
        for (var i = 3; i < px.Length; i += 4)
        {
            px[i] = 254;
            Assert.False(SkiaImageRenderer.IsOpaque(px));
            px[i] = 255;
        }
    }
}
