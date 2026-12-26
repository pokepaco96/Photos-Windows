namespace PhotosWindows.Domain;

/// <summary>A run of consecutive items in a grid, by their position in the whole (ungrouped) list.</summary>
public readonly record struct IndexRange(int First, int Length)
{
    public int End => First + Length;
}

/// <summary>How a selection rectangle combines with what was selected before the drag (same rules as File Explorer).</summary>
public enum MarqueeMode
{
    /// <summary>No key: only what the rectangle touches.</summary>
    Replace,

    /// <summary>Shift: what was selected plus what the rectangle touches.</summary>
    Add,

    /// <summary>Ctrl: what the rectangle touches changes state; the rest stays as it was.</summary>
    Toggle,
}

/// <summary>A rectangle in the coordinates of the grid's content (it grows down as the grid scrolls).</summary>
public readonly record struct TileRect(double Left, double Top, double Right, double Bottom)
{
    /// <summary>The rectangle between two corners given in any order.</summary>
    public static TileRect Between(double x1, double y1, double x2, double y2) =>
        new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
}

/// <summary>
/// Geometry of a grid of equal tiles in rows, split into groups with a header each. The real grid only creates the tiles
/// near the screen; computing the positions instead of asking the tiles makes it possible to select thousands of photos
/// while scrolling, including rows that were scrolled past without ever being created.
/// </summary>
public sealed class TileGridLayout
{
    private readonly int[] _firstIndex; // first item of each group, plus the total at the end
    private readonly double[] _top;     // top of each group (its header), plus the bottom of the last one
    private readonly double _tileWidth;
    private readonly double _tileHeight;
    private readonly double _headerHeight;
    private readonly double _gap;

    /// <param name="groupSizes">Items per group, in order.</param>
    /// <param name="columns">Tiles per row.</param>
    /// <param name="tileWidth">Width of a cell, margins included.</param>
    /// <param name="tileHeight">Height of a cell, margins included.</param>
    /// <param name="headerHeight">Height of a group header; 0 when the grid is not grouped.</param>
    /// <param name="gap">Empty border on each side of a cell: a rectangle inside it touches nothing.</param>
    public TileGridLayout(IReadOnlyList<int> groupSizes, int columns, double tileWidth, double tileHeight, double headerHeight, double gap = 0)
    {
        ArgumentNullException.ThrowIfNull(groupSizes);
        ArgumentOutOfRangeException.ThrowIfLessThan(columns, 1);
        if (!(tileWidth > 0) || !(tileHeight > 0)) throw new ArgumentOutOfRangeException(nameof(tileWidth), "Tiles need a size.");
        Columns = columns;
        _tileWidth = tileWidth;
        _tileHeight = tileHeight;
        _headerHeight = Math.Max(0, headerHeight);
        _gap = Math.Clamp(gap, 0, Math.Min(tileWidth, tileHeight) / 2);
        _firstIndex = new int[groupSizes.Count + 1];
        _top = new double[groupSizes.Count + 1];
        for (var g = 0; g < groupSizes.Count; g++)
        {
            _firstIndex[g + 1] = _firstIndex[g] + groupSizes[g];
            _top[g + 1] = _top[g] + _headerHeight + (groupSizes[g] + columns - 1) / columns * tileHeight;
        }
    }

    public int Columns { get; }

    public int Count => _firstIndex[^1];

    public double Height => _top[^1];

    /// <summary>Top left corner of an item's cell.</summary>
    public (double X, double Y) PositionOf(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        var g = Array.BinarySearch(_firstIndex, index);
        if (g < 0) g = ~g - 1;
        while (_firstIndex[g + 1] == _firstIndex[g]) g++; // an empty group starts at the same index as the next one
        var i = index - _firstIndex[g];
        return (i % Columns * _tileWidth, _top[g] + _headerHeight + i / Columns * _tileHeight);
    }

    /// <summary>Items whose tile touches the rectangle, as ordered, merged runs. Only the rows inside it are visited.</summary>
    public IReadOnlyList<IndexRange> Touching(TileRect rect)
    {
        var result = new List<IndexRange>();
        var firstColumn = Math.Max(0, (int)Math.Floor((rect.Left - _tileWidth + _gap) / _tileWidth) + 1);
        var lastColumn = Math.Min(Columns - 1, (int)Math.Floor((rect.Right - _gap) / _tileWidth));
        if (firstColumn > lastColumn || Count == 0) return result;

        var group = Array.BinarySearch(_top, rect.Top);
        if (group < 0) group = Math.Max(0, ~group - 1);
        for (; group < _top.Length - 1 && _top[group] <= rect.Bottom; group++)
        {
            var size = _firstIndex[group + 1] - _firstIndex[group];
            if (size == 0) continue;
            var tilesTop = _top[group] + _headerHeight;
            var firstRow = Math.Max(0, (int)Math.Floor((rect.Top - tilesTop - _tileHeight + _gap) / _tileHeight) + 1);
            var lastRow = Math.Min((size - 1) / Columns, (int)Math.Floor((rect.Bottom - tilesTop - _gap) / _tileHeight));
            for (var row = firstRow; row <= lastRow; row++)
            {
                var from = row * Columns + firstColumn;
                var to = Math.Min(row * Columns + lastColumn, size - 1);
                if (from <= to) IndexRanges.Append(result, new IndexRange(_firstIndex[group] + from, to - from + 1));
            }
        }

        return result;
    }
}

/// <summary>Set operations on ordered, non-overlapping runs: a selection of thousands of photos is usually a few runs.</summary>
public static class IndexRanges
{
    /// <summary>Sorts and merges overlapping or touching runs.</summary>
    public static IReadOnlyList<IndexRange> Normalize(IEnumerable<IndexRange> ranges)
    {
        var result = new List<IndexRange>();
        foreach (var r in ranges.Where(r => r.Length > 0).OrderBy(r => r.First)) Append(result, r);
        return result;
    }

    /// <summary>What is selected when a rectangle touches <paramref name="touching"/>.</summary>
    public static IReadOnlyList<IndexRange> Combine(IReadOnlyList<IndexRange> before, IReadOnlyList<IndexRange> touching, MarqueeMode mode) => mode switch
    {
        MarqueeMode.Add => Merge(before, touching, static (a, b) => a || b),
        MarqueeMode.Toggle => Merge(before, touching, static (a, b) => a != b),
        _ => touching,
    };

    /// <summary>
    /// What is selected after choosing a whole group (a day) from its header. Toggle takes the group out only when all of it
    /// was selected: with some photos missing, it is completed.
    /// </summary>
    public static IReadOnlyList<IndexRange> WithGroup(IReadOnlyList<IndexRange> before, IndexRange group, MarqueeMode mode)
    {
        IReadOnlyList<IndexRange> all = group.Length > 0 ? [group] : [];
        return mode == MarqueeMode.Toggle && Except(all, before).Count > 0 ? Combine(before, all, MarqueeMode.Add) : Combine(before, all, mode);
    }

    /// <summary>Items of <paramref name="a"/> that are not in <paramref name="b"/>.</summary>
    public static IReadOnlyList<IndexRange> Except(IReadOnlyList<IndexRange> a, IReadOnlyList<IndexRange> b) => Merge(a, b, static (x, y) => x && !y);

    public static int Count(IReadOnlyList<IndexRange> ranges)
    {
        var total = 0;
        foreach (var r in ranges) total += r.Length;
        return total;
    }

    internal static void Append(List<IndexRange> ranges, IndexRange next)
    {
        if (ranges.Count > 0 && ranges[^1] is var last && next.First <= last.End)
        {
            ranges[^1] = new IndexRange(last.First, Math.Max(last.End, next.End) - last.First);
        }
        else
        {
            ranges.Add(next);
        }
    }

    /// <summary>Sweeps both lists once, keeping the stretches where <paramref name="keep"/> is true.</summary>
    private static List<IndexRange> Merge(IReadOnlyList<IndexRange> a, IReadOnlyList<IndexRange> b, Func<bool, bool, bool> keep)
    {
        var result = new List<IndexRange>();
        int ia = 0, ib = 0;
        var position = int.MinValue;
        while (ia < a.Count || ib < b.Count)
        {
            var inA = ia < a.Count && a[ia].First <= position;
            var inB = ib < b.Count && b[ib].First <= position;
            var next = Math.Min(
                ia < a.Count ? (inA ? a[ia].End : a[ia].First) : int.MaxValue,
                ib < b.Count ? (inB ? b[ib].End : b[ib].First) : int.MaxValue);
            if (keep(inA, inB) && next > position) Append(result, new IndexRange(position, next - position));
            position = next;
            if (ia < a.Count && a[ia].End <= position) ia++;
            if (ib < b.Count && b[ib].End <= position) ib++;
        }

        return result;
    }
}

/// <summary>Speed of the grid while the pointer is dragged near or past its top or bottom edge.</summary>
public static class EdgeScroll
{
    /// <summary>
    /// Pixels per second (negative = up). Starts <paramref name="zone"/> pixels inside the edge and keeps growing outside
    /// it, up to <paramref name="maxSpeed"/>.
    /// </summary>
    public static double Speed(double y, double height, double zone = 48, double maxSpeed = 6000)
    {
        if (height <= 0) return 0;
        zone = Math.Min(zone, height / 4);
        var into = y < zone ? y - zone : y > height - zone ? y - (height - zone) : 0;
        if (into == 0) return 0;
        var t = Math.Abs(into) / zone;
        return Math.Sign(into) * Math.Min(maxSpeed, 300 * t + 700 * t * t);
    }
}
