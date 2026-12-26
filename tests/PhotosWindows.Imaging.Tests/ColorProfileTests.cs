using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using SkiaSharp;

namespace PhotosWindows.Imaging.Tests;

/// <summary>
/// Photos carry the colour space of their camera (Display P3 in most phones). Their numbers must be converted to sRGB, which
/// is what the app shows and exports; they were copied as they were, so every such photo looked and was exported duller.
/// </summary>
public class ColorProfileTests
{
    private static readonly SKColorSpaceXyz ProPhoto = new(0.7976749f, 0.1351917f, 0.0313534f, 0.2880402f, 0.7118741f, 0.0000857f, 0f, 0f, 0.8252100f);

    private static SKColorSpace? Space(string name) => name switch
    {
        "P3" => SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3),
        "AdobeRGB" => SKColorSpace.CreateRgb(SKColorSpaceTransferFn.TwoDotTwo, SKColorSpaceXyz.AdobeRgb),
        "ProPhoto" => SKColorSpace.CreateRgb(new SKColorSpaceTransferFn(1.8f, 1, 0, 0, 0, 0, 0), ProPhoto),
        "sRGB" => SKColorSpace.CreateSrgb(),
        _ => null,
    };

    private static string Save(TempDir dir, string name, SKColorSpace? space, SKColor color, SKEncodedImageFormat format, int size = 64)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Opaque, space));
        for (var y = 0; y < size; y++) for (var x = 0; x < size; x++) SetRaw(bitmap, x, y, color);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(format, 100);
        var path = dir.File(name);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    private static void SetRaw(SKBitmap bitmap, int x, int y, SKColor c) => System.Runtime.InteropServices.Marshal.WriteInt32(bitmap.GetPixels(), (y * bitmap.Width + x) * 4, unchecked((int)(uint)c));

    private static async Task<SKColor> ShownAsync(string path, FormatFamily family, int? max = null)
    {
        var image = await new SkiaImageRenderer([]).RenderAsync(path, family, EditRecipe.Identity, max, new EncodeOptions(OutputFormat.Png), CancellationToken.None);
        using var bitmap = TestImages.DecodeBytes(image.Encoded);
        return bitmap.GetPixel(bitmap.Width / 2, bitmap.Height / 2);
    }

    /// <summary>The colour in sRGB, computed with the matrices and curves instead of with the code under test.</summary>
    private static SKColor Expected(SKColor c, string space)
    {
        double Linear(byte v) => space switch
        {
            "AdobeRGB" => Math.Pow(v / 255.0, 2.2),
            "ProPhoto" => Math.Pow(v / 255.0, 1.8),
            _ => v / 255.0 <= 0.04045 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4),
        };
        // RGB -> XYZ (D50) of the space, then XYZ (D50) -> linear sRGB.
        double[,] m = space switch
        {
            "P3" => new[,] { { 0.515102, 0.291965, 0.157153 }, { 0.241182, 0.692236, 0.0665819 }, { -0.00104941, 0.0418818, 0.784378 } },
            "AdobeRGB" => new[,] { { 0.60974, 0.20528, 0.14919 }, { 0.31111, 0.62567, 0.06322 }, { 0.01947, 0.06087, 0.74457 } },
            _ => new[,] { { 0.7976749, 0.1351917, 0.0313534 }, { 0.2880402, 0.7118741, 0.0000857 }, { 0, 0, 0.82521 } },
        };
        double r = Linear(c.Red), g = Linear(c.Green), b = Linear(c.Blue);
        double x = m[0, 0] * r + m[0, 1] * g + m[0, 2] * b, y = m[1, 0] * r + m[1, 1] * g + m[1, 2] * b, z = m[2, 0] * r + m[2, 1] * g + m[2, 2] * b;
        byte Out(double v)
        {
            v = Math.Clamp(v, 0, 1);
            return (byte)Math.Round(255 * (v <= 0.0031308 ? v * 12.92 : 1.055 * Math.Pow(v, 1 / 2.4) - 0.055));
        }

        return new SKColor(Out(3.1338561 * x - 1.6168667 * y - 0.4906146 * z), Out(-0.9787684 * x + 1.9161415 * y + 0.0334540 * z), Out(0.0719453 * x - 0.2289914 * y + 1.4052427 * z));
    }

    public static TheoryData<string, SKEncodedImageFormat> Profiles()
    {
        var data = new TheoryData<string, SKEncodedImageFormat>();
        foreach (var space in new[] { "P3", "AdobeRGB", "ProPhoto" }) foreach (var format in new[] { SKEncodedImageFormat.Jpeg, SKEncodedImageFormat.Png, SKEncodedImageFormat.Webp }) data.Add(space, format);
        return data;
    }

    private static FormatFamily Family(SKEncodedImageFormat f) => f switch { SKEncodedImageFormat.Png => FormatFamily.Png, SKEncodedImageFormat.Webp => FormatFamily.WebP, _ => FormatFamily.Jpeg };

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task Wide_colours_are_converted_to_what_the_camera_saw(string space, SKEncodedImageFormat format)
    {
        using var dir = new TempDir();
        foreach (var color in new[] { new SKColor(200, 60, 60), new SKColor(60, 180, 70), new SKColor(70, 90, 190), new SKColor(128, 128, 128), new SKColor(230, 190, 160) })
        {
            var path = Save(dir, $"{color}.img", Space(space), color, format);
            var expected = Expected(color, space);
            foreach (var max in new int?[] { null, 30 }) // the full decode and the scaled one of the grid
            {
                var shown = await ShownAsync(path, Family(format), max);
                Assert.True(TestImages.Near(shown, expected, 4), $"{space} {format} {color} at {max}: expected {expected}, shown {shown}");
            }
        }
    }

    [Fact]
    public async Task Photos_in_srgb_or_without_a_profile_are_not_touched()
    {
        using var dir = new TempDir();
        using var noise = TestImages.Gradient(97, 61, 3);
        var plain = TestImages.SaveJpeg(noise, dir.File("plain.jpg"), 92);
        var tagged = dir.File("tagged.jpg");
        File.WriteAllBytes(tagged, WithProfile(File.ReadAllBytes(plain), SrgbProfileOf(dir)));
        using var codec = SKCodec.Create(tagged);
        Assert.NotNull(codec.Info.ColorSpace);
        using var raw = SKBitmap.Decode(plain);
        foreach (var path in new[] { plain, tagged })
        {
            var image = await new SkiaImageRenderer([]).RenderAsync(path, FormatFamily.Jpeg, EditRecipe.Identity, null, new EncodeOptions(OutputFormat.Png), CancellationToken.None);
            using var shown = TestImages.DecodeBytes(image.Encoded);
            for (var y = 0; y < raw.Height; y++) for (var x = 0; x < raw.Width; x++) Assert.Equal(raw.GetPixel(x, y), shown.GetPixel(x, y));
        }
    }

    [Fact]
    public async Task A_damaged_profile_is_ignored()
    {
        using var dir = new TempDir();
        var path = Save(dir, "p3.jpg", Space("P3"), new SKColor(200, 60, 60), SKEncodedImageFormat.Jpeg);
        var bytes = File.ReadAllBytes(path);
        var icc = bytes.AsSpan().IndexOf("ICC_PROFILE"u8);
        Assert.True(icc > 0);
        new Random(1).NextBytes(bytes.AsSpan(icc + 14, 200));
        File.WriteAllBytes(path, bytes);
        Assert.True(TestImages.Near(await ShownAsync(path, FormatFamily.Jpeg), new SKColor(200, 60, 60), 3));
    }

    [Fact]
    public async Task Greyscale_and_cmyk_photos_are_shown()
    {
        using var dir = new TempDir();
        using (var grey = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Gray8, SKAlphaType.Opaque)))
        {
            grey.Erase(new SKColor(90, 90, 90));
            using var image = SKImage.FromBitmap(grey);
            File.WriteAllBytes(dir.File("grey.jpg"), image.Encode(SKEncodedImageFormat.Jpeg, 100).ToArray());
        }

        Assert.True(TestImages.Near(await ShownAsync(dir.File("grey.jpg"), FormatFamily.Jpeg), new SKColor(90, 90, 90), 2));

        // Adobe stores CMYK inverted: 255 is no ink. Cyan 0, magenta 80 %, yellow 80 %, black 0: a red.
        File.WriteAllBytes(dir.File("cmyk.jpg"), SolidCmykJpeg(255, 51, 51, 255));
        var red = await ShownAsync(dir.File("cmyk.jpg"), FormatFamily.Jpeg);
        Assert.True(red.Red > 180 && red.Green < 110 && red.Blue < 110, red.ToString());
    }

    [Fact]
    public async Task An_edited_export_starts_from_the_converted_colours()
    {
        using var dir = new TempDir();
        var path = Save(dir, "p3.jpg", Space("P3"), new SKColor(60, 180, 70), SKEncodedImageFormat.Jpeg);
        var image = await new SkiaImageRenderer([]).RenderAsync(path, FormatFamily.Jpeg, new EditRecipe { QuarterTurns = 1 }, null, new EncodeOptions(OutputFormat.Png), CancellationToken.None);
        using var bitmap = TestImages.DecodeBytes(image.Encoded);
        Assert.True(TestImages.Near(bitmap.GetPixel(30, 30), Expected(new SKColor(60, 180, 70), "P3"), 4), bitmap.GetPixel(30, 30).ToString());
    }

    /// <summary>The ICC profile Skia writes for sRGB.</summary>
    private static byte[] SrgbProfileOf(TempDir dir)
    {
        var bytes = File.ReadAllBytes(Save(dir, "srgb.jpg", Space("sRGB"), SKColors.Gray, SKEncodedImageFormat.Jpeg));
        var at = bytes.AsSpan().IndexOf("ICC_PROFILE"u8);
        Assert.True(at > 0, "Skia no longer embeds the sRGB profile");
        return bytes[(at + 14)..(at - 2 + (bytes[at - 2] << 8 | bytes[at - 1]))];
    }

    private static byte[] WithProfile(byte[] jpeg, byte[] profile)
    {
        var length = profile.Length + 16;
        byte[] segment = [0xFF, 0xE2, (byte)(length >> 8), (byte)length, .. "ICC_PROFILE"u8, 0, 1, 1, .. profile];
        return [.. jpeg.AsSpan(0, 2), .. segment, .. jpeg.AsSpan(2)];
    }

    /// <summary>A 16×16 baseline JPEG with four components and a single colour: only the first coefficient of each block.</summary>
    private static byte[] SolidCmykJpeg(params byte[] ink)
    {
        var output = new List<byte> { 0xFF, 0xD8 };
        void Segment(byte marker, params byte[] body)
        {
            output.AddRange([0xFF, marker, (byte)((body.Length + 2) >> 8), (byte)(body.Length + 2)]);
            output.AddRange(body);
        }

        Segment(0xEE, [.. "Adobe"u8, 0, 100, 0, 0, 0, 0, 0]);
        Segment(0xDB, [0, .. Enumerable.Repeat((byte)1, 64)]);
        Segment(0xC0, [8, 0, 16, 0, 16, 4, 1, 0x11, 0, 2, 0x11, 0, 3, 0x11, 0, 4, 0x11, 0]);
        // Differences of up to 11 bits, all with 4-bit codes; and "end of block" as a 1-bit code.
        Segment(0xC4, [0x00, 0, 0, 0, 12, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, .. Enumerable.Range(0, 12).Select(i => (byte)i)]);
        Segment(0xC4, [0x10, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0]);
        Segment(0xDA, [4, 1, 0, 2, 0, 3, 0, 4, 0, 0, 63, 0]);
        var bits = new System.Text.StringBuilder();
        for (var block = 0; block < 4; block++)
        {
            foreach (var level in ink)
            {
                var difference = block == 0 ? (level - 128) * 8 : 0;
                var size = difference == 0 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Abs(difference));
                bits.Append(Convert.ToString(size, 2).PadLeft(4, '0'));
                if (size > 0) bits.Append(Convert.ToString(difference > 0 ? difference : difference + (1 << size) - 1, 2).PadLeft(size, '0'));
                bits.Append('0');
            }
        }

        while (bits.Length % 8 != 0) bits.Append('1');
        for (var i = 0; i < bits.Length; i += 8)
        {
            var b = Convert.ToByte(bits.ToString(i, 8), 2);
            output.Add(b);
            if (b == 0xFF) output.Add(0);
        }

        output.AddRange([0xFF, 0xD9]);
        return [.. output];
    }
}
