using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace PhotosWindows.Imaging;

/// <summary>
/// Changes the size of an opaque BGRA picture, and turns or mirrors it on the way, with the same filters that Skia uses here:
/// cubic (Mitchell) down to half the size; below that, an average between two copies of the picture, each half as big as the
/// one before.
/// </summary>
/// <remarks>
/// Skia reads 16 pixels for each one it makes with the cubic filter. Without a rotation in between, the same sum can be done in
/// two steps, first along the rows and then along the columns, with 4 readings in each: about ten times faster. Between both,
/// the values keep 6 bits below the unit, so a result can only differ from Skia's when it falls halfway between two levels (1
/// of 255 at most). Skia keeps the half copies in a cache of 32 MB; those of a photo of 48 MP do not fit in it, and each thread
/// made them again. Without AVX2 (old PCs, ARM64) and for pictures with transparency, Skia does it all.
/// </remarks>
internal static class Resampler
{
    private const int WeightBits = 14;
    private const int KeptBits = 6;
    private const int Together = 16; // rows made by one thread: a multiple of these, so two threads never write in the same line of the cache

    /// <summary>True when each output row or column comes from rows or columns of the source, and it is not made bigger.</summary>
    public static bool CanDraw(in Affine total, double scale, int sourceWidth, int sourceHeight) => Avx2.IsSupported && scale <= 1
        && ((total.M12 == 0 && total.M21 == 0) || (total.M11 == 0 && total.M22 == 0))
        && (scale >= 0.5 || Math.Min(sourceWidth, sourceHeight) >> ((int)Halvings(scale) + 1) >= 2);

    /// <summary>How many times the picture is halved. The fraction is the share of the next copy. As Skia, half a step less, for more detail.</summary>
    private static double Halvings(double scale) => -Math.Log2(scale) - 0.5;

    /// <param name="source">Opaque BGRA pixels, <paramref name="stride"/> bytes from each row to the next.</param>
    /// <param name="total">From the stored pixels to those of the output.</param>
    /// <param name="scale">How big the output is compared with the source.</param>
    /// <param name="threads">How many parts of the picture are made at the same time.</param>
    public static unsafe void Draw(byte* source, int sourceWidth, int sourceHeight, int stride, in Affine total, double scale, byte* output, int width, int height, int outputStride, int threads)
    {
        var turned = total.M11 == 0 && total.M22 == 0;
        // "Along" is the direction of the stored rows and "across" that of the stored columns. A photo taken upright has its
        // rows stored as columns: the output is made lying down and turned eight rows at a time.
        var (alongScale, alongOffset, alongLength) = turned ? (total.M21, total.Dy, height) : (total.M11, total.Dx, width);
        var (acrossScale, acrossOffset, acrossLength) = turned ? (total.M12, total.Dx, width) : (total.M22, total.Dy, height);
        var picture = new Plane(source, sourceWidth, sourceHeight, stride);
        if (scale >= 0.5)
        {
            var along = new Axis(alongLength, alongScale, alongOffset, sourceWidth, sourceWidth, cubic: true);
            var across = new Axis(acrossLength, acrossScale, acrossOffset, sourceHeight, sourceHeight, cubic: true);
            var weights = across.Weights;
            Make(turned, threads, acrossLength, along.Length, output, outputStride, [new Reading(picture, along, across, 0, 4)], weights);
            return;
        }

        var level = (int)Halvings(scale);
        var share = Halvings(scale) - level; // of the smaller copy
        using var bigger = Halved(picture, level, threads);
        using var smaller = bigger.Halve(threads);
        Reading Of(Plane plane) => new(plane, new Axis(alongLength, alongScale, alongOffset, sourceWidth, plane.Width, cubic: false), new Axis(acrossLength, acrossScale, acrossOffset, sourceHeight, plane.Height, cubic: false), 1, 2);
        var readings = new[] { Of(bigger), Of(smaller) };
        var mixed = new short[acrossLength * 4];
        for (var y = 0; y < acrossLength; y++)
        {
            Span<double> parts = [readings[0].Across.Weights[y * 4 + 1] * (1 - share), readings[0].Across.Weights[y * 4 + 2] * (1 - share), readings[1].Across.Weights[y * 4 + 1] * share, readings[1].Across.Weights[y * 4 + 2] * share];
            Whole(parts, mixed.AsSpan(y * 4, 4));
        }

        Make(turned, threads, acrossLength, alongLength, output, outputStride, readings, mixed);
    }

    /// <summary>Rounds weights that add up to one (1 &lt;&lt; WeightBits) so that they still do: a plain colour has to stay as it is.</summary>
    private static void Whole(ReadOnlySpan<double> exact, Span<short> weights)
    {
        var (sum, biggest) = (0, 0);
        for (var i = 0; i < 4; i++)
        {
            weights[i] = (short)Math.Round(exact[i]);
            sum += weights[i];
            if (exact[i] > exact[biggest]) biggest = i;
        }

        weights[biggest] += (short)((1 << WeightBits) - sum);
    }

    /// <summary>Which rows of a plane each output row is made from: <paramref name="Count"/> of them, from the one numbered <paramref name="First"/>.</summary>
    private sealed record Reading(Plane Plane, Axis Along, Axis Across, int First, int Count);

    private static unsafe void Make(bool turned, int threads, int rows, int length, byte* output, int outputStride, Reading[] readings, short[] weights)
    {
        InParallel(rows, threads, (from, to) =>
        {
            var rowLength = length * 4;
            var values = ArrayPool<short>.Shared.Rent(rowLength * 4);
            var lying = turned ? ArrayPool<byte>.Shared.Rent(rowLength * 8) : [];
            var kept = stackalloc int[4] { -1, -1, -1, -1 };
            var four = stackalloc short*[4];
            fixed (short* first = values, across = weights)
            fixed (byte* turning = lying)
            {
                for (var y = from; y < to; y++)
                {
                    // The four rows it needs: most were already worked out for the previous one.
                    var next = 0;
                    foreach (var reading in readings)
                    {
                        var slots = next;
                        for (var tap = 0; tap < reading.Count; tap++)
                        {
                            var row = Math.Clamp(reading.Across.Starts[y] + reading.First + tap, 0, reading.Plane.Height - 1);
                            var slot = slots + row % reading.Count;
                            four[next++] = first + (long)slot * rowLength;
                            if (kept[slot] == row) continue;
                            kept[slot] = row;
                            AlongRow(reading.Plane.Row(row), reading.Plane.Width, reading.Along, first + (long)slot * rowLength);
                        }
                    }

                    var waiting = (y - from) & 7;
                    AcrossRows(four, across + y * 4, turned ? turning + (long)waiting * rowLength : output + (long)y * outputStride, rowLength);
                    if (turned && (waiting == 7 || y + 1 == to)) Turn(turning, rowLength, output + (long)(y - waiting) * 4, outputStride, length, waiting + 1);
                }
            }

            ArrayPool<short>.Shared.Return(values);
            if (turned) ArrayPool<byte>.Shared.Return(lying);
        });
    }

    private static void InParallel(int rows, int threads, Action<int, int> work)
    {
        var bands = Math.Clamp(threads, 1, Math.Max(1, rows / Together));
        if (bands == 1)
        {
            work(0, rows);
            return;
        }

        int Start(int band) => band == bands ? rows : (int)((long)rows * band / bands) / Together * Together;
        Parallel.For(0, bands, band => work(Start(band), Start(band + 1)));
    }

    /// <summary>For each output position, the first of the four stored pixels it is made from and how much of each.</summary>
    private sealed class Axis
    {
        /// <param name="length">How many positions the output has.</param>
        /// <param name="scale">From the original size to the output.</param>
        /// <param name="offset">Where the first pixel of the original falls in the output.</param>
        /// <param name="original">How many pixels the original has in this direction, and <paramref name="stored"/> the copy that is read.</param>
        /// <param name="cubic">With four pixels; without it, between the two nearest ones.</param>
        public Axis(int length, double scale, double offset, int original, int stored, bool cubic)
        {
            Length = length;
            Starts = new int[length];
            Weights = new short[length * 4];
            InsideFrom = length;
            Span<double> weights = stackalloc double[4];
            for (var i = 0; i < length; i++)
            {
                var at = (i + 0.5 - offset) / scale * stored / original - 0.5;
                var whole = Math.Floor(at);
                var part = at - whole;
                for (var tap = 0; tap < 4; tap++)
                {
                    var distance = Math.Abs(part + 1 - tap);
                    weights[tap] = (1 << WeightBits) * (cubic ? Mitchell(distance) : Math.Max(0, 1 - distance));
                }

                Whole(weights, Weights.AsSpan(i * 4, 4));
                var start = Starts[i] = (int)whole - 1;
                if (start < 0 || start + 4 > stored) continue;
                InsideFrom = Math.Min(InsideFrom, i);
                InsideTo = i + 1;
            }

            if (InsideTo == 0) InsideFrom = 0;
        }

        public int Length { get; }

        public int[] Starts { get; }

        public short[] Weights { get; }

        /// <summary>Between these two positions the four pixels are all inside the picture (it may be read backwards).</summary>
        public int InsideFrom { get; }

        public int InsideTo { get; }

        /// <summary>The filter of Mitchell and Netravali, with B = C = 1/3, up to two pixels away.</summary>
        private static double Mitchell(double d) => d < 1 ? (7 * d * d * d - 12 * d * d + 16 / 3d) / 6 : (-7 / 3d * d * d * d + 12 * d * d - 20 * d + 32 / 3d) / 6;
    }

    /// <summary>A picture in memory: the one that is given, or a smaller copy of it.</summary>
    private sealed unsafe class Plane(byte* pixels, int width, int height, int stride, bool owned = false) : IDisposable
    {
        private byte* _pixels = pixels;

        public int Width { get; } = width;

        public int Height { get; } = height;

        public byte* Row(int y) => _pixels + (long)y * stride;

        /// <summary>
        /// A copy half as wide and high. Each pixel is the average of the 2 × 2 it takes the place of; when the width or the
        /// height is odd, of three in that direction, with double weight for the one in the middle.
        /// </summary>
        public Plane Halve(int threads)
        {
            var (width, height) = (Width / 2, Height / 2);
            var half = new Plane((byte*)NativeMemory.Alloc((nuint)width * (nuint)height, 4), width, height, width * 4, owned: true);
            var (oddWidth, oddHeight) = ((Width & 1) == 1, (Height & 1) == 1);
            InParallel(height, threads, (from, to) =>
            {
                for (var y = from; y < to; y++) HalveRows(Row(y * 2), Row(y * 2 + 1), oddHeight ? Row(y * 2 + 2) : null, half.Row(y), width, oddWidth);
            });
            return half;
        }

        public void Dispose()
        {
            if (owned) NativeMemory.Free(_pixels);
            _pixels = null;
        }
    }

    private static Plane Halved(Plane plane, int times, int threads)
    {
        var last = plane;
        for (var i = 0; i < times; i++)
        {
            var next = last.Halve(threads);
            if (last != plane) last.Dispose();
            last = next;
        }

        return last;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)] // fast from the first photo, without a slow first version
    private static unsafe void HalveRows(byte* a, byte* b, byte* c, byte* half, int width, bool threeWide)
    {
        var shift = (byte)(2 + (threeWide ? 1 : 0) + (c != null ? 1 : 0));
        var x = 0;
        // Reads 16 pixels, or 18 when it is three wide, to make 8.
        for (; x <= width - 9; x += 8)
        {
            var (first, second) = (Four(a, b, c, x * 8, threeWide, shift), Four(a, b, c, x * 8 + 32, threeWide, shift));
            Vector256.Store(Avx2.Permute4x64(Avx2.PackUnsignedSaturate(first, second).AsInt64(), 0b11_01_10_00).AsByte(), half + x * 4);
        }

        for (; x < width; x++)
        {
            for (var channel = 0; channel < 4; channel++)
            {
                var at = x * 8 + channel;
                var sum = Down(at) + Down(at + 4) * (threeWide ? 2 : 1) + (threeWide ? Down(at + 8) : 0);
                half[x * 4 + channel] = (byte)(sum >> shift);
            }
        }

        int Down(int at) => c == null ? a[at] + b[at] : a[at] + 2 * b[at] + c[at];
    }

    /// <summary>Four averages, as 16-bit numbers, from the eight pixels at <paramref name="at"/>.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe Vector256<short> Four(byte* a, byte* b, byte* c, int at, bool threeWide, byte shift)
    {
        var (low, high) = Down(a + at, b + at, c == null ? null : c + at);
        // Of each pair of pixels, the left ones and the right ones.
        var left = Avx2.UnpackLow(low.AsInt64(), high.AsInt64()).AsInt16();
        var right = Avx2.UnpackHigh(low.AsInt64(), high.AsInt64()).AsInt16();
        var sum = left + right;
        if (threeWide)
        {
            var (nextLow, nextHigh) = Down(a + at + 8, b + at + 8, c == null ? null : c + at + 8);
            sum += right + Avx2.UnpackLow(nextLow.AsInt64(), nextHigh.AsInt64()).AsInt16();
        }

        return Avx2.ShiftRightLogical(sum, Vector128.CreateScalar((short)shift));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe (Vector256<short> Low, Vector256<short> High) Down(byte* a, byte* b, byte* c)
    {
        var (va, vb, zero) = (Vector256.Load(a), Vector256.Load(b), Vector256<byte>.Zero);
        var (bl, bh) = (Avx2.UnpackLow(vb, zero).AsInt16(), Avx2.UnpackHigh(vb, zero).AsInt16());
        var (low, high) = (Avx2.UnpackLow(va, zero).AsInt16() + bl, Avx2.UnpackHigh(va, zero).AsInt16() + bh);
        if (c == null) return (low, high);
        var vc = Vector256.Load(c);
        return (low + bl + Avx2.UnpackLow(vc, zero).AsInt16(), high + bh + Avx2.UnpackHigh(vc, zero).AsInt16());
    }

    private static unsafe void AlongPixels(byte* row, int stored, int* starts, short* weights, int from, int to, short* values)
    {
        for (var x = from; x < to; x++)
        {
            for (var c = 0; c < 4; c++)
            {
                var sum = 1 << (WeightBits - KeptBits - 1);
                for (var tap = 0; tap < 4; tap++) sum += row[Math.Clamp(starts[x] + tap, 0, stored - 1) * 4 + c] * weights[x * 4 + tap];
                values[x * 4 + c] = (short)(sum >> (WeightBits - KeptBits));
            }
        }
    }

    private static unsafe void AlongRow(byte* row, int stored, Axis axis, short* values)
    {
        fixed (int* starts = axis.Starts)
        fixed (short* weights = axis.Weights)
        {
            AlongPixels(row, stored, starts, weights, 0, axis.InsideFrom, values);
            var done = AlongInside(row, starts, weights, axis.InsideFrom, axis.InsideTo, values);
            AlongPixels(row, stored, starts, weights, done, axis.Length, values);
        }
    }

    /// <summary>Four pixels at a time, where everything they need is inside the row. Returns where it stopped.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe int AlongInside(byte* row, int* starts, short* weights, int x, int to, short* values)
    {
        // The same channel of two neighbours together, as MultiplyAddAdjacent wants them.
        var pairs = Vector256.Create((byte)0, 4, 1, 5, 2, 6, 3, 7, 8, 12, 9, 13, 10, 14, 11, 15, 0, 4, 1, 5, 2, 6, 3, 7, 8, 12, 9, 13, 10, 14, 11, 15);
        for (; x <= to - 4; x += 4)
        {
            var four = Avx2.PackSignedSaturate(Two(row, starts + x, weights + x * 4, pairs), Two(row, starts + x + 2, weights + x * 4 + 8, pairs));
            Vector256.Store(Avx2.Permute4x64(four.AsInt64(), 0b11_01_10_00).AsInt16(), values + x * 4);
        }

        return x;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<int> Two(byte* row, int* starts, short* weights, Vector256<byte> pairs)
        {
            var pixels = Avx2.Shuffle(Vector256.Create(Vector128.Load(row + (long)starts[0] * 4), Vector128.Load(row + (long)starts[1] * 4)), pairs);
            var both = Avx2.Permute4x64(Vector128.Load(weights).AsInt64().ToVector256Unsafe(), 0b01_01_00_00).AsInt32();
            var sum = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(pixels, Vector256<byte>.Zero).AsInt16(), Avx2.Shuffle(both, 0b00_00_00_00).AsInt16())
                + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(pixels, Vector256<byte>.Zero).AsInt16(), Avx2.Shuffle(both, 0b01_01_01_01).AsInt16());
            return Vector256.ShiftRightArithmetic(sum + Vector256.Create(1 << (WeightBits - KeptBits - 1)), WeightBits - KeptBits);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void AcrossRows(short** rows, short* weights, byte* target, int length)
    {
        const int Shift = WeightBits + KeptBits;
        short* a = rows[0], b = rows[1], c = rows[2], d = rows[3];
        var firsts = Vector256.Create((weights[1] << 16) | (ushort)weights[0]).AsInt16();
        var lasts = Vector256.Create((weights[3] << 16) | (ushort)weights[2]).AsInt16();
        var i = 0;
        for (; i <= length - 32; i += 32)
        {
            var bytes = Avx2.PackUnsignedSaturate(Sixteen(a + i, b + i, c + i, d + i, firsts, lasts), Sixteen(a + i + 16, b + i + 16, c + i + 16, d + i + 16, firsts, lasts));
            Vector256.Store(Avx2.Permute4x64(bytes.AsInt64(), 0b11_01_10_00).AsByte(), target + i);
        }

        for (; i < length; i++)
        {
            var sum = a[i] * weights[0] + b[i] * weights[1] + c[i] * weights[2] + d[i] * weights[3];
            target[i] = (byte)Math.Clamp((sum + (1 << (Shift - 1))) >> Shift, 0, 255);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<short> Sixteen(short* a, short* b, short* c, short* d, Vector256<short> firsts, Vector256<short> lasts)
        {
            var (ra, rb, rc, rd) = (Vector256.Load(a), Vector256.Load(b), Vector256.Load(c), Vector256.Load(d));
            var half = Vector256.Create(1 << (Shift - 1));
            var low = Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(ra, rb), firsts) + Avx2.MultiplyAddAdjacent(Avx2.UnpackLow(rc, rd), lasts);
            var high = Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(ra, rb), firsts) + Avx2.MultiplyAddAdjacent(Avx2.UnpackHigh(rc, rd), lasts);
            return Avx2.PackSignedSaturate(Vector256.ShiftRightArithmetic(low + half, Shift), Vector256.ShiftRightArithmetic(high + half, Shift));
        }
    }

    /// <summary>Writes up to eight rows of <paramref name="length"/> pixels as columns.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static unsafe void Turn(byte* rows, int rowStride, byte* columns, int columnStride, int length, int count)
    {
        var x = 0;
        if (count == 8)
        {
            for (; x <= length - 8; x += 8)
            {
                var from = rows + x * 4;
                Vector256<uint> a = Row(from, rowStride, 0), b = Row(from, rowStride, 1), c = Row(from, rowStride, 2), d = Row(from, rowStride, 3);
                Vector256<uint> e = Row(from, rowStride, 4), f = Row(from, rowStride, 5), g = Row(from, rowStride, 6), h = Row(from, rowStride, 7);
                var (ab0, ab1, cd0, cd1) = (Avx2.UnpackLow(a, b).AsUInt64(), Avx2.UnpackHigh(a, b).AsUInt64(), Avx2.UnpackLow(c, d).AsUInt64(), Avx2.UnpackHigh(c, d).AsUInt64());
                var (ef0, ef1, gh0, gh1) = (Avx2.UnpackLow(e, f).AsUInt64(), Avx2.UnpackHigh(e, f).AsUInt64(), Avx2.UnpackLow(g, h).AsUInt64(), Avx2.UnpackHigh(g, h).AsUInt64());
                var to = columns + (long)x * columnStride;
                Put(to, columnStride, 0, Avx2.UnpackLow(ab0, cd0), Avx2.UnpackLow(ef0, gh0));
                Put(to, columnStride, 1, Avx2.UnpackHigh(ab0, cd0), Avx2.UnpackHigh(ef0, gh0));
                Put(to, columnStride, 2, Avx2.UnpackLow(ab1, cd1), Avx2.UnpackLow(ef1, gh1));
                Put(to, columnStride, 3, Avx2.UnpackHigh(ab1, cd1), Avx2.UnpackHigh(ef1, gh1));
            }
        }

        for (; x < length; x++)
        {
            for (var row = 0; row < count; row++) *(uint*)(columns + (long)x * columnStride + row * 4) = *(uint*)(rows + (long)row * rowStride + x * 4);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Vector256<uint> Row(byte* from, int stride, int row) => Vector256.Load((uint*)(from + (long)row * stride));

        // Each pair of vectors has two of the columns: one in the first halves and another in the second ones.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Put(byte* to, int stride, int column, Vector256<ulong> top, Vector256<ulong> bottom)
        {
            Vector256.Store(Avx2.Permute2x128(top, bottom, 0x20), (ulong*)(to + (long)column * stride));
            Vector256.Store(Avx2.Permute2x128(top, bottom, 0x31), (ulong*)(to + (long)(column + 4) * stride));
        }
    }
}
