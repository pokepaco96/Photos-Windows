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
    private static float[] ChannelTable(float gain, in ToneParams p)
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
    private static unsafe int ToneRow(byte* row, int width, in ToneParams p, float* tableR, float* tableG, float* tableB)
    {
        var (one, zero, half) = (Vector256.Create(1f), Vector256<float>.Zero, Vector256.Create(0.5f));
        var (lumaR, lumaG, lumaB) = (Vector256.Create(LumaR), Vector256.Create(LumaG), Vector256.Create(LumaB));
        var low = Vector256.Create(0xFF);
        var alpha = Vector256.Create(0xFF000000u);
        var light = p.Shadows != 0 || p.Highlights != 0;
        var power = p.BrightnessGamma != 1f && !p.BrightnessInTable;
        var contrast = p.Contrast != 1f;
        var colour = p.Vibrance != 0 || p.Saturation != 1f;
        var grey = p.BlackAndWhite > 0;
        var (shadows, highlights) = (Vector256.Create(0.35f * p.Shadows), Vector256.Create(0.35f * p.Highlights));
        var x = 0;
        for (; x <= width - 8; x += 8)
        {
            var at = (uint*)(row + x * 4);
            var packed = Vector256.Load(at);
            if ((packed & alpha) != alpha)
            {
                TonePixels(row, x, x + 8, in p);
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
                var gamma = Vector256.Create((double)p.BrightnessGamma);
                r = Power(Limit(r, zero, one), gamma);
                g = Power(Limit(g, zero, one), gamma);
                b = Power(Limit(b, zero, one), gamma);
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

            Vector256.Store(Pack(ToBytes(Limit(r, zero, one) * 255f), ToBytes(Limit(g, zero, one) * 255f), ToBytes(Limit(b, zero, one) * 255f), alpha), at);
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
    /// <paramref name="v"/> (0 to 1) to the power of <paramref name="gamma"/>, as 2^(gamma · log2 v). In double precision: the
    /// result has to be the same as MathF.Pow's, because sharpening makes a difference of one level four times bigger. Those
    /// of .NET are slow until they have been used many times, so the first changes in the editor took four times longer.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<float> Power(Vector256<float> v, Vector256<double> gamma)
    {
        // v = m · 2^e with m between √½ and √2.
        var bits = v.AsInt32() - Vector256.Create(0x3F3504F3); // the bits of √½
        var e = Vector256.ShiftRightArithmetic(bits, 23);
        var m = ((bits & Vector256.Create(0x007FFFFF)) + Vector256.Create(0x3F3504F3)).AsSingle();
        return Vector256.Create(Half(m.GetLower(), e.GetLower(), gamma), Half(m.GetUpper(), e.GetUpper(), gamma));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector128<float> Half(Vector128<float> mantissa, Vector128<int> exponent, Vector256<double> gamma)
        {
            // log2 m from the series of the inverse hyperbolic tangent: 2/ln 2 · (t + t³/3 + t⁵/5 + …).
            var (m, one) = (Avx.ConvertToVector256Double(mantissa), Vector256.Create(1d));
            var t = (m - one) / (m + one);
            var u = t * t;
            var log = Then(Then(Then(Then(Then(Vector256.Create(0.2623081892525388), u, 0.3205988979753252), u, 0.4121985831111324), u, 0.5770780163555854), u, 0.9617966939259756), u, 2.8853900817779268);
            log = log * t + Avx.ConvertToVector256Double(exponent);

            // 2^y = 2^i · 2^f with f between -½ and ½.
            var y = Avx.Max(log * gamma, Vector256.Create(-1000d));
            var i = Avx.ConvertToVector128Int32(y);
            var f = y - Avx.ConvertToVector256Double(i);
            var power = Then(Then(Then(Then(Vector256.Create(1.0178086009239699e-07), f, 1.3215486790144307e-06), f, 1.525273380405984e-05), f, 0.00015403530393381608), f, 0.0013333558146428443);
            power = Then(Then(Then(Then(Then(power, f, 0.009618129107628477), f, 0.05550410866482158), f, 0.2402265069591007), f, 0.6931471805599453), f, 1);
            var scale = Vector256.ShiftLeft(Avx2.ConvertToVector256Int64(i) + Vector256.Create(1023L), 52).AsDouble();
            return Avx.ConvertToVector128Single(power * scale);
        }

        // The next term of a polynomial, from the last to the first.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<double> Then(Vector256<double> sum, Vector256<double> x, double term) => Vector256.MultiplyAddEstimate(sum, x, Vector256.Create(term));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<int> ToBytes(Vector256<float> v) => Avx.ConvertToVector256Int32WithTruncation(v + Vector256.Create(0.5f));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<uint> Pack(Vector256<int> r, Vector256<int> g, Vector256<int> b, Vector256<uint> alpha) =>
        (b | Vector256.ShiftLeft(g, 8) | Vector256.ShiftLeft(r, 16)).AsUInt32() | alpha;
}
