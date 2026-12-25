using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Data;
using PhotosWindows.Domain;
using Windows.System;
using Windows.UI.Core;

namespace PhotosWindows.App.ViewModels;

/// <summary>
/// The selection of a grid, answered to WinUI as runs of positions. Without this WinUI keeps a list of the selected items:
/// clearing a selection of 50,000 photos took 12 s, because it takes them out of that list one by one.
/// The grid's SelectedRanges and SelectionChanged work as always; its SelectedItems stays empty.
/// </summary>
internal sealed class GridSelection(Func<int> count)
{
    private readonly RangeSelection _ranges = new();

    /// <summary>True while the app itself selects through the grid, not the user with the keyboard or a click. Only the UI thread selects.</summary>
    public static bool FromCode { get; set; }

    public bool Contains(int index) => _ranges.Contains(index);

    /// <summary>
    /// With Shift, WinUI only says what the selection must have from the photo where it began to the last one, never what is
    /// left over: Shift+End and then Shift+Home left everything selected. Shift alone means that run and nothing else.
    /// </summary>
    public void Select(ItemIndexRange range)
    {
        if (!FromCode && IsDown(VirtualKey.Shift) && !IsDown(VirtualKey.Control)) _ranges.SelectOnly(Clip(range));
        else _ranges.Select(Clip(range));
    }

    public void Deselect(ItemIndexRange range) => _ranges.Deselect(Clip(range));

    public IReadOnlyList<ItemIndexRange> ToGrid() => _ranges.Ranges.Select(r => new ItemIndexRange(r.First, (uint)r.Length)).ToList();

    /// <summary>Before the grid is told: it asks at once whether the items at the new positions are selected.</summary>
    public void Inserted(int index, int items) => _ranges.Inserted(index, items);

    /// <inheritdoc cref="Inserted"/>
    public void Removed(int index, int items) => _ranges.Removed(index, items);

    public void Clear() => _ranges.Clear();

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    private IndexRange Clip(ItemIndexRange range)
    {
        var total = count();
        var first = Math.Clamp(range.FirstIndex, 0, total);
        return new IndexRange(first, (int)Math.Min(range.Length, (uint)(total - first)));
    }
}

/// <summary>
/// A list for a grid that keeps its own selection. Not for a grid whose tiles can be dragged to another place: with two of them
/// selected, WinUI would move only one.
/// </summary>
public sealed partial class SelectableCollection<T> : BulkObservableCollection<T>, ISelectionInfo
{
    private readonly GridSelection _selection;

    public SelectableCollection() => _selection = new GridSelection(() => Count);

    public void SelectRange(ItemIndexRange itemIndexRange) => _selection.Select(itemIndexRange);

    public void DeselectRange(ItemIndexRange itemIndexRange) => _selection.Deselect(itemIndexRange);

    public bool IsSelected(int index) => _selection.Contains(index);

    public IReadOnlyList<ItemIndexRange> GetSelectedRanges() => _selection.ToGrid();

    protected override void InsertItem(int index, T item)
    {
        _selection.Inserted(index, 1);
        base.InsertItem(index, item);
    }

    protected override void RemoveItem(int index)
    {
        _selection.Removed(index, 1);
        base.RemoveItem(index);
    }

    protected override void ClearItems()
    {
        _selection.Clear();
        base.ClearItems();
    }

    public override void ReplaceAll(IEnumerable<T> items)
    {
        _selection.Clear();
        base.ReplaceAll(items);
    }
}
