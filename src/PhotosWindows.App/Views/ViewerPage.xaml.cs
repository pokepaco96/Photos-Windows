using System.ComponentModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;

namespace PhotosWindows.App.Views;

public sealed partial class ViewerPage : Page
{
    public ViewerPage()
    {
        ViewModel = App.Services.GetRequiredService<ViewerViewModel>();
        InitializeComponent();
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Loaded += (_, _) => TakeFocus();
        // Clicking the photo (not focusable itself) keeps the viewer's shortcuts working. The ScrollViewer marks
        // pointer events handled, so listen to handled events too (UI run #17: a click left focus outside).
        Stage.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => TakeFocus()), handledEventsToo: true);
        Stage.AddHandler(TappedEvent, new TappedEventHandler((_, _) => TakeFocus()), handledEventsToo: true);
    }

    public ViewerViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        UpdateStageSize();
        _depth = Frame.BackStackDepth;
        var positions = App.Services.GetRequiredService<NavigationService>().ViewerPositions;
        var target = positions.Remove(_depth, out var left) && e.NavigationMode == NavigationMode.Back ? left : e.Parameter as ViewerNavigation;
        if (target is not null) await ViewModel.LoadAsync(target);
        TakeFocus();
    }

    /// <summary>
    /// Keyboard focus must be inside the viewer or its keys (arrows, Escape, F, I…) are never seen. Focus used to
    /// stay outside after opening from a click or returning from the editor: a Page is not a tab stop by default,
    /// so Focus() silently failed (UI run #15). The page is now a tab stop and takes focus once loaded.
    /// </summary>
    private void TakeFocus()
    {
        if (IsLoaded) Focus(FocusState.Programmatic);
    }

    /// <summary>Pages below this one in the back stack: the key of its saved position.</summary>
    private int _depth;

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        var navigation = App.Services.GetRequiredService<NavigationService>();
        if (e.NavigationMode != NavigationMode.Back) navigation.ViewerPositions[_depth] = ViewModel.Navigation;
        else if (ViewModel.Asset is { } shown) navigation.ReturnToAssetId = shown.Id;

        ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        ViewModel.Cancel();
        ViewModel.ExitFullScreen();
        StopVideo();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ViewerViewModel.VideoSource):
                StopVideo();
                if (ViewModel.VideoSource is { } uri) PlayVideo(uri);

                break;
            case nameof(ViewerViewModel.Image):
            case nameof(ViewerViewModel.ViewRotation):
                // A sharper version of the same photo (after zooming) keeps the current zoom and position.
                if (!(e.PropertyName == nameof(ViewerViewModel.Image) && ViewModel.PreserveView)) Zoomer.ChangeView(null, null, 1f, disableAnimation: true);
                FitImage();
                break;
        }
    }

    private void OnMediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args) =>
        DispatcherQueue.TryEnqueue(() => _ = App.Services.GetRequiredService<DialogService>().ShowMessageAsync(Loc.Get("Viewer_VideoErrorTitle"), Loc.Get("Viewer_VideoError")));

    /// <summary>A Live Photo's clip has finished: back to the photo (there was no way back but leaving it).</summary>
    private void OnMotionClipEnded(MediaPlayer sender, object args) => DispatcherQueue.TryEnqueue(ViewModel.EndMotionClip);

    /// <summary>The player of the video on screen; null when no video was played on this page.</summary>
    private MediaPlayer? _player;

    /// <summary>
    /// Plays a video with a player of our own whose system media controls (SystemMediaTransportControls) are off. With
    /// them on, the player updated them through a cross-process COM call on the UI thread; that call pumps messages,
    /// XAML ran re-entrantly in the middle of its own work and failed fast with E_UNEXPECTED (0xC000027B). Caught with a
    /// full dump during a viewer stress test (2026-11-22): XAML -> MediaPlayer -> MFMediaEngine -> MediaControl ->
    /// combase -> user32 message pump -> XAML. The in-viewer transport controls keep working.
    /// </summary>
    private void PlayVideo(Uri uri)
    {
        var player = new MediaPlayer { AutoPlay = true };
        player.CommandManager.IsEnabled = false;
        player.MediaFailed += OnMediaFailed;
        if (ViewModel.IsMotionClip) player.MediaEnded += OnMotionClipEnded;
        player.Source = MediaSource.CreateFromUri(uri);
        Player.SetMediaPlayer(player);
        _player = player;
    }

    /// <summary>
    /// Stops and releases the video player, if a video was played. Photos never touch the element: setting its Source,
    /// even to null, created and woke up its built-in player (with the system media controls) on every photo.
    /// </summary>
    private void StopVideo()
    {
        if (_player is not { } player) return;
        _player = null;
        player.MediaFailed -= OnMediaFailed;
        player.MediaEnded -= OnMotionClipEnded;
        player.Pause();
        Player.SetMediaPlayer(null);
        // Releasing the Media Foundation engine can take a while: not on the UI thread.
        _ = Task.Run(() =>
        {
            player.Source = null;
            player.Dispose();
        });
    }

    private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateStageSize();
        FitImage();
    }

    /// <summary>The viewer renders for the pixels the stage really has (window size × display scale), not a fixed 4K.</summary>
    private void UpdateStageSize()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var longSide = Math.Max(Stage.ActualWidth, Stage.ActualHeight) * scale;
        if (longSide > 0) ViewModel.StageLongSidePx = (int)Math.Ceiling(longSide);
    }

    private void OnZoomerViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        if (e.IsIntermediate) return;
        SettleAtOne();
        if (Zoomer.ZoomFactor > 1.05f) _ = ViewModel.EnsureResolutionAsync(Zoomer.ZoomFactor);
    }

    private bool _settling;

    /// <summary>
    /// The zoom-out animation sometimes ends at 1.0000001: the photo looks fitted, but the 0.0001 px left over made the
    /// viewer tell screen readers that it can still be scrolled (measured: 13 of 212 times). ChangeView answers
    /// true but ignores a change that small, so it goes through 1.001 (one pixel, one frame) and, when that step ends and
    /// raises ViewChanged again, to exactly 1. Tried once per zoom, so it can never go round in circles.
    /// </summary>
    private void SettleAtOne()
    {
        var zoom = Zoomer.ZoomFactor;
        if (zoom is <= 1f or >= 1.01f)
        {
            _settling = false;
        }
        else if (zoom >= 1.0005f)
        {
            Zoomer.ChangeView(0, 0, 1f, disableAnimation: true);
        }
        else if (!_settling)
        {
            _settling = true;
            Zoomer.ChangeView(null, null, 1.001f, disableAnimation: true);
        }
    }

    private void OnPhotoFailed(object sender, ExceptionRoutedEventArgs e) => ViewModel.OnImageFailed(e.ErrorMessage);

    private void OnPhotoOpened(object sender, RoutedEventArgs e)
    {
        FitImage();
        ViewModel.OnImageOpened();
    }

    /// <summary>
    /// At zoom 1 the photo fits the stage, centred. The Image gets the photo's fitted size (not the whole stage):
    /// with a stage-sized box, Stretch=Uniform drew the photo at the top of the box and left an empty band
    /// below it (UI run #12, Info pane open). Quarter-turn view rotation swaps the visual box.
    /// </summary>
    private void FitImage()
    {
        var w = Stage.ActualWidth;
        var h = Stage.ActualHeight;
        if (w <= 0 || h <= 0) return;
        var rotated = ViewModel.ViewRotation % 2 == 1;
        // Read the view model, not Photo.Source: x:Bind may not have pushed the new image yet when this runs from
        // PropertyChanged, which sized the next photo with the previous one's dimensions (UI run #14).
        var (iw, ih) = ViewModel.Image is BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } bitmap
            ? (bitmap.PixelWidth, (double)bitmap.PixelHeight)
            : (rotated ? h : w, rotated ? w : h);
        var (visualW, visualH) = rotated ? (ih, iw) : (iw, ih);
        var scale = Math.Min(w / visualW, h / visualH);
        var pw = iw * scale;
        var ph = ih * scale;
        Photo.Width = pw;
        Photo.Height = ph;
        // The layout slot is exactly the stage, so the (rotated) photo is centred and the zoom extent matches the stage.
        Photo.Margin = new Thickness((w - pw) / 2, (h - ph) / 2, (w - pw) / 2, (h - ph) / 2);
    }

    private void OnImageDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        var zoomed = Zoomer.ZoomFactor > 1.01f;
        if (zoomed)
        {
            Zoomer.ChangeView(null, null, 1f);
        }
        else
        {
            // Scroll offsets include the photo's centring margin.
            var p = e.GetPosition(Photo);
            var x = p.X + Photo.Margin.Left;
            var y = p.Y + Photo.Margin.Top;
            Zoomer.ChangeView(x * 2.5 - Zoomer.ViewportWidth / 2, y * 2.5 - Zoomer.ViewportHeight / 2, 2.5f);
        }
    }

    /// <summary>
    /// Arrow keys are taken before child controls see them: the photo's ScrollViewer consumed Left/Right, so they
    /// never reached <see cref="OnKeyDown"/> (UI run #14).
    /// When zoomed in, arrows keep panning the photo.
    /// </summary>
    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox or Slider) return; // typing, or seeking a video with the arrows
        var zoomed = Zoomer.ZoomFactor > 1.01f;
        switch (e.Key)
        {
            case VirtualKey.Left when !zoomed:
            case VirtualKey.Right when !zoomed:
                OnKeyDown(sender, e);
                break;
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        e.Handled = true;
        switch (e.Key)
        {
            case VirtualKey.Left: ViewModel.PreviousCommand.Execute(null); break;
            case VirtualKey.Right: ViewModel.NextCommand.Execute(null); break;
            case VirtualKey.F: ViewModel.ToggleFullScreenCommand.Execute(null); break;
            case VirtualKey.I: ViewModel.ToggleInfoCommand.Execute(null); break;
            case VirtualKey.E: ViewModel.EditCommand.Execute(null); break;
            case VirtualKey.R: ViewModel.RotateViewCommand.Execute(null); break;
            case VirtualKey.M: ViewModel.CompareCommand.Execute(null); break;
            case (VirtualKey)190: ViewModel.ToggleFavoriteCommand.Execute(null); break; // '.' key
            case VirtualKey.Delete: ViewModel.DeleteCommand.Execute(null); break;
            default: e.Handled = false; break; // Escape: see OnEscapeInvoked
        }
    }

    private void OnEscapeInvoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (FocusManager.GetFocusedElement(XamlRoot) is TextBox) return; // Escape while typing a keyword
        if (Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot).Count > 0) return; // a dialog or menu closes first
        args.Handled = true;
        if (App.Services.GetRequiredService<WindowContext>().IsFullScreen) ViewModel.ExitFullScreen();
        else if (Frame.CanGoBack) Frame.GoBack();
    }

    private void OnKeywordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        ViewModel.AddKeywordCommand.Execute(NewKeyword.Text);
        NewKeyword.Text = string.Empty;
        e.Handled = true;
    }

    private void OnRemoveKeyword(object sender, RoutedEventArgs e) => ViewModel.RemoveKeywordCommand.Execute((sender as FrameworkElement)?.Tag as string);
}
