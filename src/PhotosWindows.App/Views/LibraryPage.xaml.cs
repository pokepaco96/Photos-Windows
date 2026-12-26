using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;
using Windows.System;

namespace PhotosWindows.App.Views;

public sealed partial class LibraryPage : Page
{
    private readonly PhotoGridSource _byDay;
    private readonly List<GroupStyle> _groupStyles;

    public LibraryPage()
    {
        // Created outside the container: it is IDisposable, and the root provider keeps every disposable transient
        // it creates until the app exits. Every page (and its whole grid) stayed in memory that way: +25-35 MB per
        // return from the viewer, and a WinUI fail-fast (0xC000027B) after ~20 returns (UI stress, 2026-11-22).
        // The page disposes it in OnNavigatedFrom.
        ViewModel = ActivatorUtilities.CreateInstance<LibraryViewModel>(App.Services);
        InitializeComponent();
        StartupClock.Mark("page");
        // The first layout already knows the size of the tiles. Set afterwards, the grid first made the hundreds of tiles of
        // 48 pixels that fit in the window, and then the ones that are seen: the first photo took 130 ms more.
        AssetsGrid.ItemsPanel = PanelFor(ViewModel.ItemSize);
        ViewModel.DisplayScale = App.MainWindow.Content?.XamlRoot?.RasterizationScale ?? 1;
        // Given to the grid by ConfigureReorder, never before a manual album: a grid goes on asking the first source that kept
        // its own selection, and then dragging two photos of the album to another place moved only one.
        _byDay = new PhotoGridSource(ViewModel.Groups);
        _groupStyles = [.. AssetsGrid.GroupStyle];
        _marquee = new MarqueeSelector(AssetsGrid, SelectionBox, () => ViewModel.Groups.Select(g => g.Count).ToList());
        _marquee.SelectionUpdated += (_, _) => PublishSelection();
        ViewModel.Groups.CollectionChanged += (_, _) => ConfigureReorder();
        ViewModel.GridChanging += (_, groups) => OnGridChanging(groups);
        ViewModel.GridChanged += (_, replaced) => OnGridChanged(replaced);
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LibraryViewModel.ItemSize)) ApplyItemSize();
            if (e.PropertyName == nameof(LibraryViewModel.IsManualAlbum)) ConfigureReorder();
        };
        var laidOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ViewModel.FirstLayout = laidOut.Task;
        AssetsGrid.Loaded += (_, _) =>
        {
            laidOut.TrySetResult();
            ApplyItemSize();
            if (_scroller is null && (_scroller = MarqueeSelector.Descendant<ScrollViewer>(AssetsGrid)) is not null) _scroller.ViewChanged += (_, _) => QueueDates();
        };
    }

    private ScrollViewer? _scroller;

    /// <summary>
    /// Not the timer of the DispatcherQueue: that one keeps whoever listens to it, the page keeps the timer, and .NET does not
    /// see the circle. Each visit to a library with this bar stayed in memory, with all its days (6 MB with 1,600 of them).
    /// </summary>
    private DispatcherTimer? _dates;

    /// <summary>
    /// The bar of dates follows the grid, a moment later: opening the months of another year takes 10 ms of the window, and
    /// when it came first, the photos of the place gone to were seen one frame later.
    /// </summary>
    private void QueueDates()
    {
        if (!ViewModel.Dates.IsVisible) return;
        if (_dates is null)
        {
            _dates = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            _dates.Tick += (_, _) =>
            {
                _dates.Stop();
                FollowDates();
            };
        }

        if (!_dates.IsEnabled) _dates.Start();
    }

    private void FollowDates()
    {
        if (!AssetsGrid.IsLoaded || AssetsGrid.ItemsPanelRoot is not ItemsWrapGrid panel || AssetsGrid.Items.Count == 0) return;
        if (panel.FirstVisibleIndex < 0 || ViewModel.Dates.CloseOther(panel.FirstVisibleIndex)) QueueDates(); // while it scrolls, the grid says that none is visible
        else if (ViewModel.Dates.MoveTo(panel.FirstVisibleIndex) is { } now) DateList.ScrollIntoView(now);
    }

    private void OnDateClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is DateBarItem date && date.First < _byDay.Count) AssetsGrid.ScrollIntoView(_byDay[date.First], ScrollIntoViewAlignment.Leading);
    }

    private void OnDateContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not DateBarItem date) return;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(args.ItemContainer, date.AccessibleName);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(args.ItemContainer, date.AutomationId);
    }

    private readonly MarqueeSelector _marquee;

    /// <summary>Photos from the first visible one on, and the selected ones, while the grid is being replaced.</summary>
    private IReadOnlyList<long> _visibleBefore = [];
    private double _topBefore;
    private IReadOnlyList<long> _selectedBefore = [];

    public LibraryViewModel ViewModel { get; }

    public LibraryNavigation? Target { get; private set; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        Target = e.Parameter as LibraryNavigation ?? LibraryNavigation.AllPhotos;
        var navigation = App.Services.GetRequiredService<NavigationService>();
        var returnTo = e.NavigationMode == NavigationMode.Back ? navigation.ReturnToAssetId : null;
        navigation.ReturnToAssetId = null;
        _depth = Frame.BackStackDepth;
        LibraryViewState? restore = null;
        if (e.NavigationMode == NavigationMode.Back && navigation.LibraryViewStates.Remove(_depth, out var saved)) restore = saved;
        else navigation.LibraryViewStates.Remove(_depth);
        await ViewModel.LoadAsync(Target, restore);
        ConfigureReorder();
        if (Target.SearchText is not null) _announcer.Say(ViewModel.IsEmpty ? ViewModel.EmptyTitle : ViewModel.Subtitle, "search");
        if (returnTo is { } id && ViewModel.Find(id) is { } item) ScrollBackTo(item);
    }

    /// <summary>
    /// Back from the viewer: show the photo the viewer was on (the user may have moved through many photos there),
    /// in the middle of the grid, and give it keyboard focus so the arrows continue from it.
    /// </summary>
    private void ScrollBackTo(AssetItemViewModel item)
    {
        // Small views (Videos: 585 items, albums) load in a few ms, before the grid is laid out; ScrollIntoView is
        // ignored then and the grid stayed at the top. Wait for the grid's first layout.
        if (!AssetsGrid.IsLoaded || AssetsGrid.ItemsPanelRoot is null)
        {
            void OnLayout(object? sender, object e)
            {
                if (AssetsGrid.ItemsPanelRoot is null) return;
                AssetsGrid.LayoutUpdated -= OnLayout;
                ScrollBackTo(item);
            }

            AssetsGrid.LayoutUpdated += OnLayout;
            return;
        }

        AssetsGrid.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (AssetsGrid.ContainerFromItem(item) is GridViewItem container)
            {
                // Leading puts the row at the top; move it to the middle of the visible area.
                PutAt(container, (AssetsGrid.ActualHeight - container.ActualHeight) / 2);
                container.Focus(FocusState.Programmatic);
            }
        });
    }

    /// <summary>Scrolls so that a tile is this far from the top of the grid.</summary>
    private void PutAt(GridViewItem tile, double top)
    {
        if (MarqueeSelector.Descendant<ScrollViewer>(AssetsGrid) is { } scroller)
        {
            scroller.ChangeView(null, Math.Max(0, scroller.VerticalOffset + tile.TransformToVisual(AssetsGrid).TransformPoint(default).Y - top), null, disableAnimation: true);
        }
    }

    /// <param name="groups">Groups the grid will have when everything is replaced; null when a few photos come or go.</param>
    private void OnGridChanging(int? groups)
    {
        _marquee.Stop();
        (_selectedBefore, _visibleBefore) = ([], []);
        RememberFocus();
        if (groups is null) return;
        if (ViewModel.HasSelection) _selectedBefore = ViewModel.SelectedIds;
        if (AssetsGrid.ItemsPanelRoot is ItemsWrapGrid { FirstVisibleIndex: > 0 and var first } && AssetsGrid.ContainerFromIndex(first) is GridViewItem tile)
        {
            _visibleBefore = ViewModel.IdsFrom(first);
            _topBefore = tile.TransformToVisual(AssetsGrid).TransformPoint(default).Y;
        }

        // Telling a grid on screen that thousands of days have changed stops the window for 65 ms; taking its photos away and
        // giving them back (ConfigureReorder does it), 6 ms.
        if (groups > 1000 && !ViewModel.IsManualAlbum) AssetsGrid.ItemsSource = null;
    }

    private void OnGridChanged(bool replaced)
    {
        ViewModel.Dates.Show(ViewModel.Years);
        QueueDates();
        if (!replaced)
        {
            RefreshTileNames();
            PublishSelection(); // removed photos leave the selection without the grid saying so
            RestoreFocus(false);
            return;
        }

        // Everything was replaced (hundreds of photos deleted at once, another grouping): stay where the user was instead
        // of going back to the top.
        var item = _visibleBefore.Select(ViewModel.Find).FirstOrDefault(i => i is not null);
        _visibleBefore = [];
        if (_selectedBefore.Count > 0) _marquee.Select(ViewModel.RangesOf(_selectedBefore.ToHashSet()));
        PublishSelection();
        _selectedBefore = [];
        if (item is null)
        {
            RestoreFocus(true);
            return;
        }

        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            AssetsGrid.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
            AssetsGrid.UpdateLayout();
            if (AssetsGrid.ContainerFromItem(item) is GridViewItem tile) PutAt(tile, _topBefore);
            RestoreFocus(true);
        });
    }

    /// <summary>The photo with the keyboard focus (or the first selected one, when a command took it) and those after it that are not selected.</summary>
    private IReadOnlyList<long> _focusBefore = [];
    private bool _tileHadFocus;

    /// <summary>How many of those are kept: more than what is deleted around a photo that stays.</summary>
    private const int Neighbours = 200;

    /// <summary>
    /// Deleting, hiding or taking photos out of an album removes the tile with the focus, and the focus went to the first
    /// button of the window: with the keyboard, everything had to be gone through again for each photo.
    /// </summary>
    private void RememberFocus()
    {
        _focusBefore = [];
        var selected = MarqueeSelector.Ranges(AssetsGrid);
        var focused = AssetsGrid.XamlRoot is { } root ? FocusManager.GetFocusedElement(root) as DependencyObject : null;
        var at = focused is GridViewItem tile ? AssetsGrid.IndexFromContainer(tile) : -1;
        _tileHadFocus = at >= 0;
        if (at < 0)
        {
            // From the menu or the bar of commands. Somebody writing in the search box stays there.
            if (focused is TextBox || selected.Count == 0) return;
            at = selected[0].First;
        }

        var photos = AssetsGrid.Items;
        if (at >= photos.Count) return;
        var next = new List<long> { ((AssetItemViewModel)photos[at]).Id };
        var skip = selected.SkipWhile(r => r.End <= at).ToList();
        for (var (i, r) = (at + 1, 0); i < photos.Count && next.Count < Neighbours; i++)
        {
            while (r < skip.Count && skip[r].End <= i) r++;
            if (r < skip.Count && skip[r].First <= i) i = skip[r].End - 1;
            else next.Add(((AssetItemViewModel)photos[i]).Id);
        }

        _focusBefore = next;
    }

    /// <summary>The photo with the focus is gone: the next one takes it, or the last one when there is none after it.</summary>
    private void RestoreFocus(bool replaced)
    {
        var before = _focusBefore;
        _focusBefore = [];
        if (before.Count == 0) return;
        if (AssetsGrid.Items.Count == 0)
        {
            ListFocus.GoToStartOf(this);
            return;
        }

        if (ViewModel.Find(before[0]) is { } same)
        {
            // Still there. With all the tiles made again, it is another tile.
            if (replaced && _tileHadFocus) (AssetsGrid.ContainerFromItem(same) as GridViewItem)?.Focus(FocusState.Programmatic);
            return;
        }

        var item = before.Select(ViewModel.Find).FirstOrDefault(i => i is not null) ?? (AssetItemViewModel)AssetsGrid.Items[^1];
        AssetsGrid.ScrollIntoView(item);
        AssetsGrid.UpdateLayout();
        (AssetsGrid.ContainerFromItem(item) as GridViewItem)?.Focus(FocusState.Programmatic);
    }

    /// <summary>The accessible names of the tiles on screen say whether a photo is a favourite or edited.</summary>
    private void RefreshTileNames()
    {
        if (AssetsGrid.ItemsPanelRoot is not { } panel) return;
        foreach (var container in panel.Children.OfType<GridViewItem>())
        {
            if (container.Content is not AssetItemViewModel item) continue;
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(container, item.AutomationName);
            ShowBadges(container, item);
        }
    }

    /// <summary>The badges of a tile are made the first time it has a photo with any, and then stay for the next photos.</summary>
    private static void ShowBadges(Microsoft.UI.Xaml.Controls.Primitives.SelectorItem tile, AssetItemViewModel item)
    {
        if (item.HasBadges) (tile.ContentTemplateRoot as FrameworkElement)?.FindName("Badges");
    }

    /// <summary>Pages below this one in the back stack when it was shown: the key of its saved view options.</summary>
    private int _depth;

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        if (e.NavigationMode != NavigationMode.Back)
        {
            App.Services.GetRequiredService<NavigationService>().LibraryViewStates[_depth] = ViewModel.ViewState;
        }

        _marquee.Stop();
        ViewModel.Dispose();
    }

    private static ItemsPanelTemplate PanelFor(double tile) => (ItemsPanelTemplate)Microsoft.UI.Xaml.Markup.XamlReader.Load(string.Create(CultureInfo.InvariantCulture, $"""
        <ItemsPanelTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
            <ItemsWrapGrid Orientation="Horizontal" AreStickyGroupHeadersEnabled="True" CacheLength="2" ItemWidth="{tile}" ItemHeight="{tile}" />
        </ItemsPanelTemplate>
        """));

    private void ApplyItemSize()
    {
        if (AssetsGrid.ItemsPanelRoot is ItemsWrapGrid panel)
        {
            panel.ItemWidth = ViewModel.ItemSize;
            panel.ItemHeight = ViewModel.ItemSize;
        }

        ViewModel.DisplayScale = XamlRoot?.RasterizationScale ?? 1;
    }

    /// <summary>
    /// Manual albums can be reordered by drag &amp; drop, which needs an ungrouped source: the grid is bound to the
    /// album's single group. Every reload replaces that group (and unloads its tiles), so rebind each time;
    /// otherwise removed photos stayed on screen with blank thumbnails (UI run #12).
    /// </summary>
    private void ConfigureReorder()
    {
        var reorder = ViewModel.IsManualAlbum;
        AssetsGrid.CanDragItems = reorder;
        AssetsGrid.CanReorderItems = reorder;
        AssetsGrid.AllowDrop = reorder;
        if (reorder)
        {
            object source = ViewModel.Groups.Count == 1 ? ViewModel.Groups[0].WithTiles() : new List<AssetItemViewModel>();
            if (!ReferenceEquals(AssetsGrid.ItemsSource, source)) AssetsGrid.ItemsSource = source;
            AssetsGrid.GroupStyle.Clear();
        }
        else if (!ReferenceEquals(AssetsGrid.ItemsSource, _byDay))
        {
            AssetsGrid.ItemsSource = _byDay;
            if (AssetsGrid.GroupStyle.Count == 0) foreach (var style in _groupStyles) AssetsGrid.GroupStyle.Add(style);
        }
    }

    private async void OnDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        // The grid has already moved the tiles: save the whole order as shown. Moving one photo at a time lost the rest of
        // a group when the first save refreshed the grid, and used positions of the filtered view for the whole album.
        if (ViewModel.IsManualAlbum && ViewModel.Groups.Count == 1) await ViewModel.SaveAlbumOrderAsync();
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not AssetItemViewModel item) return;
        if (args.InRecycleQueue)
        {
            ViewModel.RecycleTile(item);
            return;
        }

        if (args.Phase == 0)
        {
            // Accessible name/id on the container itself, so screen readers and UI automation can identify each tile.
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(args.ItemContainer, item.AutomationName);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(args.ItemContainer, "Tile_" + item.Summary.FileName);
            ShowBadges(args.ItemContainer, item);
            // Phase 1 runs after the layout pass, so fast scrolling does not start loads for tiles that are only passing by.
            // Nothing is passing by in the first layout: its photos do not wait for a grid without them to be drawn.
            if (AssetsGrid.IsLoaded) args.RegisterUpdateCallback(1, OnContainerContentChanging);
            else ViewModel.LoadTileAsync(item).Forget();
        }
        else
        {
            ViewModel.LoadTileAsync(item).Forget();
        }
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // While a rectangle is dragged the grid raises this for every run of photos; the selector reports once per frame.
        if (!_marquee.IsActive) PublishSelection();
    }

    /// <summary>
    /// Only the number of photos is needed while selecting. Their ids are read from the selected ranges when a command
    /// asks for them: listing every selected photo on each change made selecting n photos cost n².
    /// </summary>
    private void PublishSelection()
    {
        var count = IndexRanges.Count(MarqueeSelector.Ranges(AssetsGrid));
        ViewModel.UpdateSelection(count, () => MarqueeSelector.Ranges(AssetsGrid));
        _announcer.SaySelection(count);
    }

    private readonly Announcer _announcer = App.Services.GetRequiredService<Announcer>();

    private AssetItemViewModel? FirstSelected => MarqueeSelector.Ranges(AssetsGrid) is [var first, ..] ? (AssetItemViewModel)AssetsGrid.Items[first.First] : null;

    /// <summary>The header of a day selects its photos: Ctrl adds them or takes them out, Shift adds them.</summary>
    private void OnGroupHeaderClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AssetGroup group) return;
        SelectGroup(group, IsDown(VirtualKey.Control) ? MarqueeMode.Toggle : IsDown(VirtualKey.Shift) ? MarqueeMode.Add : MarqueeMode.Replace);
    }

    /// <summary>With the arrows the focus goes to the container of the header, that has no name of its own.</summary>
    private void OnGroupHeaderLoaded(object sender, RoutedEventArgs e)
    {
        // The grid uses each header again for other days: its name follows that of the button, which is bound to the day.
        var button = (Button)sender;
        if (button.Tag is null) button.Tag = button.RegisterPropertyChangedCallback(Microsoft.UI.Xaml.Automation.AutomationProperties.NameProperty, (b, _) => NameHeader(b));
        NameHeader(button);
    }

    private static void NameHeader(DependencyObject button)
    {
        var parent = VisualTreeHelper.GetParent(button);
        while (parent is not null and not GridViewHeaderItem) parent = VisualTreeHelper.GetParent(parent);
        if (parent is not null) Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(parent, Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button));
    }

    private void SelectGroup(AssetGroup group, MarqueeMode mode)
    {
        var index = ViewModel.Groups.IndexOf(group);
        if (index >= 0) _marquee.SelectGroup(new IndexRange(ViewModel.Groups.Take(index).Sum(g => g.Count), group.Count), mode);
    }

    private static bool IsDown(VirtualKey key) =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is AssetItemViewModel item) ViewModel.Open(item);
    }

    private void OnRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        // Right-clicking an unselected tile acts on that tile only.
        if ((e.OriginalSource as FrameworkElement)?.DataContext is AssetItemViewModel item && AssetsGrid.ContainerFromItem(item) is GridViewItem { IsSelected: false } tile)
        {
            _marquee.Select([new IndexRange(AssetsGrid.IndexFromContainer(tile), 1)]);
        }
    }

    private void OnOpenSelected(object sender, RoutedEventArgs e)
    {
        if (FirstSelected is { } item) ViewModel.Open(item);
    }

    /// <summary>PreviewKeyDown: the focused GridViewItem handles Enter itself, so KeyDown never saw it (UI run #12).</summary>
    private void OnGridKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            // The arrows also go through the headers: the space bar does there the same as a click.
            case VirtualKey.Space or VirtualKey.Enter when FocusManager.GetFocusedElement(XamlRoot) is GridViewHeaderItem { Content: AssetGroup group }:
                SelectGroup(group, IsDown(VirtualKey.Control) ? MarqueeMode.Toggle : IsDown(VirtualKey.Shift) ? MarqueeMode.Add : MarqueeMode.Replace);
                e.Handled = true;
                break;
            // The arrows move the focus without selecting: Enter opens the photo where it is, not another that was selected before.
            case VirtualKey.Enter when ((FocusManager.GetFocusedElement(XamlRoot) as GridViewItem)?.Content as AssetItemViewModel ?? FirstSelected) is { } item:
                ViewModel.Open(item);
                e.Handled = true;
                break;
            case VirtualKey.Delete when ViewModel.HasSelection:
                (ViewModel.IsTrash ? ViewModel.DeletePermanentlyCommand : ViewModel.TrashCommand).Execute(null);
                e.Handled = true;
                break;
            // The day of the photo with the keyboard focus: the same as Ctrl + its header.
            case VirtualKey.A when IsDown(VirtualKey.Control) && IsDown(VirtualKey.Shift):
                if ((FocusManager.GetFocusedElement(XamlRoot) as GridViewItem)?.Content is AssetItemViewModel focused && ViewModel.Groups.FirstOrDefault(g => g.Contains(focused)) is { } day)
                {
                    SelectGroup(day, MarqueeMode.Toggle);
                }

                e.Handled = true;
                break;
            case VirtualKey.Escape:
                _marquee.Select([]);
                e.Handled = true;
                break;
        }
    }
}
