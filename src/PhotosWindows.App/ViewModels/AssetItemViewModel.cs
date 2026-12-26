using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using Windows.Storage.Streams;

namespace PhotosWindows.App.ViewModels;

/// <summary>One grid tile. The bitmap is only loaded while the tile is realised by the virtualising panel.</summary>
public sealed partial class AssetItemViewModel(AssetSummary summary) : ObservableObject
{
    private CancellationTokenSource? _loading;
    private int _decodedWidth;
    private (CachedPicture? Picture, IRandomAccessStream? Stream) _read;

    public AssetSummary Summary { get; private set; } = summary;

    public long Id => Summary.Id;

    [ObservableProperty] public partial ImageSource? Thumbnail { get; set; }
    [ObservableProperty] public partial bool IsFavorite { get; set; } = summary.IsFavorite;
    [ObservableProperty] public partial bool ThumbnailFailed { get; set; }

    public bool IsVideo => Summary.MediaType == MediaType.Video;
    public bool IsEdited => Summary.HasEdits;
    public bool IsLive => Summary.HasLiveVideo;
    public bool IsRaw => Summary.HasRawPair;
    public bool IsUnavailable => !Summary.IsAvailable;
    public bool HasBadges => IsVideo || IsEdited || IsLive || IsRaw || IsFavorite || IsUnavailable;

    /// <summary>Favourite, live photo, edited and video, as characters of the font of symbols.</summary>
    public string BadgeIcons => string.Join(' ', new[] { IsFavorite ? "\uEB52" : null, IsLive ? "\uE8B8" : null, IsEdited ? "\uE70F" : null, IsVideo ? "\uE714" : null }.OfType<string>());
    public bool HasBadgeIcons => IsFavorite || IsLive || IsEdited || IsVideo;

    public string DurationText => Summary.Duration is { } d
        ? (d.TotalHours >= 1 ? d.ToString(@"h\:mm\:ss", CultureInfo.CurrentCulture) : d.ToString(@"m\:ss", CultureInfo.CurrentCulture))
        : string.Empty;

    /// <summary>Text read by screen readers for the tile.</summary>
    public string AutomationName
    {
        get
        {
            var parts = new List<string> { IsVideo ? Loc.Get("Tile_Video") : IsLive ? Loc.Get("Tile_Live") : Loc.Get("Tile_Photo"), Summary.CaptureLocal.ToString("f", CultureInfo.CurrentCulture), Summary.FileName };
            if (DurationText.Length > 0) parts.Add(DurationText);
            if (IsRaw) parts.Add("RAW");
            if (IsFavorite) parts.Add(Loc.Get("Tile_Favorite"));
            if (IsEdited) parts.Add(Loc.Get("Tile_Edited"));
            if (IsUnavailable) parts.Add(Loc.Get("Tile_Unavailable"));
            return string.Join(", ", parts);
        }
    }

    /// <summary>The grid has a tile for this photo (on screen or just outside it).</summary>
    public bool IsRealized { get; private set; }

    /// <summary>
    /// Loads the bitmap unless it is already there. <paramref name="tilePixels"/> is the side of the square tile in
    /// physical pixels: the thumbnail is decoded no larger than what the tile shows.
    /// </summary>
    public Task LoadThumbnailAsync(ThumbnailService thumbnails, double tilePixels)
    {
        IsRealized = true;
        return Thumbnail is null && _loading is null ? LoadAsync(thumbnails, tilePixels) : Task.CompletedTask;
    }

    /// <summary>The bitmap comes from a thumbnail that is being made again (see CachedPicture.IsOutdated).</summary>
    public bool IsOutdated { get; private set; }

    /// <summary>The thumbnail, already read: the first time the tile is shown it only has to be decoded.</summary>
    public void Prepare(CachedPicture picture, IRandomAccessStream stream) => _read = (picture, stream);

    /// <summary>Loads again, keeping the current bitmap until the new one is ready.</summary>
    public Task ReloadThumbnailAsync(ThumbnailService thumbnails, double tilePixels) => LoadAsync(thumbnails, tilePixels);

    /// <summary>True when the bitmap was decoded for smaller tiles than these (the user made them bigger).</summary>
    public bool IsTooSmallFor(double tilePixels) =>
        Thumbnail is not null && _decodedWidth > 0 && DecodeWidth(Summary, tilePixels) is var needed && (needed == 0 || needed > _decodedWidth * 1.15);

    private async Task LoadAsync(ThumbnailService thumbnails, double tilePixels)
    {
        _loading?.Cancel();
        var cts = _loading = new CancellationTokenSource();
        var summary = Summary;
        var width = DecodeWidth(summary, tilePixels);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                // The lookup and the read happen on the thread pool; the UI thread only creates the bitmap.
                var (picture, stream) = _read;
                _read = default;
                if (stream is null) (picture, stream) = await ImageLoader.ReadAsync(() => thumbnails.TryGetCached(summary, ThumbnailSize.Small), cts.Token);
                if (stream is null)
                {
                    picture = await thumbnails.GetOrCreateAsync(summary.Id, ThumbnailSize.Small, cts.Token);
                    if (picture is null)
                    {
                        ThumbnailFailed = Thumbnail is null;
                        return;
                    }

                    (picture, stream) = await ImageLoader.ReadAsync(() => picture, cts.Token);
                    if (stream is null) return;
                }

                using (stream)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var bitmap = await ImageLoader.DecodeAsync(stream, width);
                        cts.Token.ThrowIfCancellationRequested();
                        _decodedWidth = width;
                        ThumbnailFailed = false;
                        IsOutdated = picture is { IsOutdated: true };
                        Thumbnail = bitmap;
                        return;
                    }
                    catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
                    {
                        // Damaged in the cache (it left the tile empty for good): make the thumbnail again.
                        await thumbnails.DiscardAsync(summary.Uid, ThumbnailSize.Small);
                    }
                }
            }

            ThumbnailFailed = Thumbnail is null;
        }
        catch (OperationCanceledException)
        {
            // Tile was recycled while loading.
        }
        finally
        {
            if (_loading == cts) _loading = null;
        }
    }

    /// <summary>
    /// Width to decode so that the short side covers the tile, or 0 for the thumbnail's own size (360 px on its long
    /// side). At 100 % scale a 180 px tile needs less than half the memory of the whole thumbnail, and hundreds are alive.
    /// </summary>
    internal static int DecodeWidth(AssetSummary summary, double tilePixels)
    {
        if (summary.HasEdits || summary.DisplayWidth <= 0 || summary.DisplayHeight <= 0 || !(tilePixels > 0)) return 0; // an edit may crop it
        var aspect = summary.DisplayWidth / (double)summary.DisplayHeight;
        var full = aspect >= 1 ? (int)ThumbnailSize.Small : (int)ThumbnailSize.Small * aspect;
        var needed = aspect >= 1 ? tilePixels * aspect : tilePixels;
        return needed >= full * 0.9 ? 0 : (int)Math.Ceiling(needed);
    }

    /// <summary>
    /// Takes the photo's new data after a change in the library. True when its picture changed (an edit was saved) and
    /// the thumbnail has to be loaded again.
    /// </summary>
    public bool Update(AssetSummary summary)
    {
        var old = Summary;
        if (old == summary) return false;
        Summary = summary;
        IsFavorite = summary.IsFavorite;
        if (old with { ThumbnailState = summary.ThumbnailState } != summary) OnPropertyChanged((string?)null); // badges and names
        return old.EditVersion != summary.EditVersion;
    }

    /// <summary>The tile left the screen: its bitmap is released.</summary>
    public void Recycle()
    {
        IsRealized = false;
        Unload();
    }

    public void Unload()
    {
        _loading?.Cancel();
        _loading = null;
        Thumbnail = null;
    }
}

/// <summary>
/// The photos of a day. The tile of each one is made the first time it is asked for: the grid only asks for those on screen
/// and near it, and making the 50,000 of a library each time it was shown was a third of the work of the garbage collector.
/// </summary>
public sealed partial class AssetGroup : ObservableCollection<object>
{
    /// <param name="title">What its header says.</param>
    /// <param name="rows">Where its photos are, among those of the whole grid.</param>
    /// <param name="first">The first of its photos.</param>
    /// <param name="count">How many it has.</param>
    public AssetGroup(string title, IReadOnlyList<AssetSummary> rows, int first, int count)
    {
        Title = title;
        if (Items is List<object> slots) slots.EnsureCapacity(count);
        for (var i = first; i < first + count; i++) Items.Add(rows[i]); // nobody listens yet
    }

    public string Title { get; }

    /// <summary>The tile of a photo.</summary>
    public AssetItemViewModel Tile(int index)
    {
        if (Items[index] is AssetItemViewModel made) return made;
        var tile = new AssetItemViewModel((AssetSummary)Items[index]);
        Items[index] = tile; // without a notice: for the grid nothing changes
        return tile;
    }

    /// <summary>The tile of a photo if the grid has asked for it.</summary>
    public AssetItemViewModel? MadeTile(int index) => Items[index] as AssetItemViewModel;

    public AssetSummary Photo(int index) => Items[index] is AssetItemViewModel tile ? tile.Summary : (AssetSummary)Items[index];

    public IEnumerable<AssetSummary> Photos => Enumerable.Range(0, Count).Select(Photo);

    /// <summary>All the tiles made, also those of the photos that come later: for a grid that reads this collection itself.</summary>
    public AssetGroup WithTiles()
    {
        _onlyTiles = true;
        for (var i = 0; i < Count; i++) Tile(i);
        return this;
    }

    private bool _onlyTiles;

    /// <summary>The photo has new data. True when its tile is on screen and the picture has changed.</summary>
    public bool Update(int index, AssetSummary photo)
    {
        if (MadeTile(index) is { } tile) return tile.Update(photo) && tile.IsRealized;
        Items[index] = photo;
        return false;
    }

    public string CountText => Loc.Format("Group_Count", Count);

    /// <summary>What a screen reader says for the header, which selects these photos.</summary>
    public string AccessibleName => (Title.Length == 0 ? string.Empty : Title + ", ") + Loc.Count("Keywords_Photos", Count);

    protected override void InsertItem(int index, object item)
    {
        if (item is not (AssetSummary or AssetItemViewModel)) throw new ArgumentException("Only photos and their tiles.", nameof(item));
        base.InsertItem(index, _onlyTiles && item is AssetSummary photo ? new AssetItemViewModel(photo) : item);
    }

    protected override void OnCollectionChanged(System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        base.OnCollectionChanged(e);
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(CountText)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(AccessibleName)));
    }
}
