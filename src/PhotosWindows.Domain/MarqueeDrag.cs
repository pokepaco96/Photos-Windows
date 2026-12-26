namespace PhotosWindows.Domain;

/// <summary>Positions to take out of the selection and to add to it.</summary>
public sealed record SelectionChange(IReadOnlyList<IndexRange> Remove, IReadOnlyList<IndexRange> Add);

/// <summary>
/// A selection rectangle while it is dragged: what it selects at each moment, and how far the grid has to scroll. It knows
/// nothing of the screen; the grid tells it where the pointer is, in the coordinates of the grid's content.
/// </summary>
public sealed class MarqueeDrag
{
    /// <summary>Movement that turns a click into a drag (the system default is 4 px).</summary>
    private const double Threshold = 5;

    private readonly (double X, double Y) _anchor;
    private readonly MarqueeMode _mode;
    private readonly IReadOnlyList<IndexRange> _before;
    private TileGridLayout _layout;
    private double _shift;
    private TileRect? _rectangle;
    private double _scroll;
    private TimeSpan? _lastFrame;

    /// <param name="layout">Where the tiles are.</param>
    /// <param name="shift">How much lower than <paramref name="layout"/> says the tiles really are (margins of the panel).</param>
    /// <param name="anchor">Where the button was pressed.</param>
    /// <param name="mode">What the keys held at that moment ask for.</param>
    /// <param name="before">What was selected then.</param>
    public MarqueeDrag(TileGridLayout layout, double shift, (double X, double Y) anchor, MarqueeMode mode, IReadOnlyList<IndexRange> before)
    {
        _layout = layout;
        _shift = shift;
        _anchor = anchor;
        _mode = mode;
        _before = before;
        Selection = before;
    }

    /// <summary>What is selected now.</summary>
    public IReadOnlyList<IndexRange> Selection { get; private set; }

    public static bool IsDrag(double dx, double dy) => Math.Abs(dx) >= Threshold || Math.Abs(dy) >= Threshold;

    /// <summary>The tiles have moved: the window changed size.</summary>
    public void Resize(TileGridLayout layout, double shift)
    {
        _layout = layout;
        _shift = shift;
        _rectangle = null;
    }

    /// <summary>The rectangle now ends here. Null when it is the same as before or selects the same.</summary>
    public SelectionChange? MoveTo(double x, double y, out TileRect rectangle)
    {
        rectangle = TileRect.Between(_anchor.X, _anchor.Y, x, y);
        if (_rectangle == rectangle) return null;
        _rectangle = rectangle;
        var touching = _layout.Touching(rectangle with { Top = rectangle.Top - _shift, Bottom = rectangle.Bottom - _shift });
        return Select(IndexRanges.Combine(_before, touching, _mode));
    }

    /// <summary>Back to what was selected before the drag.</summary>
    public SelectionChange? Cancel() => Select(_before);

    private SelectionChange? Select(IReadOnlyList<IndexRange> selection)
    {
        var change = new SelectionChange(IndexRanges.Except(Selection, selection), IndexRanges.Except(selection, Selection));
        Selection = selection;
        return change.Remove.Count == 0 && change.Add.Count == 0 ? null : change;
    }

    /// <summary>
    /// Call it once per frame: the place the grid has to scroll to because the pointer is near or past one of its edges;
    /// null when it stays. The distance depends on the time passed and not on the number of frames.
    /// </summary>
    /// <param name="now">Time of the frame.</param>
    /// <param name="pointerY">Pointer in the visible part of the grid (negative above it).</param>
    /// <param name="height">Height of the visible part.</param>
    /// <param name="offset">Where the grid is.</param>
    /// <param name="end">Where the grid is when it is scrolled to the end.</param>
    public double? Scroll(TimeSpan now, double pointerY, double height, double offset, double end)
    {
        var elapsed = Math.Min(0.1, (now - (_lastFrame ?? now)).TotalSeconds);
        var speed = EdgeScroll.Speed(pointerY, height);
        if (_lastFrame is null || speed == 0 || end <= 0) _scroll = offset;
        _lastFrame = now;
        if (speed == 0 || end <= 0) return null;
        // What was asked for, not where the grid says it is: it moves a little later, and small steps were lost.
        var target = Math.Clamp(_scroll + speed * elapsed, 0, end);
        if (Math.Abs(target - _scroll) < 0.5) return null;
        return _scroll = target;
    }
}
