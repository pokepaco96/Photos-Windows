using Microsoft.Extensions.Logging.Abstractions;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using PhotosWindows.Imaging;
using SkiaSharp;

namespace PhotosWindows.Platform.Windows.Tests;

/// <summary>
/// A HEIC keeps a small picture inside, which the grid uses, and the big one, which the viewer uses. Both must have the same
/// colours: Windows only converts the big one. Skipped when Windows has no HEVC codec (it cannot open any HEIC then).
/// </summary>
public sealed class HeicColorTests
{
    /// <summary>What the six areas are in sRGB: painted 200,60,60 · 60,180,70 · 70,90,190 · 230,190,160 · 128 · 250 in Display P3.</summary>
    private static readonly SKColor[] Expected = [new(217, 42, 51), new(0, 183, 49), new(62, 91, 197), new(238, 189, 155), new(128, 128, 128), new(250, 250, 250)];

    private static string Asset(string name) => Path.Combine(AppContext.BaseDirectory, "Assets", name);

    private static SkiaImageRenderer Renderer() => new([new WicRasterDecoder(NullLogger<WicRasterDecoder>.Instance)]);

    private static async Task<T> OrSkipAsync<T>(Func<Task<T>> work)
    {
        try
        {
            return await work();
        }
        catch (MediaDecodeException ex)
        {
            Skip.If(true, "Windows cannot decode HEIC here: " + ex.Message);
            throw;
        }
    }

    private static SKColor[] Centres(byte[] encoded, bool turned)
    {
        using var bitmap = SKBitmap.Decode(encoded);
        return [.. Enumerable.Range(0, 6).Select(i =>
        {
            double x = (i % 3 + 0.5) / 3, y = (i / 3 + 0.5) / 2;
            return turned ? bitmap.GetPixel((int)((1 - y) * bitmap.Width), (int)(x * bitmap.Height)) : bitmap.GetPixel((int)(x * bitmap.Width), (int)(y * bitmap.Height));
        })];
    }

    private static void AssertNear(SKColor[] expected, SKColor[] shown, int tolerance, string what)
    {
        for (var i = 0; i < expected.Length; i++)
        {
            var (e, s) = (expected[i], shown[i]);
            Assert.True(Math.Abs(e.Red - s.Red) <= tolerance && Math.Abs(e.Green - s.Green) <= tolerance && Math.Abs(e.Blue - s.Blue) <= tolerance, $"{what}, area {i}: expected {e}, shown {s}");
        }
    }

    [SkippableTheory]
    [InlineData("display-p3.heic", false)]
    [InlineData("display-p3-turned.heic", true)]
    public async Task The_grid_and_the_viewer_show_the_same_colours(string file, bool turned)
    {
        var png = new EncodeOptions(OutputFormat.Png);
        var viewer = await OrSkipAsync(() => Renderer().RenderAsync(Asset(file), FormatFamily.Heif, EditRecipe.Identity, 900, png, CancellationToken.None));
        var grid = await Renderer().TryRenderEmbeddedThumbnailAsync(Asset(file), FormatFamily.Heif, 360, png, CancellationToken.None);
        Assert.NotNull(grid);
        Assert.Equal(360, Math.Max(grid.Width, grid.Height));
        // The colours are stored as YCbCr with loss (quantised): a few levels.
        AssertNear(Expected, Centres(viewer.Encoded, turned), 4, "photo");
        AssertNear(Expected, Centres(grid.Encoded, turned), 4, "thumbnail");
    }

    [SkippableFact]
    public async Task A_part_at_full_size_is_the_same_as_in_the_whole_photo()
    {
        var whole = await OrSkipAsync(() => Renderer().RenderAsync(Asset("display-p3-turned.heic"), FormatFamily.Heif, EditRecipe.Identity, null, new EncodeOptions(OutputFormat.Png), CancellationToken.None));
        using var bitmap = SKBitmap.Decode(whole.Encoded);
        var part = await Renderer().RenderRegionAsync(Asset("display-p3-turned.heic"), FormatFamily.Heif, EditRecipe.Identity, new NormalizedRect(0.25, 0.3, 0.5, 0.25), 100_000, CancellationToken.None);
        Assert.Equal((320, 240), (part.Width, part.Height));
        for (var y = 0; y < part.Height; y += 7)
        {
            for (var x = 0; x < part.Width; x += 7)
            {
                var i = (y * part.Width + x) * 4;
                AssertNear([bitmap.GetPixel(160 + x, 288 + y)], [new SKColor(part.Pixels[i + 2], part.Pixels[i + 1], part.Pixels[i])], 1, $"({x},{y})");
            }
        }
    }
}
