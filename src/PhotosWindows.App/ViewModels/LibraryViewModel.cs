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
    private readonly Microsoft.Extensions.Logging.ILogger<LibraryViewModel> _logger;
    private Person? _person;
    private Dictionary<long, AssetItemViewModel> _byId = [];

    /// <summary>What the grid shows, to compare a new query with it off the UI thread. Null when the grid was changed by hand.</summary>
    private ShownGrid? _shown = ShownGrid.Empty;
    private CancellationTokenSource? _loadCts;
    private LibraryNavigation _target = LibraryNavigation.AllPhotos;
    private Album? _album;
    private bool _refreshQueued;

    public LibraryViewModel(IAssetRepository assets, OrganizationService organization, ThumbnailService thumbnails,
        NavigationService navigation, SelectionActions actions, ImportCoordinator import, EditingService editing, ISettingsStore settings, UiThread ui, PeopleCoordinator people,
        Microsoft.Extensions.Logging.ILogger<LibraryViewModel> logger)
    {
        _logger = logger;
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
    public IReadOnlyList<long> IdsFrom(int index) => Groups.SelectMany(g => g).Skip(index).Select(i => i.Id).ToList();

    /// <summary>Where the given photos are in the grid.</summary>
    public IReadOnlyList<IndexRange> RangesOf(IReadOnlySet<long> ids)
    {
        var ranges = new List<IndexRange>();
        var index = 0;
        foreach (var item in Groups.SelectMany(g => g))
        {
            if (ids.Contains(item.Id))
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
        foreach (var item in _realized)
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
        _target = target;
        IsTrash = target.Scope == LibraryScope.RecentlyDeleted;
        IsHiddenScope = target.Scope == LibraryScope.Hidden;
        _album = target.AlbumId is { } id ? await _organization.GetAlbumAsync(id, CancellationToken.None) : null;
        _person = target.PersonId is { } pid ? await _people.People.GetPersonAsync(pid, CancellationToken.None) : null;
        IsPerson = _person is not null;
        PeopleAvailable = await _people.IsAvailableAsync();
        IsManualAlbum = _album?.Kind == AlbumKind.Manual;
        IsSmartAlbum = _album?.Kind == AlbumKind.Smart;
        IsNormalScope = !IsTrash && !IsHiddenScope;
        // Days, months and years only make sense when the photos come in the order they were taken.
        CanGroup = !IsManualAlbum && target.Scope is not LibraryScope.RecentlyAdded && _settings.Load().DefaultSort is AssetSort.CaptureDateAscending or AssetSort.CaptureDateDescending;
        GroupingIndex = CanGroup ? (int)GroupingMode.Days : (int)GroupingMode.None;
        if (restore is { } state)
        {
            if (CanGroup) GroupingIndex = state.GroupingIndex;
            MediaFilterIndex = state.MediaFilterIndex;
            FavoritesOnly = state.FavoritesOnly;
        }

        _settingUp = false;
        Title = _target.Title
            ?? _album?.Name
            ?? (_person is not null ? PeopleCoordinator.DisplayName(_person) : null)
            ?? target.Keyword
            ?? target.Camera
            ?? (target.SearchText is { } q ? Loc.Format("Search_Title", q) : Loc.Get("Scope_" + target.Scope));
        await ReloadAsync();
    }

    private AssetQuery BuildQuery()
    {
        var baseQuery = new AssetQuery
        {
            Scope = _target.Scope,
            AlbumId = IsManualAlbum ? _album!.Id : null,
            PersonId = _target.PersonId,
            Ids = _target.Ids,
            Keywords = _target.Keyword is { } keyword ? [keyword] : [],
            Camera = _target.Camera,
            Smart = IsSmartAlbum ? _album!.SmartDefinition : null,
            MediaType = MediaFilterIndex switch { 1 => MediaType.Photo, 2 => MediaType.Video, _ => null },
            Favorite = FavoritesOnly == true ? true : null,
            Sort = IsManualAlbum ? AssetSort.AlbumOrder
                : _target.Scope == LibraryScope.RecentlyAdded ? AssetSort.ImportDateDescending
                : _settings.Load().DefaultSort,
        };
        return _target.SearchText is { } text ? SearchService.Parse(text, baseQuery) with { MediaType = baseQuery.MediaType ?? SearchService.Parse(text).MediaType } : baseQuery;
    }

    /// <summary>The tile of an asset in the current grid, if it is shown.</summary>
    public AssetItemViewModel? Find(long assetId) => _byId.GetValueOrDefault(assetId);

    public async Task ReloadAsync()
    {
        _loadCts?.Cancel();
        if (_disposed) return; // the page was left while its options were still loading
        var cts = _loadCts = new CancellationTokenSource();
        IsLoading = true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var rows = await _assets.QueryAsync(BuildQuery(), cts.Token);
            if (cts.IsCancellationRequested) return;
            var queryMs = sw.ElapsedMilliseconds;
            var mode = CanGroup ? (GroupingMode)GroupingIndex : GroupingMode.None;
            var shown = _shown ?? new ShownGrid(Groups.SelectMany(g => g).Select(i => i.Summary).ToList(), Groups.Select(g => new GridGroupShape(g.Title, g.Select(i => i.Id).ToList())).ToList(), []);
            // Everything that goes through all the photos happens here: with 100,000 of them, on the UI thread it was a pause.
            var dated = CanGroup && rows.Count >= DateBar.MinPhotos;
            var next = await Task.Run(() => NextGrid.Compare(shown, rows, mode, dated, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            var groupMs = sw.ElapsedMilliseconds;

            GridChanging?.Invoke(this, next.Changes is null ? next.Groups.Count : null);
            _shown = null; // if a change fails half way, the next comparison looks at the grid itself
            if (next.Changes is null) ReplaceGrid(next);
            else UpdateGrid(next, next.Changes);
            _shown = next.Grid;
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

    private sealed record ShownGrid(IReadOnlyList<AssetSummary> Rows, IReadOnlyList<GridGroupShape> Groups, IReadOnlyList<YearMark> Years)
    {
        public static ShownGrid Empty { get; } = new([], [], []);
    }

    /// <summary>The grid after a query and how to get to it: a few changes, or all of it again (<see cref="Changes"/> is null).</summary>
    private sealed record NextGrid(ShownGrid Grid, IReadOnlyList<GridChange>? Changes, int Photos, List<AssetGroup> Groups, Dictionary<long, AssetItemViewModel> Tiles, Dictionary<long, AssetSummary> Changed)
    {
        /// <summary>
        /// Above this many photos that come or go, the grid is replaced: WinUI takes about 45 µs for each one, and the window
        /// must not stop for more than 50 ms.
        /// </summary>
        private const int MaxIncrementalPhotos = 600;

        public static NextGrid Compare(ShownGrid shown, IReadOnlyList<AssetSummary> rows, GroupingMode mode, bool dated, CancellationToken ct)
        {
            var split = GridTimeline.Split(rows, mode, CultureInfo.CurrentCulture);
            var shape = split.Select(g => new GridGroupShape(g.Title, Enumerable.Range(g.Start, g.Count).Select(i => rows[i].Id).ToList())).ToList();
            var changes = shown.Groups.Count == 0 ? null : GridDiff.Plan(shown.Groups, shape, MaxIncrementalPhotos);
            ct.ThrowIfCancellationRequested();
            var photos = rows.Count(r => r.MediaType == MediaType.Photo);
            var grid = new ShownGrid(rows, shape, dated ? DateIndex.Build(rows) : []);
            if (changes is null)
            {
                var tiles = new Dictionary<long, AssetItemViewModel>(rows.Count);
                var groups = split.Select(g => new AssetGroup(g.Title, Enumerable.Range(g.Start, g.Count).Select(i => tiles[rows[i].Id] = new AssetItemViewModel(rows[i])))).ToList();
                return new NextGrid(grid, null, photos, groups, tiles, []);
            }

            // The new photos and those with something different (a favourite, an edit).
            var before = shown.Rows.ToDictionary(r => r.Id);
            return new NextGrid(grid, changes, photos, [], [], rows.Where(r => !before.TryGetValue(r.Id, out var old) || old != r).ToDictionary(r => r.Id));
        }
    }

    private void ReplaceGrid(NextGrid next)
    {
        foreach (var item in _realized) item.Unload();
        _realized.Clear();
        _byId = next.Tiles;
        Groups.ReplaceAll(next.Groups); // one Reset instead of one change per group
    }

    /// <summary>The tiles with a picture: the ones on screen and just outside it.</summary>
    private readonly HashSet<AssetItemViewModel> _realized = [];

    /// <summary>
    /// Applies a few changes to the grid on screen: the position, the selection and the thumbnails already loaded stay.
    /// </summary>
    private void UpdateGrid(NextGrid next, IReadOnlyList<GridChange> changes)
    {
        var target = next.Grid.Groups;
        AssetItemViewModel Create(long id) => _byId[id] = new AssetItemViewModel(next.Changed[id]);
        void Forget(AssetItemViewModel item)
        {
            RecycleTile(item);
            _byId.Remove(item.Id);
        }

        foreach (var change in changes)
        {
            switch (change.Kind)
            {
                case GridChangeKind.RemoveGroup:
                    foreach (var item in Groups[change.Group]) Forget(item);
                    Groups.RemoveAt(change.Group);
                    break;
                case GridChangeKind.RemoveItem:
                    Forget(Groups[change.Group][change.Item]);
                    Groups[change.Group].RemoveAt(change.Item);
                    break;
                case GridChangeKind.InsertGroup:
                    Groups.Insert(change.Group, new AssetGroup(target[change.Group].Title, target[change.Group].Ids.Select(Create)));
                    break;
                case GridChangeKind.InsertItem:
                    Groups[change.Group].Insert(change.Item, Create(target[change.Group].Ids[change.Item]));
                    break;
            }
        }

        foreach (var row in next.Changed.Values)
        {
            if (_byId[row.Id] is var item && item.Update(row) && item.IsRealized) item.ReloadThumbnailAsync(_thumbnails, TilePixels).Forget();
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
        _realized.Add(item);
        return item.LoadThumbnailAsync(_thumbnails, TilePixels);
    }

    /// <summary>The tile left the screen.</summary>
    public void RecycleTile(AssetItemViewModel item)
    {
        item.Recycle();
        _realized.Remove(item);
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
        var ids = Groups.SelectMany(g => g).Select(i => i.Id).ToList();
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
        var all = Groups.SelectMany(g => g).Select(i => i.Id).ToList();
        await _actions.DeletePermanentlyAsync(all);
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
        if (!HasSelection && _byId.Count < ProgressiveRefreshLimit) QueueRefresh();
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
        if (_byId.TryGetValue(assetId, out var item) && item.IsRealized && (item.ThumbnailFailed || item.IsOutdated)) item.ReloadThumbnailAsync(_thumbnails, TilePixels).Forget();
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
        foreach (var item in _realized) item.Recycle();
        _realized.Clear();
    }

    private bool _disposed;
}

/// <summary>View options of a library grid that survive going to the viewer and back.</summary>
public readonly record struct LibraryViewState(int GroupingIndex, int MediaFilterIndex, bool? FavoritesOnly);
