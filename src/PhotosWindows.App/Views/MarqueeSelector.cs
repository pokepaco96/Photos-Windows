using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Domain;
using Windows.Foundation;
using Windows.System;

namespace PhotosWindows.App.Views;

/// <summary>
/// Selects tiles by dragging a rectangle with the mouse, as in File Explorer: plain drag replaces the selection, Shift
/// adds to it, Ctrl inverts what the rectangle touches, Escape puts back what was selected, and the grid scrolls while the
/// pointer is near or past its top or bottom edge. Touch and pen keep scrolling the grid.
/// </summary>
/// <remarks>
/// The tiles under the rectangle are computed (<see cref="TileGridLayout"/>), not looked up: only the ones near the screen
/// exist. Pointer events just store the position; the selection is updated at most once per frame and only with what
/// changed since the previous one, so dragging over thousands of photos stays smooth.
/// </remarks>
internal sealed class MarqueeSelector
{
    private readonly GridView _grid;
    private readonly FrameworkElement _box;
    private readonly Func<IReadOnlyList<int>> _groupSizes;

    private bool _pressed;
    private uint _pointerId;
    private Pointer? _pointer;
    private Point _last;            // in the grid's coordinates (the viewport)
    private Point _pressedAt;
    private Point _anchor;          // in the panel's coordinates (the content)
    private MarqueeMode _mode;
    private bool _onItem;
    private bool _onEmpty;
    private bool _holding;
    private readonly KeyEventHandler _keyDown;
    private UIElement? _root;

    private Panel? _panel;
    private ScrollViewer? _scroller;
    private MarqueeDrag? _drag;
    private double _measuredWidth;
    private IReadOnlyList<IndexRange> _before = [];

    /// <param name="grid">Grid whose panel is an ItemsWrapGrid with equal tiles.</param>
    /// <param name="box">Element drawn as the rectangle; its parent must overlap the grid exactly.</param>
    /// <param name="groupSizes">Items of each group, or a single number when the grid is not grouped.</param>
    public MarqueeSelector(GridView grid, FrameworkElement box, Func<IReadOnlyList<int>> groupSizes)
    {
        _grid = grid;
        _box = box;
        _groupSizes = groupSizes;
        _keyDown = OnKeyDown;
        box.Visibility = Visibility.Collapsed;
        box.IsHitTestVisible = false;
        // The tiles mark these events as handled.
        grid.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPressed), handledEventsToo: true);
        grid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnMoved), handledEventsToo: true);
        grid.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnReleased), handledEventsToo: true);
        grid.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, e) => OnLost(e)), handledEventsToo: true);
        grid.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, e) => OnLost(e)), handledEventsToo: true);
        grid.Unloaded += (_, _) => End();
    }

    /// <summary>True while a rectangle is being dragged; the grid's own SelectionChanged can be ignored meanwhile.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Raised once per frame in which the rectangle changed the selection, and when the drag ends.</summary>
    public event EventHandler? SelectionUpdated;

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (IsActive || e.Pointer.PointerDeviceType != PointerDeviceType.Mouse) return;
        var point = e.GetCurrentPoint(_grid);
        if (!point.Properties.IsLeftButtonPressed || point.Properties.IsRightButtonPressed) return;
        _holding = false;
        _onItem = false;
        var onButton = false;
        for (var node = e.OriginalSource as DependencyObject; node is not null && !ReferenceEquals(node, _grid); node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollBar) return;
            if (node is SelectorItem) _onItem = true;
            if (node is ButtonBase) onButton = true;
        }

        // Where tiles can be reordered, dragging one moves it; the rectangle starts from the empty space.
        if (_onItem && _grid.CanDragItems) return;
        if (_grid.ItemsPanelRoot is not { } panel) return;
        _onEmpty = !_onItem && !onButton; // the header of a day is a button: clicking it selects, it does not clear
        _panel = panel;
        _pressed = true;
        _pointer = e.Pointer;
        _pointerId = e.Pointer.PointerId;
        _pressedAt = _last = point.Position;
        _anchor = _grid.TransformToVisual(panel).TransformPoint(point.Position);
        _mode = e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) ? MarqueeMode.Toggle
            : e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift) ? MarqueeMode.Add
            : MarqueeMode.Replace;
        _before = Ranges(_grid);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_pressed || e.Pointer.PointerId != _pointerId) return;
        var point = e.GetCurrentPoint(_grid);
        if (!point.Properties.IsLeftButtonPressed)
        {
            End();
            return;
        }

        _last = point.Position;
        if (!IsActive)
        {
            if (!MarqueeDrag.IsDrag(_last.X - _pressedAt.X, _last.Y - _pressedAt.Y)) return;
            if (!Begin())
            {
                _pressed = false;
                return;
            }
        }

        e.Handled = true;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_holding && e.Pointer.PointerId == _pointerId)
        {
            _holding = false;
            e.Handled = true;
            _grid.ReleasePointerCapture(e.Pointer);
            return;
        }

        if (!_pressed || e.Pointer.PointerId != _pointerId) return;
        if (IsActive)
        {
            _last = e.GetCurrentPoint(_grid).Position;
            Update();
            e.Handled = true;
        }
        else if (_onEmpty && _mode == MarqueeMode.Replace)
        {
            Select([]); // a click on the empty space clears the selection
        }

        End();
    }

    private void OnLost(PointerRoutedEventArgs e)
    {
        if (_pressed && e.Pointer.PointerId == _pointerId) End();
    }

    /// <summary>Escape: ends the drag and restores what was selected before it.</summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_drag is null || e.Key != VirtualKey.Escape) return;
        e.Handled = true;
        Apply(_drag.Cancel());
        End(holdPointer: true);
    }

    /// <summary>The grid's items changed: positions are no longer valid, so the drag ends with what it has selected.</summary>
    public void Stop() => End();

    private bool Begin()
    {
        if (_panel is null || Measure() is not var (layout, shift)) return false;
        _drag = new MarqueeDrag(layout, shift, (_anchor.X, _anchor.Y), _mode, _before);
        _scroller = Descendant<ScrollViewer>(_grid);
        IsActive = true;
        // Takes the pointer from the pressed tile, which then does not treat the release as a click on it.
        if (_pointer is not null) _grid.CapturePointer(_pointer);
        CompositionTarget.Rendering += OnRendering;
        // On the window's content: the keyboard focus may be anywhere (the search box, the side pane) during the drag.
        _root = _grid.XamlRoot?.Content;
        _root?.AddHandler(UIElement.PreviewKeyDownEvent, _keyDown, handledEventsToo: true);
        return true;
    }

    /// <param name="holdPointer">
    /// Keep the pointer until the button is released (Escape): given back now, the tile under it would take the release as a
    /// click and select itself.
    /// </param>
    private void End(bool holdPointer = false)
    {
        var wasActive = IsActive;
        _pressed = false;
        IsActive = false;
        if (!wasActive) return;
        CompositionTarget.Rendering -= OnRendering;
        _root?.RemoveHandler(UIElement.PreviewKeyDownEvent, _keyDown);
        _root = null;
        _box.Visibility = Visibility.Collapsed;
        _holding = holdPointer;
        if (_pointer is not null && !holdPointer) _grid.ReleasePointerCapture(_pointer);
        _pointer = null;
        _drag = null;
        SelectionUpdated?.Invoke(this, EventArgs.Empty);
        FocusSelection();
    }

    /// <summary>
    /// Gives the keyboard to the selected tile closest to the pointer, so Delete, Enter or the arrows act on what was just
    /// selected. Only a tile that is completely visible: focusing another one would scroll the grid.
    /// </summary>
    private void FocusSelection()
    {
        if (_panel is null || !_grid.IsLoaded) return;
        SelectorItem? best = null;
        var distance = double.MaxValue;
        foreach (var child in _panel.Children)
        {
            if (child is not SelectorItem { IsSelected: true } tile) continue;
            var bounds = tile.TransformToVisual(_grid).TransformBounds(new Rect(0, 0, tile.ActualWidth, tile.ActualHeight));
            if (bounds.Top < 0 || bounds.Bottom > _grid.ActualHeight) continue;
            var (dx, dy) = (bounds.X + bounds.Width / 2 - _last.X, bounds.Y + bounds.Height / 2 - _last.Y);
            if (dx * dx + dy * dy >= distance) continue;
            distance = dx * dx + dy * dy;
            best = tile;
        }

        best?.Focus(FocusState.Pointer);
    }

    /// <summary>
    /// The layout the panel is using, taken from the panel and one of its tiles, and how much lower the real tiles are. Null
    /// while there are no tiles to measure.
    /// </summary>
    private (TileGridLayout Layout, double Shift)? Measure()
    {
        if (_panel is not ItemsWrapGrid wrap) return null;
        foreach (var child in wrap.Children)
        {
            if (child is not SelectorItem { ActualWidth: > 0, ActualHeight: > 0 } tile) continue;
            var index = _grid.IndexFromContainer(tile);
            if (index < 0) continue;
            var margin = tile.Margin;
            var width = wrap.ItemWidth is > 0 and var w ? w : tile.ActualWidth + margin.Left + margin.Right;
            var height = wrap.ItemHeight is > 0 and var h ? h : tile.ActualHeight + margin.Top + margin.Bottom;
            var columns = Math.Max(1, (int)Math.Floor((wrap.ActualWidth + 0.01) / width));
            var header = 0.0;
            if (_grid.IsGrouping && _grid.GroupHeaderContainerFromItemContainer(tile) is FrameworkElement { ActualHeight: > 0 } title)
            {
                header = title.ActualHeight + title.Margin.Top + title.Margin.Bottom;
            }

            var layout = new TileGridLayout(_groupSizes(), columns, width, height, header, Math.Min(margin.Left, margin.Top));
            if (index >= layout.Count) return null;
            // The real position of this tile corrects any constant difference (panel margins, group padding).
            var actual = tile.TransformToVisual(wrap).TransformPoint(default).Y - margin.Top;
            _measuredWidth = wrap.ActualWidth;
            return (layout, actual - layout.PositionOf(index).Y);
        }

        return null;
    }

    private void OnRendering(object? sender, object e)
    {
        if (_drag is null) return;
        var now = (e as RenderingEventArgs)?.RenderingTime ?? TimeSpan.Zero;
        if (_scroller is { } scroller && _drag.Scroll(now, _last.Y, _grid.ActualHeight, scroller.VerticalOffset, scroller.ScrollableHeight) is { } offset)
        {
            scroller.ChangeView(null, offset, null, disableAnimation: true);
        }

        Update();
    }

    private void Update()
    {
        if (_panel is null || _drag is null) return;
        if (_panel.ActualWidth != _measuredWidth && Measure() is var (layout, shift)) _drag.Resize(layout, shift); // the window changed size
        // Recomputed every frame: the content also moves with the wheel or the scroll bar while dragging.
        var toPanel = _grid.TransformToVisual(_panel);
        var current = toPanel.TransformPoint(_last);
        var change = _drag.MoveTo(current.X, current.Y, out var rectangle);
        Draw(toPanel.Inverse, rectangle);
        if (change is null) return;
        Apply(change);
        SelectionUpdated?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Selects and deselects only what differs from what is selected now.</summary>
    private void Apply(SelectionChange? change)
    {
        if (change is null) return;
        GridSelection.FromCode = true;
        try
        {
            foreach (var r in change.Remove) _grid.DeselectRange(new ItemIndexRange(r.First, (uint)r.Length));
            foreach (var r in change.Add) _grid.SelectRange(new ItemIndexRange(r.First, (uint)r.Length));
        }
        finally
        {
            GridSelection.FromCode = false;
        }
    }

    /// <summary>Draws the part of the rectangle that is inside the grid's visible area.</summary>
    private void Draw(GeneralTransform toGrid, TileRect rect)
    {
        var a = toGrid.TransformPoint(new Point(rect.Left, rect.Top));
        var b = toGrid.TransformPoint(new Point(rect.Right, rect.Bottom));
        var left = Math.Clamp(a.X, 0, _grid.ActualWidth);
        var top = Math.Clamp(a.Y, 0, _grid.ActualHeight);
        _box.Width = Math.Clamp(b.X, 0, _grid.ActualWidth) - left;
        _box.Height = Math.Clamp(b.Y, 0, _grid.ActualHeight) - top;
        if (_box.RenderTransform is not TranslateTransform move) _box.RenderTransform = move = new TranslateTransform();
        move.X = left;
        move.Y = top;
        _box.Visibility = Visibility.Visible;
    }

    /// <summary>Selects a whole group: the photos of a day, from its header.</summary>
    public void SelectGroup(IndexRange group, MarqueeMode mode)
    {
        if (!IsActive) Select(IndexRanges.WithGroup(Ranges(_grid), group, mode));
    }

    /// <summary>These positions and no others.</summary>
    public void Select(IReadOnlyList<IndexRange> selection)
    {
        var now = Ranges(_grid);
        Apply(new SelectionChange(IndexRanges.Except(now, selection), IndexRanges.Except(selection, now)));
    }

    internal static IReadOnlyList<IndexRange> Ranges(GridView grid) =>
        IndexRanges.Normalize(grid.SelectedRanges.Select(r => new IndexRange(r.FirstIndex, (int)r.Length)));

    internal static T? Descendant<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T found) return found;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            if (Descendant<T>(VisualTreeHelper.GetChild(root, i)) is { } inside) return inside;
        }

        return null;
    }
}
