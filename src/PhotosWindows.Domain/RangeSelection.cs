namespace PhotosWindows.Domain;

/// <summary>
/// What is selected in a long list, kept as runs of positions: selecting or clearing 100,000 photos costs the same as one.
/// The list tells it when items are inserted or removed, so the same photos stay selected.
/// </summary>
public sealed class RangeSelection
{
    private IReadOnlyList<IndexRange> _ranges = [];

    /// <summary>Ordered and without overlaps. A new list each time it changes: it can be kept.</summary>
    public IReadOnlyList<IndexRange> Ranges => _ranges;

    public int Count { get; private set; }

    public bool Contains(int index)
    {
        var at = LastStartingBy(index);
        return at >= 0 && index < _ranges[at].End;
    }

    public void Select(IndexRange range)
    {
        if (range.Length > 0) Set(IndexRanges.Combine(_ranges, [range], MarqueeMode.Add));
    }

    public void Deselect(IndexRange range)
    {
        if (range.Length > 0) Set(IndexRanges.Except(_ranges, [range]));
    }

    public void SelectOnly(IndexRange range) => Set(range.Length > 0 ? [range] : []);

    public void Clear() => Set([]);

    /// <summary><paramref name="count"/> new items at <paramref name="index"/>: they are not selected, and what was after them moves.</summary>
    public void Inserted(int index, int count)
    {
        if (count <= 0 || _ranges.Count == 0 || _ranges[^1].End <= index) return;
        var next = new List<IndexRange>(_ranges.Count + 1);
        foreach (var r in _ranges)
        {
            if (r.End <= index) next.Add(r);
            else if (r.First >= index) next.Add(r with { First = r.First + count });
            else next.AddRange([new IndexRange(r.First, index - r.First), new IndexRange(index + count, r.End - index)]);
        }

        Set(next);
    }

    /// <summary>The items at <paramref name="index"/> are gone.</summary>
    public void Removed(int index, int count)
    {
        if (count <= 0 || _ranges.Count == 0 || _ranges[^1].End <= index) return;
        var next = new List<IndexRange>(_ranges.Count);
        foreach (var r in _ranges)
        {
            // The part before, and the part after moved back; when both remain they become one run.
            var before = Math.Clamp(index - r.First, 0, r.Length);
            var after = Math.Clamp(r.End - index - count, 0, r.Length);
            if (before + after > 0) IndexRanges.Append(next, new IndexRange(before > 0 ? r.First : Math.Max(r.First - count, index), before + after));
        }

        Set(next);
    }

    private void Set(IReadOnlyList<IndexRange> ranges)
    {
        _ranges = ranges;
        Count = IndexRanges.Count(ranges);
    }

    /// <summary>Position of the last run that starts at or before an item, or -1.</summary>
    private int LastStartingBy(int index)
    {
        var (low, high) = (0, _ranges.Count - 1);
        while (low <= high)
        {
            var middle = (low + high) / 2;
            if (_ranges[middle].First <= index) low = middle + 1;
            else high = middle - 1;
        }

        return high;
    }
}
