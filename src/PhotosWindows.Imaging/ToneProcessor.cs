using System.Buffers;
using PhotosWindows.Application.Abstractions;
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
    public static unsafe void Apply(Span<byte> bgra, int width, int height, EditRecipe recipe, RenderPlacement? placement = null)
    {
        if (bgra.Length < width * height * 4) throw new ArgumentException("Buffer too small.", nameof(bgra));
        fixed (byte* pixels = bgra) Apply(pixels, width * 4, pixels, width, height, recipe, placement);
    }

    /// <summary>
    /// From one picture to another, or in place. Each group of rows is finished in one go, with only the three it is working on
    /// aside, so the source is never changed and no copy of it is needed: that copy was a quarter of the time.
    /// </summary>
    internal static unsafe void Apply(byte* source, int sourceStride, byte* dest, int width, int height, EditRecipe recipe, RenderPlacement? placement = null)
    {
        var r = recipe.Normalize();
        var work = new RowWork(r, width, placement ?? new RenderPlacement(0, 0, width, height));
        var stride = width * 4;
        var k = width >= 3 && height >= 3 ? (float)r.Sharpness * 0.9f : 0;
        var inPlace = source == dest; // then both have the same rows
        if (inPlace && work.IsCopy && k <= 0) return;

        // One photo of many made at once in the background: their threads are already using the PC.
        // Otherwise many small groups: the threads do not all go at the same speed, and the last one is waited for.
        var bands = HeavyDecodeGate.CurrentPriority == DecodePriority.Background ? 1 : (int)Math.Clamp((long)width * height / MinBandPixels, 1, Math.Min(height, Environment.ProcessorCount * 8));
        int Start(int band) => (int)((long)height * band / bands);

        // The rows beside each group, which other threads will have changed by the time they are needed.
        var saved = inPlace && k > 0 && bands > 1 ? ArrayPool<byte>.Shared.Rent(bands * 2 * stride) : null;
        for (var band = 1; saved is not null && band < bands; band++)
        {
            new ReadOnlySpan<byte>(source + (long)(Start(band) - 1) * stride, stride * 2).CopyTo(saved.AsSpan(band * 2 * stride));
        }

        var (from, to) = ((nint)source, (nint)dest);
        if (bands == 1) Band(0);
        else Parallel.For(0, bands, Band);
        if (saved is not null) ArrayPool<byte>.Shared.Return(saved);

        void Band(int band)
        {
            var (top, bottom) = (Start(band), Start(band + 1));
            if (k <= 0)
            {
                for (var y = top; y < bottom; y++) work.Do((byte*)from + (long)y * sourceStride, (byte*)to + (long)y * stride, y);
                return;
            }

            var buffer = ArrayPool<byte>.Shared.Rent(stride * 3);
            fixed (byte* rows = buffer, beside = saved)
            {
                var above = rows;
                var current = rows + stride;
                var below = rows + stride * 2;
                if (top > 0) work.Do(beside is null ? (byte*)from + (long)(top - 1) * sourceStride : beside + (long)band * 2 * stride, above, top - 1);
                work.Do((byte*)from + (long)top * sourceStride, current, top);
                for (var y = top; y < bottom; y++)
                {
                    var next = y + 1;
                    if (next < height) work.Do(next == bottom && beside is not null ? beside + ((band + 1L) * 2 + 1) * stride : (byte*)from + (long)next * sourceStride, below, next);
                    var row = (byte*)to + (long)y * stride;
                    if (y == 0 || next == height) Buffer.MemoryCopy(current, row, stride, stride); // the edges stay as they are
                    else SharpenPixels(above, current, below, row, width, k, work.Vectors);
                    var done = above;
                    above = current;
                    current = below;
                    below = done;
                }
            }

            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>For tests: smaller groups of rows.</summary>
    internal static int MinBandPixels { get; set; } = 8 * 1024;

    /// <summary>Everything that needs one row only: tone, colour and vignette.</summary>
    private sealed class RowWork
    {
        private readonly bool _tone;
        private readonly ToneParams _params;
        private readonly float[] _tableR = [], _tableG = [], _tableB = [];
        private readonly PowerTable? _powers;
        private readonly int _width;
        private readonly RenderPlacement _place;
        private readonly float _vignette, _centreX, _centreY, _farthest;

        public RowWork(EditRecipe r, int width, RenderPlacement place)
        {
            Vectors = UseVectors;
            (_width, _place) = (width, place);
            _tone = r.HasTone;
            if (_tone)
            {
                _params = new ToneParams(r);
                if (Vectors)
                {
                    (_tableR, _tableG, _tableB) = (ChannelTable(_params.GainR, in _params), ChannelTable(_params.GainG, in _params), ChannelTable(_params.GainB, in _params));
                    if (_params.PowerPerPixel) _powers = new PowerTable(_params.BrightnessGamma);
                }
            }

            (_centreX, _centreY) = ((place.WholeWidth - 1) / 2f, (place.WholeHeight - 1) / 2f);
            _farthest = MathF.Sqrt(_centreX * _centreX + _centreY * _centreY);
            _vignette = _farthest > 0 ? (float)r.Vignette : 0;
        }

        public bool Vectors { get; }

        public bool IsCopy => !_tone && _vignette <= 0;

        /// <summary>Row number <paramref name="y"/>, from <paramref name="source"/> to <paramref name="dest"/>, which may be the same.</summary>
        public unsafe void Do(byte* source, byte* dest, int y)
        {
            if (_tone)
            {
                var done = 0;
                if (Vectors)
                {
                    fixed (float* r = _tableR, g = _tableG, b = _tableB)
                    fixed (double* inverse = _powers?.Inverse, value = _powers?.Value, series = _powers?.Series) done = ToneRow(source, dest, _width, in _params, r, g, b, inverse, value, series);
                }

                TonePixels(source, dest, done, _width, in _params);
            }
            else if (source != dest)
            {
                Buffer.MemoryCopy(source, dest, _width * 4L, _width * 4L);
            }

            if (_vignette <= 0) return;
            var dy = y + _place.Y - _centreY;
            for (var x = Vectors ? VignetteRow(dest, _width, _vignette, _place.X, _centreX, dy, _farthest) : 0; x < _width; x++)
            {
                var dx = x + _place.X - _centreX;
                var d = MathF.Sqrt(dx * dx + dy * dy) / _farthest;
                var factor = 1f - _vignette * 0.85f * SmoothStep(0.35f, 1.05f, d);
                var px = dest + x * 4;
                px[0] = ToByte(px[0] * factor);
                px[1] = ToByte(px[1] * factor);
                px[2] = ToByte(px[2] * factor);
            }
        }
    }

    private static unsafe void TonePixels(byte* source, byte* dest, int from, int to, in ToneParams p)
    {
        for (var x = from; x < to; x++)
        {
            var px = source + x * 4;
            var result = dest + x * 4;
            var a = px[3];
            if (a == 0)
            {
                *(uint*)result = *(uint*)px;
                continue;
            }

            float bf = px[0], gf = px[1], rf = px[2];
            if (a < 255)
            {
                // Unpremultiply so colour maths see true colours.
                var inv = 255f / a;
                bf *= inv; gf *= inv; rf *= inv;
            }

            var (ro, go, bo) = Process(Math.Min(rf, 255f), Math.Min(gf, 255f), Math.Min(bf, 255f), in p);
            var scale = a / 255f;
            result[0] = ToByte(bo * scale);
            result[1] = ToByte(go * scale);
            result[2] = ToByte(ro * scale);
            result[3] = a;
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

    /// <summary>3×3 unsharp-style sharpening of one row. The pixels at both ends stay as they are.</summary>
    private static unsafe void SharpenPixels(byte* above, byte* row, byte* below, byte* dest, int width, float k, bool vectors)
    {
        var last = (width - 1) * 4;
        *(uint*)dest = *(uint*)row;
        *(uint*)(dest + last) = *(uint*)(row + last);
        for (var i = vectors ? SharpenRow(above, row, below, dest, 4, last, k) : 4; i < last; i += 4)
        {
            for (var c = i; c < i + 3; c++)
            {
                var neighbours = row[c - 4] + row[c + 4] + above[c] + below[c];
                var value = row[c] * (1 + 4 * k) - k * neighbours;
                // Never exceed alpha in premultiplied buffers.
                dest[c] = (byte)Math.Clamp((int)MathF.Round(value), 0, row[i + 3]);
            }

            dest[i + 3] = row[i + 3];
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
