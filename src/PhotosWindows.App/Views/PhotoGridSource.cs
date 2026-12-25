using System.Collections;
using System.Collections.Specialized;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Data;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Domain;
using Windows.Foundation;
using Windows.Foundation.Collections;

namespace PhotosWindows.App.Views;

/// <summary>
/// The groups of photos as the grid reads them, instead of a CollectionViewSource. It exists for the selection: WinUI kept it
/// as a list of photos, and with 50,000 of them in 4,381 days choosing all froze the window for 18 s (it finds each photo by
/// going through the days) and clearing it for 12 to 30 s (it takes them out one by one). Here a selection is a few runs of
/// positions (<see cref="GridSelection"/>) and a photo is found directly.
/// </summary>
internal sealed partial class PhotoGridSource : ICollectionView, ISelectionInfo
{
    private readonly BulkObservableCollection<AssetGroup> _groups;
    private readonly GroupVector _groupVector = new();
    private readonly GridSelection _selection;
    private readonly List<Group> _shown = [];
    private int[] _starts = [0]; // first position of each group, and the total at the end

    public PhotoGridSource(BulkObservableCollection<AssetGroup> groups)
    {
        _groups = groups;
        _selection = new GridSelection(() => Count);
        _groups.CollectionChanged += OnGroupsChanged;
        Reset();
    }

    public int Count => _starts[^1];

    private AssetItemViewModel PhotoAt(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Count);
        var group = GroupAt(index);
        return _shown[group].Photos.Tile(index - _starts[group]);
    }

    /// <summary>The group of a position, by halves. Empty groups start where the next one does: the last of them is the one with photos.</summary>
    private int GroupAt(int index)
    {
        var (low, high) = (0, _shown.Count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (_starts[middle] <= index) low = middle;
            else high = middle - 1;
        }

        return low;
    }

    private int Find(object? item)
    {
        if (item is not AssetItemViewModel photo) return -1;
        for (var g = 0; g < _shown.Count; g++)
        {
            if (_shown[g].IndexOf(photo) is >= 0 and var i) return _starts[g] + i;
        }

        return -1;
    }

    private void Measure()
    {
        if (_starts.Length != _shown.Count + 1) _starts = new int[_shown.Count + 1];
        for (var g = 0; g < _shown.Count; g++) _starts[g + 1] = _starts[g] + _shown[g].Count;
    }

    // ---------------- Changes ----------------
    // Told so that after each notice the days, their photos and the total agree: a day comes empty and then gets its photos one
    // by one, and goes the other way round. A day of three that came all at once closed the app (E_UNEXPECTED).

    private void OnGroupsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { Count: 1 }:
                InsertGroup(e.NewStartingIndex, (AssetGroup)e.NewItems[0]!);
                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems is { Count: 1 }:
                RemoveGroup(e.OldStartingIndex);
                break;
            default:
                Reset();
                _selection.Clear();
                _groupVector.Raise(CollectionChange.Reset, 0);
                VectorChanged?.Invoke(this, new VectorChange(CollectionChange.Reset, 0));
                break;
        }
    }

    private void Reset()
    {
        foreach (var group in _shown) group.Photos.CollectionChanged -= OnPhotosChanged;
        _shown.Clear();
        _groupVector.Clear();
        foreach (var photos in _groups) Watch(_shown.Count, photos);
        Measure();
    }

    private Group Watch(int at, AssetGroup photos)
    {
        var group = new Group(photos);
        photos.CollectionChanged += OnPhotosChanged;
        _shown.Insert(at, group);
        _groupVector.Insert(at, group);
        return group;
    }

    private void InsertGroup(int at, AssetGroup photos)
    {
        var group = Watch(at, photos);
        group.Told = 0;
        Measure();
        _groupVector.Raise(CollectionChange.ItemInserted, at);
        for (var i = 0; i < photos.Count; i++) Tell(at, CollectionChange.ItemInserted, i);
    }

    private void RemoveGroup(int at)
    {
        var photos = _shown[at].Photos;
        photos.CollectionChanged -= OnPhotosChanged;
        for (var i = photos.Count - 1; i >= 0; i--) Tell(at, CollectionChange.ItemRemoved, i);
        _shown.RemoveAt(at);
        _groupVector.RemoveAt(at);
        Measure();
        _groupVector.Raise(CollectionChange.ItemRemoved, at);
    }

    /// <summary>One photo more or less in a day: in its place in the day and in the whole grid.</summary>
    private void Tell(int group, CollectionChange change, int photo)
    {
        var by = change == CollectionChange.ItemInserted ? 1 : -1;
        _shown[group].Told += by;
        for (var g = group + 1; g < _starts.Length; g++) _starts[g] += by;
        var index = _starts[group] + photo;
        if (by > 0) _selection.Inserted(index, 1);
        else _selection.Removed(index, 1);
        _shown[group].Raise(change, photo);
        VectorChanged?.Invoke(this, new VectorChange(change, (uint)index));
    }

    private void OnPhotosChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        var g = _shown.FindIndex(s => ReferenceEquals(s.Photos, sender));
        if (g < 0) return;
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems is { Count: 1 }:
                Tell(g, CollectionChange.ItemInserted, e.NewStartingIndex);
                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems is { Count: 1 }:
                Tell(g, CollectionChange.ItemRemoved, e.OldStartingIndex);
                break;
            default:
                throw new NotSupportedException("The photos of a group change one at a time.");
        }
    }

    // ---------------- Selection, asked and told by the grid ----------------

    public void SelectRange(ItemIndexRange itemIndexRange) => _selection.Select(itemIndexRange);

    public void DeselectRange(ItemIndexRange itemIndexRange) => _selection.Deselect(itemIndexRange);

    public bool IsSelected(int index) => _selection.Contains(index);

    public IReadOnlyList<ItemIndexRange> GetSelectedRanges() => _selection.ToGrid();

    // ---------------- ICollectionView ----------------

    public event VectorChangedEventHandler<object>? VectorChanged;
    public event EventHandler<object>? CurrentChanged { add { } remove { } }
    public event CurrentChangingEventHandler? CurrentChanging { add { } remove { } }

    public IObservableVector<object> CollectionGroups => _groupVector;
    public object? CurrentItem => null;
    public int CurrentPosition => -1;
    public bool HasMoreItems => false;
    public bool IsCurrentAfterLast => false;
    public bool IsCurrentBeforeFirst => true;
    public IAsyncOperation<LoadMoreItemsResult> LoadMoreItemsAsync(uint count) => AsyncInfo.Run(_ => Task.FromResult(new LoadMoreItemsResult()));
    public bool MoveCurrentTo(object item) => false;
    public bool MoveCurrentToFirst() => false;
    public bool MoveCurrentToLast() => false;
    public bool MoveCurrentToNext() => false;
    public bool MoveCurrentToPosition(int index) => false;
    public bool MoveCurrentToPrevious() => false;

    // ---------------- IList<object>, read only ----------------

    public object this[int index]
    {
        get => PhotoAt(index);
        set => throw new NotSupportedException();
    }

    public bool IsReadOnly => true;
    public int IndexOf(object item) => Find(item);
    public bool Contains(object item) => Find(item) >= 0;

    public void CopyTo(object[] array, int arrayIndex)
    {
        foreach (var item in this) array[arrayIndex++] = item;
    }

    public IEnumerator<object> GetEnumerator()
    {
        for (var i = 0; i < Count; i++) yield return PhotoAt(i);
    }

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    public void Add(object item) => throw new NotSupportedException();
    public void Insert(int index, object item) => throw new NotSupportedException();
    public bool Remove(object item) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();

    private sealed partial class VectorChange(CollectionChange change, uint index) : IVectorChangedEventArgs
    {
        public CollectionChange CollectionChange => change;
        public uint Index => index;
    }

    private abstract class Vector : IObservableVector<object>
    {
        public event VectorChangedEventHandler<object>? VectorChanged;
        public abstract int Count { get; }
        public abstract object this[int index] { get; set; }
        public bool IsReadOnly => true;
        public void Raise(CollectionChange change, int index) => VectorChanged?.Invoke(this, new VectorChange(change, (uint)index));
        public abstract int IndexOf(object item);
        public bool Contains(object item) => IndexOf(item) >= 0;
        public void CopyTo(object[] array, int arrayIndex)
        {
            foreach (var item in this) array[arrayIndex++] = item;
        }

        public IEnumerator<object> GetEnumerator()
        {
            for (var i = 0; i < Count; i++) yield return this[i];
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        void ICollection<object>.Add(object item) => throw new NotSupportedException();
        void IList<object>.Insert(int index, object item) => throw new NotSupportedException();
        bool ICollection<object>.Remove(object item) => throw new NotSupportedException();
        void IList<object>.RemoveAt(int index) => throw new NotSupportedException();
        void ICollection<object>.Clear() => throw new NotSupportedException();
    }

    private sealed partial class GroupVector : Vector
    {
        private readonly List<Group> _items = [];
        public override int Count => _items.Count;
        public override object this[int index] { get => _items[index]; set => throw new NotSupportedException(); }
        public override int IndexOf(object item) => item is Group g ? _items.IndexOf(g) : -1;
        public void Insert(int at, Group group) => _items.Insert(at, group);
        public void RemoveAt(int at) => _items.RemoveAt(at);
        public void Clear() => _items.Clear();
    }

    private sealed partial class Group(AssetGroup photos) : Vector, ICollectionViewGroup
    {
        public AssetGroup Photos => photos;

        /// <summary>How many of its photos the grid knows: fewer than there are while the day comes or goes.</summary>
        public int Told { get; set; } = photos.Count;

        object ICollectionViewGroup.Group => photos;
        public IObservableVector<object> GroupItems => this;
        public override int Count => Told;
        public override object this[int index] { get => photos.Tile(index); set => throw new NotSupportedException(); }
        public override int IndexOf(object item) => item is AssetItemViewModel i && photos.IndexOf(i) is var at && at < Told ? at : -1;
    }
}
