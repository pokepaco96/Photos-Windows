using System.Buffers;
using PhotosWindows.Domain;

namespace PhotosWindows.Imaging;

/// <summary>
/// Per-pixel tone and colour pipeline on BGRA8 buffers (premultiplied or opaque).
/// Order (fixed, documented in docs/ARCHITECTURE.md):
/// sRGB→linear, exposure, white balance → sRGB, highlights/shadows, brightness, contrast,
/// vibrance, saturation, black &amp; white, then vignette and sharpening.
/// Work is done in float with 8-bit quantisation only at the end of the pass to avoid banding
/// from repeated conversions.
/// </summary>
public static partial class ToneProcessor
{
    private const float LumaR = 0.2126f, LumaG = 0.7152f, LumaB = 0.0722f;
    private const int EncodeLutSize = 4096;
    private static readonly float[] SrgbToLinear = BuildDecodeLut();
    private static readonly float[] LinearToSrgb = BuildEncodeLut();

    /// <param name="placement">Where these pixels are in the finished picture when they are only a part of it.</param>
    public static void Apply(Span<byte> bgra, int width, int height, EditRecipe recipe, RenderPlacement? placement = null)
    {
        if (bgra.Length < width * height * 4) throw new ArgumentException("Buffer too small.", nameof(bgra));
        var r = recipe.Normalize();
        if (r.HasTone)
        {
            ApplyTone(bgra, width, height, r);
        }

        if (r.Vignette > 0)
        {
            ApplyVignette(bgra, width, height, (float)r.Vignette, placement ?? new RenderPlacement(0, 0, width, height));
        }

        if (r.Sharpness > 0)
        {
            ApplySharpen(bgra, width, height, (float)r.Sharpness);
        }
    }

    private static unsafe void ApplyTone(Span<byte> bgra, int width, int height, EditRecipe r)
    {
        var p = new ToneParams(r);
        var vectors = UseVectors;
        var (tableR, tableG, tableB) = vectors ? (ChannelTable(p.GainR, in p), ChannelTable(p.GainG, in p), ChannelTable(p.GainB, in p)) : ([], [], []);
        var powers = vectors && p.PowerPerPixel ? new PowerTable(p.BrightnessGamma) : null;
        fixed (byte* basePtr = bgra)
        {
            var ptr = (IntPtr)basePtr;
            Parallel.For(0, height, y =>
            {
                var row = (byte*)ptr + (long)y * width * 4;
                var done = 0;
                if (vectors)
                {
                    fixed (float* tr = tableR, tg = tableG, tb = tableB)
                    fixed (double* inverse = powers?.Inverse, value = powers?.Value, series = powers?.Series) done = ToneRow(row, width, in p, tr, tg, tb, inverse, value, series);
                }

                TonePixels(row, done, width, in p);
            });
        }
    }

    private static unsafe void TonePixels(byte* row, int from, int to, in ToneParams p)
    {
        for (var x = from; x < to; x++)
        {
            var px = row + x * 4;
            var a = px[3];
            if (a == 0) continue;
            float bf = px[0], gf = px[1], rf = px[2];
            if (a < 255)
            {
                // Unpremultiply so colour maths see true colours.
                var inv = 255f / a;
                bf *= inv; gf *= inv; rf *= inv;
            }

            var (ro, go, bo) = Process(Math.Min(rf, 255f), Math.Min(gf, 255f), Math.Min(bf, 255f), in p);
            var scale = a / 255f;
            px[0] = ToByte(bo * scale);
            px[1] = ToByte(go * scale);
            px[2] = ToByte(ro * scale);
        }
    }

    /// <summary>Processes one straight-alpha sRGB pixel in 0..255; returns 0..255 floats.</summary>
    internal static (float R, float G, float B) Process(float r8, float g8, float b8, in ToneParams p)
    {
        // 1) Linear light: exposure and white balance are multiplicative there.
        var r = SrgbToLinear[(int)r8] * p.ExposureGain * p.GainR;
        var g = SrgbToLinear[(int)g8] * p.ExposureGain * p.GainG;
        var b = SrgbToLinear[(int)b8] * p.ExposureGain * p.GainB;

        // 2) Back to perceptual (sRGB) space for the remaining, perceptually tuned controls.
        r = Encode(r); g = Encode(g); b = Encode(b);

        // 3) Highlights / shadows: luminance-masked, hue-preserving.
        if (p.Shadows != 0 || p.Highlights != 0)
        {
            var l = Luma(r, g, b);
            var shadowMask = 1f - SmoothStep(0f, 0.55f, l);
            var highlightMask = SmoothStep(0.45f, 1f, l);
            var target = l + 0.35f * p.Shadows * shadowMask * (p.Shadows > 0 ? (1f - l) : l)
                           + 0.35f * p.Highlights * highlightMask * (p.Highlights > 0 ? (1f - l) : l);
            target = Math.Clamp(target, 0f, 1f);
            if (l > 1e-4f)
            {
                var k = target / l;
                r *= k; g *= k; b *= k;
            }
            else
            {
                r = g = b = target;
            }
        }

        // 4) Brightness: midtone gamma keeps pure black and white anchored.
        if (p.BrightnessGamma != 1f)
        {
            r = MathF.Pow(Math.Clamp(r, 0f, 1f), p.BrightnessGamma);
            g = MathF.Pow(Math.Clamp(g, 0f, 1f), p.BrightnessGamma);
            b = MathF.Pow(Math.Clamp(b, 0f, 1f), p.BrightnessGamma);
        }

        // 5) Contrast around mid grey.
        if (p.Contrast != 1f)
        {
            r = (r - 0.5f) * p.Contrast + 0.5f;
            g = (g - 0.5f) * p.Contrast + 0.5f;
            b = (b - 0.5f) * p.Contrast + 0.5f;
        }

        // 6) Colour: vibrance favours muted colours, saturation is uniform.
        if (p.Vibrance != 0 || p.Saturation != 1f)
        {
            var l = Luma(r, g, b);
            var max = MathF.Max(r, MathF.Max(g, b));
            var min = MathF.Min(r, MathF.Min(g, b));
            var currentSat = Math.Clamp(max - min, 0f, 1f);
            var factor = p.Saturation * (1f + p.Vibrance * (1f - currentSat));
            factor = MathF.Max(0f, factor);
            r = l + (r - l) * factor;
            g = l + (g - l) * factor;
            b = l + (b - l) * factor;
        }

        // 7) Black & white.
        if (p.BlackAndWhite > 0)
        {
            var l = Luma(r, g, b);
            r += (l - r) * p.BlackAndWhite;
            g += (l - g) * p.BlackAndWhite;
            b += (l - b) * p.BlackAndWhite;
        }

        return (Math.Clamp(r, 0f, 1f) * 255f, Math.Clamp(g, 0f, 1f) * 255f, Math.Clamp(b, 0f, 1f) * 255f);
    }

    private static unsafe void ApplyVignette(Span<byte> bgra, int width, int height, float amount, RenderPlacement placement)
    {
        var cx = (placement.WholeWidth - 1) / 2f;
        var cy = (placement.WholeHeight - 1) / 2f;
        var maxDist = MathF.Sqrt(cx * cx + cy * cy);
        if (maxDist <= 0) return;
        var vectors = UseVectors;
        fixed (byte* basePtr = bgra)
        {
            var ptr = (IntPtr)basePtr;
            Parallel.For(0, height, y =>
            {
                var row = (byte*)ptr + (long)y * width * 4;
                var dy = y + placement.Y - cy;
                for (var x = vectors ? VignetteRow(row, width, amount, placement.X, cx, dy, maxDist) : 0; x < width; x++)
                {
                    var dx = x + placement.X - cx;
                    var d = MathF.Sqrt(dx * dx + dy * dy) / maxDist;
                    var factor = 1f - amount * 0.85f * SmoothStep(0.35f, 1.05f, d);
                    var px = row + x * 4;
                    px[0] = ToByte(px[0] * factor);
                    px[1] = ToByte(px[1] * factor);
                    px[2] = ToByte(px[2] * factor);
                }
            });
        }
    }

    /// <summary>
    /// 3×3 unsharp-style sharpening. Edges are left untouched. It works in place: each group of rows keeps a copy of the two
    /// it is reading, and of its neighbours' rows it needs, instead of a copy of the whole photo (183 MB for 48 MP).
    /// </summary>
    private static unsafe void ApplySharpen(Span<byte> bgra, int width, int height, float amount)
    {
        if (width < 3 || height < 3) return;
        var stride = width * 4;
        var k = amount * 0.9f;
        var vectors = UseVectors;
        var rows = height - 2; // from the second to the last but one
        var bands = Math.Clamp(rows / 16, 1, Environment.ProcessorCount * 2);
        int Start(int band) => 1 + (int)((long)rows * band / bands);
        var saved = ArrayPool<byte>.Shared.Rent(bands * 2 * stride);
        for (var band = 0; band < bands; band++)
        {
            bgra.Slice((Start(band) - 1) * stride, stride).CopyTo(saved.AsSpan(band * 2 * stride));
            bgra.Slice(Start(band + 1) * stride, stride).CopyTo(saved.AsSpan((band * 2 + 1) * stride));
        }

        fixed (byte* basePtr = bgra)
        {
            var ptr = (IntPtr)basePtr;
            Parallel.For(0, bands, band =>
            {
                var buffer = ArrayPool<byte>.Shared.Rent(stride);
                fixed (byte* start = saved, own = buffer)
                {
                    var above = start + (long)band * 2 * stride; // reused for the copies once its row is not needed
                    var after = above + stride;
                    var current = own;
                    var end = Start(band + 1);
                    for (var y = Start(band); y < end; y++)
                    {
                        var dest = (byte*)ptr + (long)y * stride;
                        Buffer.MemoryCopy(dest, current, stride, stride);
                        SharpenPixels(above, current, y + 1 < end ? dest + stride : after, dest, width, k, vectors);
                        var done = above;
                        above = current;
                        current = done;
                    }
                }

                ArrayPool<byte>.Shared.Return(buffer);
            });
        }

        ArrayPool<byte>.Shared.Return(saved);
    }

    private static unsafe void SharpenPixels(byte* above, byte* row, byte* below, byte* dest, int width, float k, bool vectors)
    {
        var last = (width - 1) * 4;
        for (var i = vectors ? SharpenRow(above, row, below, dest, 4, last, k) : 4; i < last; i += 4)
        {
            for (var c = i; c < i + 3; c++)
            {
                var neighbours = row[c - 4] + row[c + 4] + above[c] + below[c];
                var value = row[c] * (1 + 4 * k) - k * neighbours;
                // Never exceed alpha in premultiplied buffers.
                dest[c] = (byte)Math.Clamp((int)MathF.Round(value), 0, row[i + 3]);
            }
        }
    }

    internal readonly struct ToneParams
    {
        public ToneParams(EditRecipe r)
        {
            ExposureGain = MathF.Pow(2f, (float)r.Exposure);
            var t = (float)r.Temperature;
            var m = (float)r.Tint;
            var gr = 1f + 0.22f * t;
            var gb = 1f - 0.22f * t;
            var gg = 1f - 0.18f * m;
            // Keep overall luminance roughly constant when changing white balance.
            var norm = LumaR * gr + LumaG * gg + LumaB * gb;
            GainR = gr / norm;
            GainG = gg / norm;
            GainB = gb / norm;
            Highlights = (float)r.Highlights;
            Shadows = (float)r.Shadows;
            BrightnessGamma = MathF.Pow(2f, -(float)r.Brightness * 0.8f);
            Contrast = 1f + (float)r.Contrast * (r.Contrast > 0 ? 0.8f : 0.6f);
            Saturation = 1f + (float)r.Saturation;
            Vibrance = (float)r.Vibrance * 0.8f;
            BlackAndWhite = (float)r.BlackAndWhite;
            BrightnessInTable = BrightnessGamma != 1f && Shadows == 0 && Highlights == 0;
            PowerPerPixel = BrightnessGamma != 1f && !BrightnessInTable;
        }

        /// <summary>Nothing that mixes channels comes before the brightness: it can be worked out with the rest of each channel.</summary>
        public bool BrightnessInTable { get; }

        public bool PowerPerPixel { get; }

        public float ExposureGain { get; }
        public float GainR { get; }
        public float GainG { get; }
        public float GainB { get; }
        public float Highlights { get; }
        public float Shadows { get; }
        public float BrightnessGamma { get; }
        public float Contrast { get; }
        public float Saturation { get; }
        public float Vibrance { get; }
        public float BlackAndWhite { get; }
    }

    private static float Luma(float r, float g, float b) => LumaR * r + LumaG * g + LumaB * b;

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private static float Encode(float linear)
    {
        if (linear <= 0f) return 0f;
        if (linear >= 1f) return 1f;
        return LinearToSrgb[(int)(linear * (EncodeLutSize - 1) + 0.5f)];
    }

    private static byte ToByte(float v) => (byte)Math.Clamp((int)(v + 0.5f), 0, 255);

    private static float[] BuildDecodeLut()
    {
        var lut = new float[256];
        for (var i = 0; i < 256; i++)
        {
            var c = i / 255.0;
            lut[i] = (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
        }

        return lut;
    }

    private static float[] BuildEncodeLut()
    {
        var lut = new float[EncodeLutSize];
        for (var i = 0; i < EncodeLutSize; i++)
        {
            var l = i / (double)(EncodeLutSize - 1);
            lut[i] = (float)(l <= 0.0031308 ? l * 12.92 : 1.055 * Math.Pow(l, 1 / 2.4) - 0.055);
        }

        return lut;
    }
}
