using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace PhotosWindows.Imaging;

/// <summary>
/// The same operations on eight pixels at a time (AVX2). They follow the one-pixel version step by step, in the same order,
/// so the numbers are the same; only the power of "brightness" may differ in the last bit. Without AVX2, for the last pixels
/// of a row and where there is transparency, the one-pixel version is used.
/// </summary>
public static partial class ToneProcessor
{
    /// <summary>For tests: compare both versions.</summary>
    internal static bool UseVectors { get; set; } = Avx2.IsSupported;

    /// <summary>
    /// Exposure, white balance and the way back to sRGB depend on one channel only, so each has 256 possible results. Also
    /// the brightness, when nothing that mixes channels comes before it.
    /// </summary>
    internal static float[] ChannelTable(float gain, in ToneParams p)
    {
        var table = new float[256];
        var withBrightness = p.BrightnessInTable;
        for (var i = 0; i < table.Length; i++)
        {
            var v = Encode(SrgbToLinear[i] * p.ExposureGain * gain);
            table[i] = withBrightness ? MathF.Pow(Math.Clamp(v, 0f, 1f), p.BrightnessGamma) : v;
        }

        return table;
    }

    /// <summary>Processes the pixels of a row in groups of eight and returns how many were done.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // fast from the first photo, without a slow first version
    private static unsafe int ToneRow(byte* source, byte* dest, int width, in ToneParams p, float* tableR, float* tableG, float* tableB, double* inverse, double* value, double* series)
    {
        var (one, zero, half) = (Vector256.Create(1f), Vector256<float>.Zero, Vector256.Create(0.5f));
        var (lumaR, lumaG, lumaB) = (Vector256.Create(LumaR), Vector256.Create(LumaG), Vector256.Create(LumaB));
        var low = Vector256.Create(0xFF);
        var alpha = Vector256.Create(0xFF000000u);
        var light = p.Shadows != 0 || p.Highlights != 0;
        var power = p.PowerPerPixel;
        var contrast = p.Contrast != 1f;
        var colour = p.Vibrance != 0 || p.Saturation != 1f;
        var grey = p.BlackAndWhite > 0;
        var (shadows, highlights) = (Vector256.Create(0.35f * p.Shadows), Vector256.Create(0.35f * p.Highlights));
        var x = 0;
        for (; x <= width - 8; x += 8)
        {
            var packed = Vector256.Load((uint*)(source + x * 4));
            if ((packed & alpha) != alpha)
            {
                TonePixels(source, dest, x, x + 8, in p);
                continue;
            }

            var bits = packed.AsInt32();
            var b = Avx2.GatherVector256(tableB, bits & low, 4);
            var g = Avx2.GatherVector256(tableG, Vector256.ShiftRightLogical(bits, 8) & low, 4);
            var r = Avx2.GatherVector256(tableR, Vector256.ShiftRightLogical(bits, 16) & low, 4);

            if (light)
            {
                var l = lumaR * r + lumaG * g + lumaB * b;
                var target = l + shadows * (one - SmoothStep(0f, 0.55f, l)) * (p.Shadows > 0 ? one - l : l)
                               + highlights * SmoothStep(0.45f, 1f, l) * (p.Highlights > 0 ? one - l : l);
                target = Limit(target, zero, one);
                var k = target / l;
                var bright = Vector256.GreaterThan(l, Vector256.Create(1e-4f));
                r = Vector256.ConditionalSelect(bright, r * k, target);
                g = Vector256.ConditionalSelect(bright, g * k, target);
                b = Vector256.ConditionalSelect(bright, b * k, target);
            }

            if (power)
            {
                r = PowerTable.Of(Limit(r, zero, one), inverse, value, series);
                g = PowerTable.Of(Limit(g, zero, one), inverse, value, series);
                b = PowerTable.Of(Limit(b, zero, one), inverse, value, series);
            }

            if (contrast)
            {
                var c = Vector256.Create(p.Contrast);
                r = (r - half) * c + half;
                g = (g - half) * c + half;
                b = (b - half) * c + half;
            }

            if (colour)
            {
                var l = lumaR * r + lumaG * g + lumaB * b;
                var saturation = Limit(Avx.Max(r, Avx.Max(g, b)) - Avx.Min(r, Avx.Min(g, b)), zero, one);
                var factor = Avx.Max(zero, Vector256.Create(p.Saturation) * (one + Vector256.Create(p.Vibrance) * (one - saturation)));
                r = l + (r - l) * factor;
                g = l + (g - l) * factor;
                b = l + (b - l) * factor;
            }

            if (grey)
            {
                var l = lumaR * r + lumaG * g + lumaB * b;
                var amount = Vector256.Create(p.BlackAndWhite);
                r += (l - r) * amount;
                g += (l - g) * amount;
                b += (l - b) * amount;
            }

            Vector256.Store(Pack(ToBytes(Limit(r, zero, one) * 255f), ToBytes(Limit(g, zero, one) * 255f), ToBytes(Limit(b, zero, one) * 255f), alpha), (uint*)(dest + x * 4));
        }

        return x;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // fast from the first photo, without a slow first version
    private static unsafe int VignetteRow(byte* row, int width, float amount, int left, float cx, float dy, float maxDist)
    {
        var low = Vector256.Create(0xFF);
        var alpha = Vector256.Create(0xFF000000u);
        var strength = Vector256.Create(amount * 0.85f);
        var step = Vector256.Create(0, 1, 2, 3, 4, 5, 6, 7);
        var x = 0;
        for (; x <= width - 8; x += 8)
        {
            var at = (uint*)(row + x * 4);
            var packed = Vector256.Load(at);
            var bits = packed.AsInt32();
            var dx = Avx.ConvertToVector256Single(Vector256.Create(x + left) + step) - Vector256.Create(cx);
            var d = Vector256.Sqrt(dx * dx + Vector256.Create(dy * dy)) / Vector256.Create(maxDist);
            var factor = Vector256.Create(1f) - strength * SmoothStep(0.35f, 1.05f, d);
            var b = Avx.ConvertToVector256Single(bits & low) * factor;
            var g = Avx.ConvertToVector256Single(Vector256.ShiftRightLogical(bits, 8) & low) * factor;
            var r = Avx.ConvertToVector256Single(Vector256.ShiftRightLogical(bits, 16) & low) * factor;
            Vector256.Store(Pack(ToBytes(r), ToBytes(g), ToBytes(b), packed & alpha), at);
        }

        return x;
    }

    /// <summary>Bytes from <paramref name="i"/> to <paramref name="end"/> of a row, 32 at a time. Returns where it stopped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // fast from the first photo, without a slow first version
    private static unsafe int SharpenRow(byte* above, byte* row, byte* below, byte* dest, int i, int end, float k)
    {
        var centre = Vector256.Create(1 + 4 * k);
        var around = Vector256.Create(k);
        var alphaOfPixel = Vector256.Create((byte)3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15, 3, 3, 3, 3, 7, 7, 7, 7, 11, 11, 11, 11, 15, 15, 15, 15);
        var alpha = Vector256.Create(0xFF000000u).AsByte();
        for (; i <= end - 32; i += 32)
        {
            var source = Vector256.Load(row + i);
            var low = Sixteen(row + i, above + i, below + i);
            var high = Sixteen(row + i + 16, above + i + 16, below + i + 16);
            var value = Avx2.Permute4x64(Avx2.PackUnsignedSaturate(low, high).AsInt64(), 0b11_01_10_00).AsByte();
            // Never exceed alpha in premultiplied buffers; the alpha itself does not change.
            value = Avx2.Min(value, Avx2.Shuffle(source, alphaOfPixel));
            Vector256.Store(Avx2.BlendVariable(value, source, alpha), dest + i);
        }

        return i;

        Vector256<short> Sixteen(byte* c, byte* a, byte* b)
        {
            var sum = Avx2.ConvertToVector256Int16(a) + Avx2.ConvertToVector256Int16(b) + Avx2.ConvertToVector256Int16(c - 4) + Avx2.ConvertToVector256Int16(c + 4);
            var self = Avx2.ConvertToVector256Int16(c);
            var first = Eight(self.GetLower(), sum.GetLower());
            var second = Eight(self.GetUpper(), sum.GetUpper());
            return Avx2.Permute4x64(Avx2.PackSignedSaturate(first, second).AsInt64(), 0b11_01_10_00).AsInt16();
        }

        // The conversion to int rounds to the nearest, halves to even, as MathF.Round.
        Vector256<int> Eight(Vector128<short> self, Vector128<short> sum) => Avx.ConvertToVector256Int32(
            Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(self)) * centre - around * Avx.ConvertToVector256Single(Avx2.ConvertToVector256Int32(sum)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Limit(Vector256<float> v, Vector256<float> min, Vector256<float> max) => Avx.Min(Avx.Max(v, min), max);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> SmoothStep(float e0, float e1, Vector256<float> x)
    {
        var t = Limit((x - Vector256.Create(e0)) / Vector256.Create(e1 - e0), Vector256<float>.Zero, Vector256.Create(1f));
        return t * t * (Vector256.Create(3f) - Vector256.Create(2f) * t);
    }

    /// <summary>
    /// Numbers from 0 to 1 to the power of the brightness, eight at a time. The range is cut in 8 parts for each power of two,
    /// and the result in the middle of every part is known: v^g = c^g · (1 + r)^g, where r = v/c − 1 is so small that a few terms
    /// of its series are enough. In double precision: the result has to be the same as MathF.Pow's, because sharpening makes a
    /// difference of one level four times bigger.
    /// </summary>
    internal sealed class PowerTable
    {
        private const int PartBits = 3;
        private const int Octaves = 24; // below 2^-24 nothing is left of a level of 255
        private const int First = (127 - Octaves) << PartBits;
        private const int Shift = 23 - PartBits;

        public PowerTable(double power)
        {
            for (var i = 1; i < Inverse.Length; i++)
            {
                var part = i - 1;
                var middle = Math.ScaleB(1 + ((part & ((1 << PartBits) - 1)) + 0.5) / (1 << PartBits), (part >> PartBits) - Octaves);
                Inverse[i] = 1 / middle;
                Value[i] = Math.Pow(middle, power);
            }

            // The first place is for 0, and for what is too small: 0 · (1 + …) = 0.
            var term = 1d;
            for (var i = 0; i < Series.Length; i++)
            {
                term *= (power - i) / (i + 1);
                Series[i] = term;
            }
        }

        public double[] Inverse { get; } = new double[((Octaves + 1) << PartBits) + 1];

        public double[] Value { get; } = new double[((Octaves + 1) << PartBits) + 1];

        /// <summary>The binomial numbers of the power, from the one that multiplies r.</summary>
        public double[] Series { get; } = new double[6];

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static unsafe Vector256<float> Of(Vector256<float> v, double* inverse, double* value, double* series)
        {
            var part = Avx2.Max(Vector256.ShiftRightLogical(v.AsInt32(), Shift) - Vector256.Create(First - 1), Vector256<int>.Zero);
            return Vector256.Create(Half(v.GetLower(), part.GetLower(), inverse, value, series), Half(v.GetUpper(), part.GetUpper(), inverse, value, series));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe Vector128<float> Half(Vector128<float> v, Vector128<int> part, double* inverse, double* value, double* series)
        {
            var one = Vector256.Create(1d);
            var r = Vector256.MultiplyAddEstimate(Avx.ConvertToVector256Double(v), Avx2.GatherVector256(inverse, part, 8), -one);
            var sum = Vector256.MultiplyAddEstimate(Vector256.Create(series[5]), r, Vector256.Create(series[4]));
            sum = Vector256.MultiplyAddEstimate(sum, r, Vector256.Create(series[3]));
            sum = Vector256.MultiplyAddEstimate(sum, r, Vector256.Create(series[2]));
            sum = Vector256.MultiplyAddEstimate(sum, r, Vector256.Create(series[1]));
            sum = Vector256.MultiplyAddEstimate(sum, r, Vector256.Create(series[0]));
            sum = Vector256.MultiplyAddEstimate(sum, r, one);
            return Avx.ConvertToVector128Single(sum * Avx2.GatherVector256(value, part, 8));
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ToBytes(Vector256<float> v) => Avx.ConvertToVector256Int32WithTruncation(v + Vector256.Create(0.5f));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Pack(Vector256<int> r, Vector256<int> g, Vector256<int> b, Vector256<uint> alpha) =>
        (b | Vector256.ShiftLeft(g, 8) | Vector256.ShiftLeft(r, 16)).AsUInt32() | alpha;
}
