using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Application.Places;
using PhotosWindows.Domain;
using Windows.System;

namespace PhotosWindows.App.Views;

/// <summary>
/// Places: the offline basemap is rendered off the UI thread into a bitmap; clusters are real buttons laid over it,
/// so they are keyboard- and screen-reader-accessible and addressable by UI Automation.
/// </summary>
public sealed partial class PlacesPage : Page
{
    private WriteableBitmap? _bitmap;
    private bool _rendering;
    private bool _renderPending;
    private Windows.Foundation.Point? _dragStart;
    private MapView? _dragView;
    private bool _dragged;
    private DispatcherTimer? _panTimer; // the one of the DispatcherQueue would keep the page in memory (see LibraryPage)

    public PlacesPage()
    {
        ViewModel = App.Services.GetRequiredService<PlacesViewModel>();
        InitializeComponent();
        ViewModel.MapInvalidated += (_, _) => Invalidate();
        ActualThemeChanged += (_, _) => Invalidate();
    }

    public PlacesViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        await ViewModel.ActivateAsync();
        Invalidate();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Leave();

    private int MapWidth => Math.Max(1, (int)MapHost.ActualWidth);
    private int MapHeight => Math.Max(1, (int)MapHost.ActualHeight);

    private MapView CurrentView() => ViewModel.EnsureView(MapWidth, MapHeight);

    private void SetView(MapView view)
    {
        ViewModel.View = view;
        Invalidate();
    }

    private void Invalidate()
    {
        if (!ViewModel.ShowMap || MapHost.ActualWidth < 2 || MapHost.ActualHeight < 2)
        {
            ClusterLayer.Children.Clear();
            _markers.Clear();
            return;
        }

        PlaceClusters(CurrentView());
        RenderAsync().Forget();
    }

    /// <summary>Renders the basemap; while a frame is being drawn further requests collapse into one.</summary>
    private async Task RenderAsync()
    {
        if (_rendering)
        {
            _renderPending = true;
            return;
        }

        _rendering = true;
        try
        {
            do
            {
                _renderPending = false;
                var view = CurrentView();
                var scale = XamlRoot?.RasterizationScale ?? 1.0;
                var device = view.Scaled(scale);
                var theme = ActualTheme == ElementTheme.Dark ? MapTheme.Dark : MapTheme.Light;
                var image = await Task.Run(() => ViewModel.Renderer.Render(device, theme));
                if (_bitmap is null || _bitmap.PixelWidth != image.Width || _bitmap.PixelHeight != image.Height)
                {
                    _bitmap = new WriteableBitmap(image.Width, image.Height);
                    MapImage.Source = _bitmap;
                }

                using (var stream = _bitmap.PixelBuffer.AsStream())
                {
                    await stream.WriteAsync(image.Pixels);
                }

                _bitmap.Invalidate();
                MapImage.Width = view.Width;
                MapImage.Height = view.Height;
            }
            while (_renderPending);
        }
        finally
        {
            _rendering = false;
        }
    }

    /// <summary>The markers on the map, by place. They stay while the place is shown: see <see cref="PlaceClusters"/>.</summary>
    private readonly Dictionary<string, Button> _markers = [];

    /// <summary>The opened place whose marker had the focus and left the map; see <see cref="PlaceClusters"/>.</summary>
    private (string Key, FocusState State)? _left;

    /// <summary>
    /// Puts each marker where it goes. A place that stays keeps its button: making all of them again, on every move of the map
    /// and on opening a place, took the keyboard focus away from the one it was on.
    /// </summary>
    private void PlaceClusters(MapView view)
    {
        var selectedKey = ViewModel.Selected?.Key;
        var focused = _markers.Values.FirstOrDefault(b => b.FocusState != FocusState.Unfocused);
        var gone = _markers.Keys.ToHashSet();
        foreach (var (cluster, x, y) in ViewModel.VisibleClusters(view))
        {
            var size = Math.Clamp(26 + 6 * Math.Log10(cluster.Count) * 2, 26, 56);
            var selected = cluster.Key == selectedKey;
            gone.Remove(cluster.Key);
            if (!_markers.TryGetValue(cluster.Key, out var button))
            {
                _markers[cluster.Key] = button = new Button
                {
                    Padding = new Thickness(0),
                    // Accent-filled markers stand out on both map themes; the selected one is inverted.
                    Style = (Style)Microsoft.UI.Xaml.Application.Current.Resources["AccentButtonStyle"],
                };
                AutomationProperties.SetAutomationId(button, "Places_Cluster");
                button.Click += OnClusterClicked;
                button.Loaded += OnMarkerLoaded;
                ClusterLayer.Children.Add(button);
            }

            if (!Equals(button.Tag, cluster))
            {
                button.Tag = cluster;
                (button.Width, button.Height, button.CornerRadius) = (size, size, new CornerRadius(size / 2));
                button.Content = new TextBlock { Text = cluster.Count > 999 ? "999+" : cluster.Count.ToString(System.Globalization.CultureInfo.CurrentCulture), FontSize = 12, Foreground = (Brush)Microsoft.UI.Xaml.Application.Current.Resources["TextOnAccentFillColorPrimaryBrush"], FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
                var label = new PlaceGroupViewModel(cluster).AutomationName;
                AutomationProperties.SetName(button, label);
                ToolTipService.SetToolTip(button, label);
            }

            button.BorderThickness = new Thickness(selected ? 3 : 2);
            button.BorderBrush = (Brush)Microsoft.UI.Xaml.Application.Current.Resources[selected ? "TextFillColorPrimaryBrush" : "TextOnAccentFillColorPrimaryBrush"];
            Canvas.SetLeft(button, x - size / 2);
            Canvas.SetTop(button, y - size / 2);
        }

        foreach (var key in gone)
        {
            _markers.Remove(key, out var button);
            if (button == focused)
            {
                // Opening a place narrows the map, and its marker may be out of it until the map has moved: then it gets the focus again.
                _left = key == selectedKey ? (key, button!.FocusState) : null;
                MapHost.Focus(FocusState.Programmatic); // the map takes it: its keys go on working
            }

            ClusterLayer.Children.Remove(button);
        }
    }

    private void OnMarkerLoaded(object sender, RoutedEventArgs e)
    {
        if (_left is not { } left || sender is not Button { Tag: PlaceCluster cluster } button || cluster.Key != left.Key) return;
        _left = null;
        if (MapHost.FocusState != FocusState.Unfocused) button.Focus(left.State);
    }

    private void OnClusterClicked(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is PlaceCluster cluster) ViewModel.Select(cluster);
    }

    private void OnMapSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Invalidate();
        // Opening the tray narrows the map: keep the selected area in view instead of letting it slide under the edge.
        if (ViewModel.ShowMap && ViewModel.Selected is { } selected && MapHost.ActualWidth >= 2)
        {
            var view = CurrentView();
            var target = view.PanToInclude(selected.Cluster.Latitude, selected.Cluster.Longitude, 64);
            if (!ReferenceEquals(target, view)) AnimateTo(view, target);
        }
    }

    /// <summary>Short eased pan (about 200 ms) between two views with the same zoom and size.</summary>
    private void AnimateTo(MapView from, MapView to)
    {
        _panTimer?.Stop();
        var (fx, fy) = from.ToScreen(to.CenterX, to.CenterY);
        var (dx, dy) = (from.Width / 2.0 - fx, from.Height / 2.0 - fy);
        const int steps = 10;
        var step = 0;
        var shown = from;
        var timer = _panTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) =>
        {
            // Something else has moved the map meanwhile: "Zoom to area" just after opening a place was undone by the next step.
            if (!ReferenceEquals(ViewModel.View, shown))
            {
                timer.Stop();
                return;
            }

            step++;
            var t = step / (double)steps;
            var eased = 1 - (1 - t) * (1 - t);
            SetView(shown = step >= steps ? to : from.PanBy(dx * eased, dy * eased));
            if (step >= steps) timer.Stop();
        };
        timer.Start();
    }

    private void OnMapPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.OriginalSource is not (Grid or Image or Canvas)) return;
        _panTimer?.Stop();
        _dragStart = e.GetCurrentPoint(MapHost).Position;
        _dragView = CurrentView();
        _dragged = false;
        MapHost.CapturePointer(e.Pointer);
        MapHost.Focus(FocusState.Pointer);
    }

    private void OnMapPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart is not { } start || _dragView is null) return;
        var p = e.GetCurrentPoint(MapHost).Position;
        var (dx, dy) = (p.X - start.X, p.Y - start.Y);
        if (!_dragged && Math.Abs(dx) + Math.Abs(dy) < 4) return;
        _dragged = true;
        SetView(_dragView.PanBy(dx, dy));
    }

    private void OnMapPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        _dragStart = null;
        _dragView = null;
        MapHost.ReleasePointerCapture(e.Pointer);
    }

    private void OnMapWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(MapHost);
        var delta = point.Properties.MouseWheelDelta / 120.0 * 0.5;
        SetView(CurrentView().ZoomAt(delta, point.Position.X, point.Position.Y));
        e.Handled = true;
    }

    private void OnMapDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (e.OriginalSource is not (Grid or Image or Canvas)) return;
        var p = e.GetPosition(MapHost);
        SetView(CurrentView().ZoomAt(1, p.X, p.Y));
    }

    private void OnMapKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var view = CurrentView();
        MapView? next = e.Key switch
        {
            VirtualKey.Left => view.PanBy(80, 0),
            VirtualKey.Right => view.PanBy(-80, 0),
            VirtualKey.Up => view.PanBy(0, 80),
            VirtualKey.Down => view.PanBy(0, -80),
            VirtualKey.Add or (VirtualKey)187 => view.ZoomAt(1, view.Width / 2.0, view.Height / 2.0),      // + and =
            VirtualKey.Subtract or (VirtualKey)189 => view.ZoomAt(-1, view.Width / 2.0, view.Height / 2.0), // - and _
            _ => null,
        };
        if (e.Key == VirtualKey.Home)
        {
            ViewModel.FitAll(view.Width, view.Height);
            e.Handled = true;
            return;
        }

        if (next is null) return;
        SetView(next);
        e.Handled = true;
    }

    private void OnZoomIn(object sender, RoutedEventArgs e)
    {
        var v = CurrentView();
        SetView(v.ZoomAt(1, v.Width / 2.0, v.Height / 2.0));
    }

    private void OnZoomOut(object sender, RoutedEventArgs e)
    {
        var v = CurrentView();
        SetView(v.ZoomAt(-1, v.Width / 2.0, v.Height / 2.0));
    }

    private void OnFitAll(object sender, RoutedEventArgs e) => ViewModel.FitAll(MapWidth, MapHeight);

    private void OnGroupClicked(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PlaceGroupViewModel group) ViewModel.Selected = group;
    }

    private void OnGroupContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not PlaceGroupViewModel group) return;
        if (args.InRecycleQueue)
        {
            group.Cover.Hide();
            return;
        }

        group.Cover.Show();
        AutomationProperties.SetName(args.ItemContainer, group.AutomationName);
        AutomationProperties.SetAutomationId(args.ItemContainer, "Places_Group");
    }

    private void OnTrayContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not AssetItemViewModel item) return;
        AutomationProperties.SetName(args.ItemContainer, item.AutomationName);
        AutomationProperties.SetAutomationId(args.ItemContainer, "PlacesTile_" + item.Summary.FileName);
        if (args.InRecycleQueue)
        {
            item.Unload();
            return;
        }

        ViewModel.LoadTrayThumbnailAsync(item).Forget();
    }

    private void OnTraySelectionChanged(object sender, SelectionChangedEventArgs e) => OpenPhotoButton.IsEnabled = TrayGrid.SelectedItem is not null;

    private void OnTrayDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) => OpenSelected();

    private void OnTrayKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        OpenSelected();
        e.Handled = true;
    }

    private void OnOpenPhoto(object sender, RoutedEventArgs e) => OpenSelected();

    private void OpenSelected()
    {
        if (TrayGrid.SelectedItem is AssetItemViewModel item) ViewModel.OpenInViewer(item);
    }
}
