using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Editing;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Organization;
using PhotosWindows.Application.Search;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;

namespace PhotosWindows.App.ViewModels;

/// <summary>
/// Grid of assets for every library section (all photos, videos, favourites, albums, smart albums, search,
/// hidden, recently deleted). Loads lightweight rows only; bitmaps are loaded per visible tile.
/// </summary>
public sealed partial class LibraryViewModel : ObservableObject, IDisposable
{
    private readonly IAssetRepository _assets;
    private readonly OrganizationService _organization;
    private readonly ThumbnailService _thumbnails;
    private readonly NavigationService _navigation;
    private readonly SelectionActions _actions;
    private readonly ImportCoordinator _import;
    private readonly EditingService _editing;
    private readonly ISettingsStore _settings;
    private readonly UiThread _ui;
    private readonly PeopleCoordinator _people;
    private readonly FirstPhotos _firstPhotos;
    private readonly Microsoft.Extensions.Logging.ILogger<LibraryViewModel> _logger;
    private Person? _person;
    private readonly RecentGrids _recent;
    private readonly CatalogActivity _changes;

    /// <summary>What the grid shows, to compare a new query with it off the UI thread. Null when the grid was changed by hand.</summary>
    private GridContents? _shown = GridContents.Empty;

    /// <summary>The query, the grouping and the state of the catalog that gave what is shown.</summary>
    private (AssetQuery Query, GroupingMode Mode, Task Change)? _shownFor;
    private CancellationTokenSource? _loadCts;
    private LibraryNavigation _target = LibraryNavigation.AllPhotos;
    private Album? _album;
    private bool _refreshQueued;

    public LibraryViewModel(IAssetRepository assets, OrganizationService organization, ThumbnailService thumbnails,
        NavigationService navigation, SelectionActions actions, ImportCoordinator import, EditingService editing, ISettingsStore settings, UiThread ui, PeopleCoordinator people, FirstPhotos firstPhotos, RecentGrids recent, CatalogActivity changes,
        Microsoft.Extensions.Logging.ILogger<LibraryViewModel> logger)
    {
        _logger = logger;
        _firstPhotos = firstPhotos;
        _recent = recent;
        _changes = changes;
        _people = people;
        _assets = assets;
        _organization = organization;
        _thumbnails = thumbnails;
        _navigation = navigation;
        _actions = actions;
        _import = import;
        _editing = editing;
        _settings = settings;
        _ui = ui;
        _savedItemSize = settings.Load().GridItemSize;
        ItemSize = _savedItemSize;
        _organization.LibraryContentChanged += OnContentChanged;
        _import.ImportFinished += OnContentChanged;
        _import.LibraryGrew += OnLibraryGrew;
        _editing.RecipeSaved += OnRecipeSaved;
        _thumbnails.ThumbnailReady += OnThumbnailReady;
    }

    public BulkObservableCollection<AssetGroup> Groups { get; } = [];

    /// <summary>The years and months beside the grid.</summary>
    public DateBar Dates { get; } = new();

    /// <summary>Where each year and month of the grid starts; none when it is not sorted by date or is quick to scroll.</summary>
    public IReadOnlyList<YearMark> Years => _shown?.Years ?? [];

    /// <summary>Photos selected in the grid, in the order they are shown. Listed only when a command needs them.</summary>
    public IReadOnlyList<long> SelectedIds => _selectedIds ??= ListSelection();

    private IReadOnlyList<long>? _selectedIds = [];
    private Func<IReadOnlyList<IndexRange>>? _selection;

    private List<long> ListSelection()
    {
        var all = IdsFrom(0);
        var ids = new List<long>();
        foreach (var range in _selection?.Invoke() ?? [])
        {
            for (var i = range.First; i < Math.Min(range.End, all.Count); i++) ids.Add(all[i]);
        }

        return ids;
    }

    /// <summary>Ids of the photos shown, from the given position on.</summary>
    public IReadOnlyList<long> IdsFrom(int index) => Photos.Skip(index).Select(p => p.Id).ToList();

    private IEnumerable<AssetSummary> Photos => _shown?.Rows ?? Groups.SelectMany(g => g.Photos);

    /// <summary>Where the given photos are in the grid.</summary>
    public IReadOnlyList<IndexRange> RangesOf(IReadOnlySet<long> ids)
    {
        var ranges = new List<IndexRange>();
        var index = 0;
        foreach (var photo in Photos)
        {
            if (ids.Contains(photo.Id))
            {
                if (ranges.Count > 0 && ranges[^1].End == index) ranges[^1] = new IndexRange(ranges[^1].First, ranges[^1].Length + 1);
                else ranges.Add(new IndexRange(index, 1));
            }

            index++;
        }

        return ranges;
    }

    /// <summary>The grid is about to change: the number of groups it will have when everything is replaced, null when a few photos come or go.</summary>
    public event EventHandler<int?>? GridChanging;

    /// <summary>The change announced by <see cref="GridChanging"/> is done: true when everything was replaced.</summary>
    public event EventHandler<bool>? GridChanged;

    [ObservableProperty] public partial string Title { get; set; } = string.Empty;
    [ObservableProperty] public partial string Subtitle { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool IsEmpty { get; set; }
    [ObservableProperty] public partial string EmptyTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string EmptyMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasSelection { get; set; }
    [ObservableProperty] public partial string SelectionText { get; set; } = string.Empty;
    [ObservableProperty] public partial double ItemSize { get; set; }
    [ObservableProperty] public partial int GroupingIndex { get; set; }
    [ObservableProperty] public partial int MediaFilterIndex { get; set; }
    [ObservableProperty] public partial bool? FavoritesOnly { get; set; } = false;
    [ObservableProperty] public partial bool CanGroup { get; set; } = true;
    [ObservableProperty] public partial bool IsTrash { get; set; }
    [ObservableProperty] public partial bool IsHiddenScope { get; set; }
    [ObservableProperty] public partial bool IsManualAlbum { get; set; }
    [ObservableProperty] public partial bool IsSmartAlbum { get; set; }
    [ObservableProperty] public partial bool IsNormalScope { get; set; } = true;
    [ObservableProperty] public partial bool ShowImportHint { get; set; }

    /// <summary>A person's photos (People): person commands are shown.</summary>
    [ObservableProperty] public partial bool IsPerson { get; set; }

    /// <summary>People is on and working: photos can be excluded from it.</summary>
    [ObservableProperty] public partial bool PeopleAvailable { get; set; }

    /// <summary>Physical pixels per logical one on the window's display, set by the page.</summary>
    public double DisplayScale { get; set; } = 1;

    private double TilePixels => ItemSize * DisplayScale;

    /// <summary>The page is laid out. Its photos come after: both at once stopped the window for more than 50 ms.</summary>
    public Task FirstLayout { get; set; } = Task.CompletedTask;

    private int _savedItemSize;
    private CancellationTokenSource? _resizing;

    /// <summary>
    /// The slider reports every step while it is dragged. Saving the settings file and decoding the visible thumbnails
    /// again (only those made for smaller tiles) wait until it stops.
    /// </summary>
    partial void OnItemSizeChanged(double value)
    {
        _resizing?.Cancel();
        if ((int)value == _savedItemSize) return;
        SettleAsync((_resizing = new CancellationTokenSource()).Token).OrTellUser();
    }

    private async Task SettleAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(250, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        SaveItemSize();
        foreach (var item in _realized.Values)
        {
            if (item.IsTooSmallFor(TilePixels)) item.ReloadThumbnailAsync(_thumbnails, TilePixels).Forget();
        }
    }

    private void SaveItemSize()
    {
        if ((int)ItemSize == _savedItemSize) return;
        _savedItemSize = (int)ItemSize;
        _settings.Update(s => s with { GridItemSize = _savedItemSize });
    }

    partial void OnGroupingIndexChanged(int value) => ReloadUnlessLoading();

    partial void OnMediaFilterIndexChanged(int value) => ReloadUnlessLoading();

    partial void OnFavoritesOnlyChanged(bool? value) => ReloadUnlessLoading();

    /// <summary>
    /// The view options change in LoadAsync too, which reloads once at its end: reloading on each of them as well ran
    /// the query and the grouping two or three times per visit.
    /// </summary>
    private void ReloadUnlessLoading()
    {
        if (!_settingUp) ReloadAsync().OrTellUser();
    }

    private bool _settingUp;

    /// <summary>The filter, favourites and grouping chosen in this view, kept so going back restores them.</summary>
    public LibraryViewState ViewState => new(GroupingIndex, MediaFilterIndex, FavoritesOnly);

    public async Task LoadAsync(LibraryNavigation target, LibraryViewState? restore = null)
    {
        _settingUp = true;
        try
        {
            _target = target;
            IsTrash = target.Scope == LibraryScope.RecentlyDeleted;
            IsHiddenScope = target.Scope == LibraryScope.Hidden;
            _album = target.AlbumId is { } id ? await _organization.GetAlbumAsync(id, CancellationToken.None) : null;
            _person = target.PersonId is { } pid ? await _people.People.GetPersonAsync(pid, CancellationToken.None) : null;
            IsPerson = _person is not null;
            IsManualAlbum = _album?.Kind == AlbumKind.Manual;
            IsSmartAlbum = _album?.Kind == AlbumKind.Smart;
            IsNormalScope = !IsTrash && !IsHiddenScope;
            // Days, months and years only make sense when the photos come in the order they were taken.
            CanGroup = target.IsByDate(_album, _settings.Load().DefaultSort);
            GroupingIndex = CanGroup ? (int)GroupingMode.Days : (int)GroupingMode.None;
            if (restore is { } state)
            {
                if (CanGroup) GroupingIndex = state.GroupingIndex;
                MediaFilterIndex = state.MediaFilterIndex;
                FavoritesOnly = state.FavoritesOnly;
            }
        }
        finally
        {
            _settingUp = false; // also when the album could not be read: the filters no longer did anything
        }

        Title = _target.Title
            ?? _album?.Name
            ?? (_person is not null ? PeopleCoordinator.DisplayName(_person) : null)
            ?? target.Keyword
            ?? target.Camera
            ?? (target.SearchText is { } q ? Loc.Format("Search_Title", q) : Loc.Get("Scope_" + target.Scope));
        LookForPeopleAsync().OrTellUser(); // only for one of the commands of the menu: the photos do not wait
        await ReloadAsync();
    }

    private async Task LookForPeopleAsync() => PeopleAvailable = await _people.IsAvailableAsync();

    private AssetQuery BuildQuery() => _target.Query(_album, MediaFilterIndex switch { 1 => MediaType.Photo, 2 => MediaType.Video, _ => null }, FavoritesOnly == true, _settings.Load().DefaultSort);

    /// <summary>The tile of an asset in the current grid, if it is shown.</summary>
    public AssetItemViewModel? Find(long assetId)
    {
        if (_realized.TryGetValue(assetId, out var tile)) return tile;
        if (_places is null)
        {
            _places = [];
            foreach (var group in Groups)
            {
                for (var i = 0; i < group.Count; i++) _places[group.Photo(i).Id] = (group, i);
            }
        }

        return _places.TryGetValue(assetId, out var place) ? place.Group.Tile(place.Index) : null;
    }

    /// <summary>Where each photo is. Only made when one that has no tile is looked for, and forgotten when the grid changes.</summary>
    private Dictionary<long, (AssetGroup Group, int Index)>? _places;

    public async Task ReloadAsync()
    {
        _loadCts?.Cancel();
        if (_disposed) return; // the page was left while its options were still loading
        var cts = _loadCts = new CancellationTokenSource();
        IsLoading = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var query = BuildQuery();
            var mode = CanGroup ? (GroupingMode)GroupingIndex : GroupingMode.None;
            var queryMs = 0L;
            KeepShown(); // the same photos may be what is asked for, grouped in another way
            var change = _changes.NextChange; // before reading: a change while it reads leaves this out of date
            PreparedGrid grid;
            if (_firstPhotos.Take(query, mode) is { } first)
            {
                (grid, change) = first;
            }
            else
            {
                var known = _recent.Find(query);
                if (known is not null) change = known.Change;
                var found = known?.Contents.Rows ?? await _assets.QueryAsync(query, cts.Token);
                if (cts.IsCancellationRequested) return;
                queryMs = sw.ElapsedMilliseconds;
                var shown = _shown ?? new GridContents(Photos.ToList(), Groups.Select(g => new GridGroupShape(g.Title, g.Photos.Select(p => p.Id).ToList())).ToList(), []);
                grid = await Task.Run(() => known?.Mode == mode && shown.Groups.Count == 0
                    ? PreparedGrid.Make(known.Contents)
                    : PreparedGrid.Make(shown, found, mode, CanGroup, CultureInfo.CurrentCulture, cts.Token), cts.Token);
                await FirstLayout.WaitAsync(cts.Token);
                if (cts.IsCancellationRequested) return;
            }

            var next = grid.Update;
            var rows = next.Contents.Rows;
            var groupMs = sw.ElapsedMilliseconds;

            GridChanging?.Invoke(this, next.Changes is null ? grid.Groups.Count : null);
            _shown = null; // if a change fails half way, the next comparison looks at the grid itself
            _places = null;
            if (next.Changes is null) ReplaceGrid(grid.Groups);
            else UpdateGrid(next, next.Changes);
            _shown = next.Contents;
            _shownFor = (query, mode, change);
            StartupClock.Mark("grid");
            GridChanged?.Invoke(this, next.Changes is null);

            Microsoft.Extensions.Logging.LoggerExtensions.LogInformation(_logger, "Library reload: {Count} items in {Groups} groups ({Changes}); query {Query} ms, grouping {Grouping} ms, UI update {Ui} ms",
                rows.Count, Groups.Count, next.Changes is null ? "replaced" : $"{next.Changes.Count} changes", queryMs, groupMs - queryMs, sw.ElapsedMilliseconds - groupMs);

            var (photos, videos) = (next.Photos, rows.Count - next.Photos);
            Subtitle = Loc.Format("Library_Counts",
                Loc.Format(photos == 1 ? "Library_PhotoOne" : "Library_PhotoMany", photos),
                Loc.Format(videos == 1 ? "Library_VideoOne" : "Library_VideoMany", videos));
            IsEmpty = rows.Count == 0;
            (EmptyTitle, EmptyMessage) = EmptyTexts();
            ShowImportHint = IsEmpty && _target is { Scope: LibraryScope.All, SearchText: null, Keyword: null, Camera: null, PersonId: null, Ids: null } && MediaFilterIndex == 0 && FavoritesOnly != true;
        }
        catch (OperationCanceledException)
        {
            // A newer load replaced this one.
        }
        finally
        {
            if (_loadCts == cts) IsLoading = false;
        }
    }

    /// <summary>For the next grid that asks for the same photos.</summary>
    private void KeepShown()
    {
        if (_shown is not null && _shownFor is { } from) _recent.Keep(new RecentGrids.Grid(from.Query, from.Mode, _shown, from.Change));
    }

    private void ReplaceGrid(List<AssetGroup> groups)
    {
        foreach (var item in _realized.Values) item.Unload();
        _realized.Clear();
        Groups.ReplaceAll(groups); // one Reset instead of one change per group
    }

    /// <summary>The tiles with a picture: the ones on screen and just outside it.</summary>
    private readonly Dictionary<long, AssetItemViewModel> _realized = [];

    /// <summary>
    /// Applies a few changes to the grid on screen: the position, the selection and the thumbnails already loaded stay.
    /// </summary>
    private void UpdateGrid(GridUpdate next, IReadOnlyList<GridChange> changes)
    {
        var target = next.Contents.Groups;
        void Forget(AssetGroup group, int index)
        {
            if (group.MadeTile(index) is { } tile) RecycleTile(tile);
        }

        foreach (var change in changes)
        {
            switch (change.Kind)
            {
                case GridChangeKind.RemoveGroup:
                    for (var i = 0; i < Groups[change.Group].Count; i++) Forget(Groups[change.Group], i);
                    Groups.RemoveAt(change.Group);
                    break;
                case GridChangeKind.RemoveItem:
                    Forget(Groups[change.Group], change.Item);
                    Groups[change.Group].RemoveAt(change.Item);
                    break;
                case GridChangeKind.InsertGroup:
                    var photos = target[change.Group].Ids.Select(id => next.Changed[id]).ToList();
                    Groups.Insert(change.Group, new AssetGroup(target[change.Group].Title, photos, 0, photos.Count));
                    break;
                case GridChangeKind.InsertItem:
                    Groups[change.Group].Insert(change.Item, next.Changed[target[change.Group].Ids[change.Item]]);
                    break;
            }
        }

        if (next.Changed.Count == 0) return;
        var at = 0;
        foreach (var group in Groups)
        {
            for (var i = 0; i < group.Count; i++, at++)
            {
                if (group.Update(i, next.Contents.Rows[at])) group.Tile(i).ReloadThumbnailAsync(_thumbnails, TilePixels).Forget();
            }
        }
    }

    private (string, string) EmptyTexts()
    {
        if (_target.SearchText is not null || _target.Keyword is not null || _target.Camera is not null) return (Loc.Get("Empty_SearchTitle"), Loc.Get("Empty_SearchMessage"));
        if (IsSmartAlbum) return (Loc.Get("Empty_SmartTitle"), Loc.Get("Empty_SmartMessage"));
        if (IsManualAlbum) return (Loc.Get("Empty_AlbumTitle"), Loc.Get("Empty_AlbumMessage"));
        if (_target.PersonId is not null) return (Loc.Get("Empty_PersonTitle"), Loc.Get("Empty_PersonMessage"));
        return _target.Scope switch
        {
            LibraryScope.RecentlyDeleted => (Loc.Get("Empty_TrashTitle"), Loc.Get("Empty_TrashMessage")),
            LibraryScope.Hidden => (Loc.Get("Empty_HiddenTitle"), Loc.Get("Empty_HiddenMessage")),
            LibraryScope.Favorites => (Loc.Get("Empty_FavoritesTitle"), Loc.Get("Empty_FavoritesMessage")),
            _ => (Loc.Get("Empty_LibraryTitle"), Loc.Get("Empty_LibraryMessage")),
        };
    }

    public Task LoadTileAsync(AssetItemViewModel item)
    {
        _realized[item.Id] = item;
        var loading = item.LoadThumbnailAsync(_thumbnails, TilePixels);
        return StartupClock.IsRunning ? EndOfStartAsync(loading) : loading;
    }

    private async Task EndOfStartAsync(Task firstPhoto)
    {
        await firstPhoto;
        StartupClock.End("first photo", _logger);
    }

    /// <summary>The tile left the screen.</summary>
    public void RecycleTile(AssetItemViewModel item)
    {
        item.Recycle();
        if (_realized.TryGetValue(item.Id, out var shown) && shown == item) _realized.Remove(item.Id); // not the new tile of the same photo
    }

    /// <summary>The selection changed: how many photos it has, and how to read which ones if a command needs them.</summary>
    public void UpdateSelection(int count, Func<IReadOnlyList<IndexRange>> selection)
    {
        _selection = selection;
        _selectedIds = count == 0 ? [] : null;
        HasSelection = count > 0;
        SelectionText = count == 0 ? string.Empty : Loc.Format("Selection_Count", count);
    }

    public void Open(AssetItemViewModel item)
    {
        var ids = Photos.Select(p => p.Id).ToList();
        _navigation.ToViewer(new ViewerNavigation(ids, Math.Max(0, ids.IndexOf(item.Id))));
    }

    [RelayCommand]
    private async Task RenamePersonAsync()
    {
        if (_person is not null && await _people.RenameAsync(_person)) await LoadAsync(_target);
    }

    [RelayCommand]
    private async Task ManageFacesAsync()
    {
        if (_person is not null && await _people.ManageFacesAsync(_person)) await LoadAsync(_target);
    }

    [RelayCommand]
    private async Task MergePersonIntoAsync()
    {
        if (_person is not null && await _people.MergeIntoAsync(_person)) _navigation.ToPeople();
    }

    [RelayCommand]
    private async Task DeletePersonAsync()
    {
        if (_person is not null && await _people.DeleteAsync(_person)) _navigation.ToPeople();
    }

    /// <summary>Selected photos leave People: their faces and descriptors are deleted and they are not analysed again.</summary>
    [RelayCommand]
    private async Task ExcludeFromPeopleAsync()
    {
        if (SelectedIds.Count == 0) return;
        await _people.People.ExcludeAsync(SelectedIds.ToList(), CancellationToken.None);
        if (IsPerson) await ReloadAsync();
    }

    [RelayCommand] private Task FavoriteAsync() => _actions.SetFavoriteAsync(SelectedIds, true);
    [RelayCommand] private Task UnfavoriteAsync() => _actions.SetFavoriteAsync(SelectedIds, false);
    [RelayCommand] private Task AddToAlbumAsync() => _actions.AddToAlbumAsync(SelectedIds);
    [RelayCommand] private Task AddKeywordsAsync() => _actions.AddKeywordsAsync(SelectedIds);
    [RelayCommand] private Task ChangeDateAsync() => _actions.ChangeDateAsync(SelectedIds);
    [RelayCommand] private Task HideAsync() => _actions.SetHiddenAsync(SelectedIds, true);
    [RelayCommand] private Task UnhideAsync() => _actions.SetHiddenAsync(SelectedIds, false);
    [RelayCommand] private Task TrashAsync() => _actions.MoveToTrashAsync(SelectedIds);
    [RelayCommand] private Task RestoreAsync() => _actions.RestoreAsync(SelectedIds);
    [RelayCommand] private Task DeletePermanentlyAsync() => _actions.DeletePermanentlyAsync(SelectedIds);
    [RelayCommand] private Task ExportAsync() => _actions.ExportAsync(SelectedIds);
    [RelayCommand] private Task ImportFolderAsync() => _import.ImportFolderAsync();

    [RelayCommand]
    private Task RemoveFromAlbumAsync() => _album is { Kind: AlbumKind.Manual } album ? _actions.RemoveFromAlbumAsync(album.Id, SelectedIds) : Task.CompletedTask;

    [RelayCommand]
    private async Task EmptyTrashAsync()
    {
        await _actions.DeletePermanentlyAsync(Photos.Select(p => p.Id).ToList());
    }

    /// <summary>Saves the order in which a manual album is shown (after dragging photos in it).</summary>
    public async Task SaveAlbumOrderAsync()
    {
        _shown = null; // the user moved the tiles
        if (_album is { Kind: AlbumKind.Manual } album) await _organization.SetAlbumOrderAsync(album.Id, IdsFrom(0), CancellationToken.None);
    }

    private void OnContentChanged(object? sender, EventArgs e) => QueueRefresh();

    /// <summary>
    /// During an import, new items are shown progressively while the view is small and nothing is selected.
    /// A full reload resets scrolling and selection, so a large view keeps its state and refreshes when the import ends.
    /// </summary>
    private void OnLibraryGrew(object? sender, EventArgs e) => _ui.Post(() =>
    {
        if (!HasSelection && Groups.Sum(g => g.Count) < ProgressiveRefreshLimit) QueueRefresh();
    });

    private const int ProgressiveRefreshLimit = 2000;

    private void OnRecipeSaved(object? sender, long assetId) => QueueRefresh();

    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        _ui.Post(async () =>
        {
            await Task.Delay(150);
            _refreshQueued = false;
            await ReloadAsync();
        });
    }

    private void OnThumbnailReady(object? sender, long assetId) => _ui.Post(() =>
    {
        // The tile gave up on this photo and is still on screen: show it now. Only clearing the "failed" mark left the
        // tile empty until it was scrolled away and back.
        if (_realized.TryGetValue(assetId, out var item) && (item.ThumbnailFailed || item.IsOutdated)) item.ReloadThumbnailAsync(_thumbnails, TilePixels).Forget();
    });

    public void Dispose()
    {
        _organization.LibraryContentChanged -= OnContentChanged;
        _import.ImportFinished -= OnContentChanged;
        _import.LibraryGrew -= OnLibraryGrew;
        _editing.RecipeSaved -= OnRecipeSaved;
        _thumbnails.ThumbnailReady -= OnThumbnailReady;
        _disposed = true;
        _loadCts?.Cancel();
        _resizing?.Cancel();
        SaveItemSize();
        KeepShown();
        foreach (var item in _realized.Values) item.Recycle();
        _realized.Clear();
    }

    private bool _disposed;
}

/// <summary>View options of a library grid that survive going to the viewer and back.</summary>
public readonly record struct LibraryViewState(int GroupingIndex, int MediaFilterIndex, bool? FavoritesOnly);
