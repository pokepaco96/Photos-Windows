using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Media;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Editing;
using PhotosWindows.Application.Organization;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;

namespace PhotosWindows.App.ViewModels;

public sealed record InfoRow(string Label, string Value)
{
    /// <summary>What a screen reader announces for the value: "Camera: QA Cam 1", not just "Camera".</summary>
    public string AccessibleText => $"{Label}: {Value}";
}

/// <summary>Full-screen-capable viewer for photos and videos with an information/inspector pane.</summary>
public sealed partial class ViewerViewModel(
    IAssetRepository assets,
    ILibraryContext context,
    EditingService editing,
    OrganizationService organization,
    ThumbnailService thumbnails,
    ImageLoader images,
    SelectionActions actions,
    NavigationService navigation,
    WindowContext window,
    PeopleCoordinator people,
    UndoHistory undo,
    UiThread ui,
    ILogger<ViewerViewModel> logger) : ObservableObject
{
    /// <summary>After this long without any image, the viewer says so instead of showing an endless spinner.</summary>
    private static readonly TimeSpan SlowLoadNotice = TimeSpan.FromSeconds(6);
    private long _loadId;

    /// <summary>
    /// Largest picture kept whole in memory (12 MP photos fit as they are). With more zoom on a bigger photo only the visible
    /// part is rendered, at full detail: see <see cref="UpdateDetailAsync"/>.
    /// </summary>
    private const int MaxViewerRenderSize = 4096;

    /// <summary>
    /// One full-quality viewer render at a time across the app. The slot is released when the render has really
    /// finished, not when the user navigates away, so fast navigation cannot pile up native decodes.
    /// </summary>
    private static readonly SemaphoreSlim RenderSlot = new(1, 1);

    /// <summary>The finished picture at full resolution (with its edits, unless the original is being shown).</summary>
    private (int Width, int Height) _finished;
    private EditRecipe _recipe = EditRecipe.Identity;
    private CancellationTokenSource? _detail;
    private int _detailLongSide;

    private string _stateWhenOpened = string.Empty;
    private int _shownLongSide;
    private IDisposable? _foreground;
    private CancellationTokenSource? _idle;

    /// <summary>Long side of the stage in physical pixels, set by the page (window size × display scale).</summary>
    public int StageLongSidePx { get; set; } = 1920;

    /// <summary>True while an image change only raises quality (zoom); the page keeps the current zoom and scroll.</summary>
    public bool PreserveView { get; private set; }
    private IReadOnlyList<long> _ids = [];
    private CancellationTokenSource? _cts;

    public ObservableCollection<InfoRow> Details { get; } = [];
    public ObservableCollection<string> Keywords { get; } = [];

    [ObservableProperty] public partial int Index { get; set; }
    [ObservableProperty] public partial string Position { get; set; } = string.Empty;
    [ObservableProperty] public partial Asset? Asset { get; set; }
    [ObservableProperty] public partial ImageSource? Image { get; set; }

    /// <summary>The visible part of a big photo at full detail, drawn over <see cref="Image"/>; null when that one is enough.</summary>
    [ObservableProperty] public partial ImageSource? Detail { get; set; }

    /// <summary>Where <see cref="Detail"/> goes, as fractions of the picture.</summary>
    public NormalizedRect DetailBounds { get; private set; }

    /// <summary>For screen readers and tests: how much of the photo's own detail is on screen, once zoomed in.</summary>
    [ObservableProperty] public partial string DetailText { get; set; } = string.Empty;
    [ObservableProperty] public partial Uri? VideoSource { get; set; }
    [ObservableProperty] public partial bool IsVideo { get; set; }
    [ObservableProperty] public partial bool IsPhoto { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool HasError { get; set; }

    /// <summary>What the viewer is doing now ("Loading photo…", "Improving quality…"); empty when idle.</summary>
    [ObservableProperty] public partial string LoadingMessage { get; set; } = string.Empty;

    /// <summary>
    /// Machine-readable state of the current load, exposed to UI Automation: Loading, Preview, Ready, Error,
    /// Unavailable or Cancelled. Every load ends in Preview/Ready (an image is shown), Error or Unavailable.
    /// </summary>
    [ObservableProperty] public partial string LoadState { get; set; } = string.Empty;
    [ObservableProperty] public partial string ErrorMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsInfoOpen { get; set; }
    [ObservableProperty] public partial bool IsFavorite { get; set; }
    [ObservableProperty] public partial bool HasEdits { get; set; }
    [ObservableProperty] public partial bool ShowingOriginal { get; set; }
    [ObservableProperty] public partial bool HasLiveVideo { get; set; }
    [ObservableProperty] public partial int ViewRotation { get; set; }
    [ObservableProperty] public partial string EditTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string EditDescription { get; set; } = string.Empty;
    [ObservableProperty] public partial double Rating { get; set; }
    [ObservableProperty] public partial string AlbumsText { get; set; } = string.Empty;

    /// <summary>People in the photo (only when People is on); the user's names, never guesses.</summary>
    [ObservableProperty] public partial bool ShowPeople { get; set; }
    [ObservableProperty] public partial string PeopleText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsExcludedFromPeople { get; set; }
    [ObservableProperty] public partial bool CanGoPrevious { get; set; }
    [ObservableProperty] public partial bool CanGoNext { get; set; }

    public double RotationAngle => ViewRotation * 90;

    partial void OnViewRotationChanged(int value) => OnPropertyChanged(nameof(RotationAngle));

    /// <summary>What is being viewed now, to come back to it.</summary>
    public ViewerNavigation Navigation => new(_ids, Index);

    public Task LoadAsync(ViewerNavigation target)
    {
        undo.Undone -= OnUndone;
        undo.Undone += OnUndone;
        _ids = target.Ids;
        return ShowAsync(Math.Clamp(target.Index, 0, Math.Max(0, _ids.Count - 1)));
    }

    private async Task ShowAsync(int index)
    {
        if (_ids.Count == 0) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        var forward = index >= Index;
        // The photo being prepared in advance is the one to show: let it go on. Any other is no longer wanted.
        if (_prefetching != _ids[index]) _prefetch?.Cancel();
        var prepared = TakePrepared(_ids[index]);
        var loadId = ++_loadId;
        var timing = new LoadTiming(loadId);
        Index = index;
        Position = Loc.Format("Viewer_Position", index + 1, _ids.Count);
        CanGoPrevious = index > 0;
        CanGoNext = index < _ids.Count - 1;
        IsLoading = true;
        HasError = false;
        LoadState = "Loading";
        LoadingMessage = Loc.Get("Viewer_LoadingPhoto");
        ShowingOriginal = false;
        ViewRotation = 0;
        IsMotionClip = false;
        VideoSource = null;
        _shownLongSide = 0;
        ClearDetail();
        SetImage(null, string.Empty); // never leave the previous photo on screen as if it were this one
        HoldForeground();
        WatchForSlowLoadAsync(loadId, cts.Token).Forget();
        try
        {
            var asset = await assets.GetAsync(_ids[index], cts.Token);
            timing.Mark("asset");
            if (asset is null || cts.IsCancellationRequested) return;
            Asset = asset;
            IsVideo = asset.MediaType == MediaType.Video;
            IsPhoto = !IsVideo;
            IsFavorite = asset.IsFavorite;
            HasEdits = asset.HasEdits;
            HasLiveVideo = asset.HasLiveVideo;
            // At once, not with the rest of the details after the picture: until then the boxes showed the previous
            // photo's title and rating, and saving wrote them on this one.
            EditTitle = asset.Title ?? string.Empty;
            EditDescription = asset.Description ?? string.Empty;
            Rating = asset.Rating == 0 ? -1 : asset.Rating;
            timing.Format = asset.Format;
            _recipe = asset.HasEdits ? await editing.GetRecipeAsync(asset.Id, cts.Token) : EditRecipe.Identity;
            _finished = _recipe.OutputSize(asset.DisplaySize.Width, asset.DisplaySize.Height);

            // 1. Whatever is already cached, best first: no decoding at all.
            if (IsPhoto)
            {
                if (prepared is not null)
                {
                    _shownLongSide = (int)ThumbnailSize.Large;
                    SetImage(prepared.Source, "Preview", prepared.Size);
                    prepared = null; // on screen: no longer ours to release
                    timing.Mark("prepared");
                }
                else if (await TryShowCachedAsync(asset, ThumbnailSize.Large, cts.Token)) timing.Mark("large-cached");
                else if (await TryShowCachedAsync(asset, ThumbnailSize.Small, cts.Token)) timing.Mark("small-cached");
            }

            var original = await editing.ResolveOriginalAsync(asset.Id, cts.Token);
            timing.Mark("resolve");
            if (original is null)
            {
                ShowError(Loc.Get("Viewer_Unavailable"), "Unavailable");
                await LoadInspectorAsync(asset, cts.Token);
                return;
            }

            if (IsVideo)
            {
                SetImage(null, string.Empty);
                VideoSource = new Uri(original);
                LoadState = "Ready";
                await LoadInspectorAsync(asset, cts.Token);
                return;
            }

            // 2. Without a large preview, make one on the viewer's own lane. It is decoded once and, when the window
            //    does not need more than 2048 px, it is also the final image: no second full decode of the original.
            var target = TargetLongSide(1.0);
            if (_shownLongSide < (int)ThumbnailSize.Large)
            {
                LoadingMessage = Loc.Get(IsHeif(asset) ? "Viewer_DecodingHeic" : "Viewer_LoadingPreview");
                var largeTask = thumbnails.OpenLargeAsync(asset.Id, cts.Token);
                if (Image is null)
                {
                    // Nothing cached at all: ask for the grid-size thumbnail on the viewer's second slot at the same time.
                    // It is ready long before the 2048 px preview (HEIC: embedded thumbnail, JPEG: 1/8 scaled decode), so
                    // the stage shows the photo at once instead of staying black; it also fills the grid cache.
                    await ShowQuickPreviewAsync(asset, largeTask, cts.Token);
                    if (Image is not null) timing.Mark("small");
                }

                var large = await largeTask;
                timing.Mark("large");
                var state = target <= (int)ThumbnailSize.Large ? "Ready" : "Preview";
                if (large?.Pixels is { } pixels) await ShowPixelsAsync(pixels, (int)ThumbnailSize.Large, state, cts.Token);
                else if (large is not null) await ShowCachedAsync(large, (int)ThumbnailSize.Large, state, cts.Token);
                else if (Image is null) throw new MediaDecodeException(Loc.Get(IsHeif(asset) ? "Viewer_HeicFailed" : "Viewer_LoadFailed"));
            }
            else if (target <= _shownLongSide)
            {
                _stateWhenOpened = "Ready";
                if (Image is not null && LoadState == "Preview") LoadState = "Ready";
            }

            // 3. The inspector loads after the first image.
            await LoadInspectorAsync(asset, cts.Token);
            timing.Mark("inspector");

            // 4. Full quality only when the window really needs more pixels than the preview has.
            if (target > _shownLongSide)
            {
                LoadingMessage = Loc.Get("Viewer_ImprovingQuality");
                await RenderAsync(asset, target, preserveView: false, cts.Token);
                timing.Mark("render");
            }
        }
        catch (OperationCanceledException)
        {
            // Navigated to another item; that load owns the state now.
            timing.Outcome = "cancelled";
        }
        catch (MediaDecodeException ex)
        {
            ShowError(ex.Message, Image is null ? "Error" : "Preview");
            timing.Outcome = "decode-error";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException
                                       or System.Runtime.InteropServices.ExternalException or OutOfMemoryException or TimeoutException)
        {
            logger.LogWarning(ex, "Viewer load {LoadId} failed", loadId);
            ShowError(Loc.Get(ex is OutOfMemoryException ? "Viewer_OutOfMemory" : "Viewer_LoadFailed"), Image is null ? "Error" : "Preview");
            timing.Outcome = "error";
        }
        finally
        {
            prepared?.Release();
            if (_cts == cts)
            {
                IsLoading = false;
                LoadingMessage = string.Empty;
                if (LoadState == "Loading" && Image is null) LoadState = "Error";
                ReleaseForegroundWhenIdle();
                PrepareNext(forward ? index + 1 : index - 1);
            }

            timing.Log(logger, Asset, thumbnails.Stats);
        }
    }

    private CancellationTokenSource? _prefetch;
    private long? _prefetching;
    private PreparedPicture? _prepared;

    /// <summary>The next photo, decoded and ready to be put on screen.</summary>
    private sealed record PreparedPicture(long AssetId, ImageSource Source, (int Width, int Height) Size)
    {
        public void Release() => (Source as IDisposable)?.Dispose();
    }

    /// <summary>The prepared picture if it is of this photo. One of another photo is released.</summary>
    private PreparedPicture? TakePrepared(long assetId)
    {
        var prepared = _prepared;
        _prepared = null;
        if (prepared?.AssetId == assetId) return prepared;
        prepared?.Release();
        return null;
    }

    /// <summary>
    /// Prepares the photo the user will probably see next (the following one in the direction they are going) once they
    /// stop on this one, so it appears at once. One photo, on the viewer's second slot, and not when memory is short.
    /// </summary>
    private void PrepareNext(int index)
    {
        _prefetch?.Cancel();
        _prefetching = null;
        if (index < 0 || index >= _ids.Count) return;
        var cts = _prefetch = new CancellationTokenSource();
        PrepareAsync(_ids[index], cts.Token).Forget();
    }

    private async Task PrepareAsync(long assetId, CancellationToken ct)
    {
        try
        {
            await Task.Delay(300, ct);
            var memory = GC.GetGCMemoryInfo();
            if (memory.MemoryLoadBytes > memory.HighMemoryLoadThresholdBytes) return;
            var asset = await assets.GetAsync(assetId, ct);
            if (asset is not { MediaType: MediaType.Photo, IsInTrash: false }) return;
            _prefetching = assetId;
            var large = await thumbnails.OpenLargeAsync(assetId, ct);
            PreparedPicture? prepared = null;
            if (large?.Pixels is { } pixels) prepared = new PreparedPicture(assetId, await ImageLoader.FromPixelsAsync(pixels), (pixels.Width, pixels.Height));
            else if (large is not null && await images.FromCacheAsync(large, 0, ct) is { } bitmap) prepared = new PreparedPicture(assetId, bitmap, (bitmap.PixelWidth, bitmap.PixelHeight));
            if (ct.IsCancellationRequested || _ids[Index] == assetId)
            {
                prepared?.Release(); // the user went on, or is looking at it already
                return;
            }

            TakePrepared(assetId)?.Release();
            _prepared = prepared;
        }
        catch (OperationCanceledException)
        {
            // The user went somewhere else.
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "The next photo could not be prepared; it will load when it is opened");
        }
        finally
        {
            if (_prefetching == assetId) _prefetching = null;
        }
    }

    private static bool IsHeif(Asset asset) => asset.Format.Contains("HEI", StringComparison.OrdinalIgnoreCase);

    /// <summary>Long side of the picture in its own pixels; 0 when its size is not known.</summary>
    public int FinishedLongSide => Math.Max(_finished.Width, _finished.Height) is > 1 and var longSide ? longSide : 0;

    /// <summary>Pixels the stage needs at this zoom, never more than the picture has.</summary>
    private int NeededLongSide(double zoom)
    {
        var needed = (int)Math.Ceiling(Math.Max(320, StageLongSidePx) * Math.Max(1, zoom));
        return FinishedLongSide > 0 ? Math.Min(needed, FinishedLongSide) : needed;
    }

    /// <summary>The same, up to the largest picture that is kept whole.</summary>
    private int TargetLongSide(double zoom) => Math.Min(NeededLongSide(zoom), MaxViewerRenderSize);

    /// <summary>
    /// Called by the page when the zoom or the position settles: shows <paramref name="visible"/> (fractions of the picture)
    /// with all the detail the screen can show, up to one photo pixel per screen pixel. A margin around it is rendered too,
    /// so small moves need nothing.
    /// </summary>
    public async Task UpdateDetailAsync(NormalizedRect visible, double zoom)
    {
        if (Asset is not { MediaType: MediaType.Photo } asset || Image is null) return;
        var needed = NeededLongSide(zoom);
        if (needed <= Math.Max(_shownLongSide, MaxViewerRenderSize) * 1.1)
        {
            ClearDetail();
            return;
        }

        var shown = DetailBounds;
        if (Detail is not null && _detailLongSide >= needed * 0.95 && visible.X >= shown.X - 1e-3 && visible.Y >= shown.Y - 1e-3
            && visible.X + visible.Width <= shown.X + shown.Width + 1e-3 && visible.Y + visible.Height <= shown.Y + shown.Height + 1e-3) return;

        _detail?.Cancel();
        var cts = _detail = new CancellationTokenSource();
        var ct = cts.Token;
        var recipe = ShowingOriginal ? EditRecipe.Identity : _recipe;
        var region = WithMargin(visible, needed);
        try
        {
            await RenderSlot.WaitAsync(ct);
            Task<RasterImage?> running;
            try
            {
                running = Task.Run(() =>
                {
                    using (HeavyDecodeGate.Use(DecodePriority.Viewer)) return editing.RenderRegionAsync(asset.Id, recipe, region, needed, ct);
                }, CancellationToken.None);
            }
            catch
            {
                RenderSlot.Release();
                throw;
            }

            _ = running.ContinueWith(_ => RenderSlot.Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            if (await running.WaitAsync(ct) is not { } pixels) return;
            var bitmap = await ImageLoader.FromPixelsAsync(pixels);
            if (ct.IsCancellationRequested)
            {
                bitmap.Dispose();
                return;
            }

            var old = Detail as IDisposable;
            DetailBounds = region;
            _detailLongSide = needed;
            Detail = bitmap;
            DetailText = Loc.Format("Viewer_DetailShown", Math.Round(100.0 * needed / Math.Max(1, FinishedLongSide)));
            old?.Dispose();
        }
        catch (OperationCanceledException)
        {
            // Moved on, or another photo.
        }
        catch (Exception ex) when (ex is MediaDecodeException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            logger.LogInformation(ex, "Full detail is not available; the photo stays as it is");
        }
    }

    /// <summary>
    /// A quarter more on each side, unless that would be too much memory (a 4K window: 12 MP at most). Its edges are whole
    /// pixels of the picture: with a fraction, the part was stretched by up to one pixel and fine lines blurred in bands.
    /// </summary>
    private NormalizedRect WithMargin(NormalizedRect visible, int longSide)
    {
        var scale = longSide / (double)Math.Max(1, FinishedLongSide);
        var (width, height) = (Math.Max(1, Math.Round(_finished.Width * scale)), Math.Max(1, Math.Round(_finished.Height * scale)));
        var pixels = visible.Width * width * visible.Height * height;
        var margin = Math.Clamp((Math.Sqrt(12_000_000 / Math.Max(1, pixels)) - 1) / 2, 0.02, 0.25);
        var x = Math.Floor(Math.Max(0, visible.X - visible.Width * margin) * width) / width;
        var y = Math.Floor(Math.Max(0, visible.Y - visible.Height * margin) * height) / height;
        var right = Math.Ceiling(Math.Min(1, visible.X + visible.Width * (1 + margin)) * width) / width;
        var bottom = Math.Ceiling(Math.Min(1, visible.Y + visible.Height * (1 + margin)) * height) / height;
        return new NormalizedRect(x, y, right - x, bottom - y);
    }

    /// <summary>Back to the whole picture; the pixels of the part are released.</summary>
    public void ClearDetail()
    {
        _detail?.Cancel();
        _detail = null;
        if (Detail is null) return;
        var old = Detail as IDisposable;
        Detail = null;
        DetailText = string.Empty;
        _detailLongSide = 0;
        old?.Dispose();
    }

    /// <summary>Called by the page when the user zooms: loads more pixels if the shown image is too small.</summary>
    public async Task EnsureResolutionAsync(double zoom)
    {
        if (Asset is not { MediaType: MediaType.Photo } asset || IsLoading || _cts is not { } cts) return;
        var target = TargetLongSide(zoom);
        if (target <= _shownLongSide * 1.1) return;
        IsLoading = true;
        LoadingMessage = Loc.Get("Viewer_ImprovingQuality");
        try
        {
            await RenderAsync(asset, target, preserveView: true, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // navigated away
        }
        catch (Exception ex) when (ex is MediaDecodeException or IOException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            logger.LogInformation(ex, "Higher-resolution render failed; keeping the current image");
        }
        finally
        {
            if (_cts == cts)
            {
                IsLoading = false;
                LoadingMessage = string.Empty;
            }
        }
    }

    /// <summary>
    /// Generates the small thumbnail and shows it, unless the large preview is ready first. Failures are ignored: the
    /// large preview (or its error) decides what the viewer ends with.
    /// </summary>
    private async Task ShowQuickPreviewAsync(Asset asset, Task largeTask, CancellationToken ct)
    {
        if (IsHeif(asset))
        {
            // HEIC: only the embedded thumbnail (~30 ms, no worker slot). Making the small thumbnail would mean a second
            // full HEVC decode next to the large one for photos without an embedded thumbnail (1–2 GB each, measured).
            try
            {
                var bytes = await thumbnails.TryEmbeddedPreviewAsync(asset.Id, ct);
                if (bytes is null || largeTask.IsCompleted) return;
                var bitmap = await ImageLoader.FromBytesAsync(bytes, 0);
                ct.ThrowIfCancellationRequested();
                if (bitmap is not null && !largeTask.IsCompleted)
                {
                    _shownLongSide = (int)ThumbnailSize.Small;
                    SetImage(bitmap, "Preview");
                }
            }
            catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.ExternalException)
            {
                logger.LogDebug(ex, "Embedded preview could not be shown");
            }

            return;
        }

        var smallTask = thumbnails.GetOrCreateAsync(asset.Id, ThumbnailSize.Small, ThumbnailPriority.Viewer, ct);
        try
        {
            if (await Task.WhenAny(smallTask, largeTask) != smallTask) return;
            var small = await smallTask;
            if (small is not null && !largeTask.IsCompleted) await ShowCachedAsync(small, (int)ThumbnailSize.Small, "Preview", ct);
        }
        catch (Exception ex) when (ex is MediaDecodeException or IOException or System.Runtime.InteropServices.ExternalException)
        {
            logger.LogDebug(ex, "Quick preview not available");
        }
        finally
        {
            // Never leave a faulted task unobserved.
            _ = smallTask.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>Shows a cached thumbnail if it exists, without generating anything. True when an image was shown.</summary>
    private async Task<bool> TryShowCachedAsync(Asset asset, ThumbnailSize size, CancellationToken ct)
    {
        var picture = await thumbnails.TryGetCachedAsync(asset.Id, size, ct);
        if (picture is null) return false;
        try
        {
            return await ShowCachedAsync(picture, (int)size, "Preview", ct);
        }
        catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.ExternalException)
        {
            // Damaged in the cache: removed so the next step regenerates it once.
            logger.LogDebug(ex, "Cached thumbnail could not be shown");
            await thumbnails.DiscardAsync(asset.Uid, size);
            return false;
        }
    }

    private async Task<bool> ShowCachedAsync(CachedPicture picture, int longSide, string state, CancellationToken ct)
    {
        var bitmap = await images.FromCacheAsync(picture, 0, ct);
        ct.ThrowIfCancellationRequested();
        if (bitmap is null) return false;
        _shownLongSide = longSide;
        SetImage(bitmap, state);
        return true;
    }

    private async Task ShowPixelsAsync(RasterImage pixels, int longSide, string state, CancellationToken ct, bool preserveView = false)
    {
        var bitmap = await ImageLoader.FromPixelsAsync(pixels);
        if (ct.IsCancellationRequested)
        {
            bitmap.Dispose();
            ct.ThrowIfCancellationRequested();
        }

        _shownLongSide = longSide;
        PreserveView = preserveView;
        try
        {
            SetImage(bitmap, state, (pixels.Width, pixels.Height));
        }
        finally
        {
            PreserveView = false;
        }
    }

    /// <summary>
    /// The state applies only once WinUI has decoded the image: a bitmap that already has pixels (SetSourceAsync has
    /// finished, or it was made from pixels, and then <paramref name="size"/> says how many) counts at once — WinUI does not
    /// raise ImageOpened for those (UI run #56) — otherwise ImageOpened does. A source that is set but not decoded never
    /// counts as shown.
    /// </summary>
    private void SetImage(ImageSource? image, string stateWhenOpened, (int Width, int Height)? size = null)
    {
        _stateWhenOpened = stateWhenOpened;
        ImageSize = size ?? (image is Microsoft.UI.Xaml.Media.Imaging.BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } bitmap ? (bitmap.PixelWidth, bitmap.PixelHeight) : null);
        var old = Image;
        Image = image;
        if (old != image) (old as IDisposable)?.Dispose(); // its pixels are not freed until much later otherwise
        if (ImageSize is not null) ApplyOpenedState();
    }

    /// <summary>Pixels of <see cref="Image"/>; null when there is none or it is not decoded yet.</summary>
    public (int Width, int Height)? ImageSize { get; private set; }

    private void ApplyOpenedState()
    {
        if (_stateWhenOpened.Length > 0 && LoadState is "Loading" or "Preview") LoadState = _stateWhenOpened;
    }

    private async Task RenderAsync(Asset asset, int longSide, bool preserveView, CancellationToken ct)
    {
        var recipe = ShowingOriginal ? EditRecipe.Identity : await editing.GetRecipeAsync(asset.Id, ct);

        // Wait for the app-wide render slot; the slot is given back only when the render has really finished.
        await RenderSlot.WaitAsync(ct);
        Task<RasterImage?> running;
        try
        {
            // Off the UI thread: the catalog lookups and the WIC StorageFile call must not run (and pump) on it.
            // Viewer priority at the process-wide limit on heavy (HEIF/AVIF) decodes.
            running = Task.Run(() =>
            {
                using (HeavyDecodeGate.Use(DecodePriority.Viewer)) return editing.RenderFromOriginalAsync(asset.Id, recipe, longSide, ct);
            }, CancellationToken.None);
        }
        catch
        {
            RenderSlot.Release();
            throw;
        }

        _ = running.ContinueWith(_ => RenderSlot.Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var rendered = await running.WaitAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (rendered is null)
        {
            // Keep whatever preview is on screen; say that full quality is not available.
            ShowError(Loc.Get("Viewer_LoadFailed"), Image is null ? "Error" : "Preview");
            return;
        }

        await ShowPixelsAsync(rendered, longSide, "Ready", ct, preserveView);
    }

    /// <summary>Background thumbnail work yields while the viewer loads and for a few seconds after (the user may go on).</summary>
    private void HoldForeground()
    {
        _idle?.Cancel();
        _foreground ??= thumbnails.BeginForeground();
    }

    private void ReleaseForegroundWhenIdle()
    {
        _idle?.Cancel();
        var idle = _idle = new CancellationTokenSource();
        ReleaseLaterAsync(idle.Token).Forget();
    }

    private async Task ReleaseLaterAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        _foreground?.Dispose();
        _foreground = null;
    }

    /// <summary>If nothing is on screen after a few seconds, say so (the load keeps going and can still finish).</summary>
    private async Task WatchForSlowLoadAsync(long loadId, CancellationToken ct)
    {
        try
        {
            await Task.Delay(SlowLoadNotice, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        ui.Post(() =>
        {
            if (loadId != _loadId || !IsLoading) return;
            var stats = thumbnails.Stats;
            LoadingMessage = Image is not null ? Loc.Get("Viewer_ImprovingQuality")
                : stats.DecodesPastTimeout > 0 ? Loc.Get("Viewer_DecoderSlow")
                : Loc.Get("Viewer_SlowLoad");
            logger.LogWarning("Viewer load {LoadId} still running after {Seconds} s (image shown: {Shown}; {Stats})", loadId, SlowLoadNotice.TotalSeconds, Image is not null, stats);
        });
    }

    /// <summary>Called by the page when the Image element has decoded and shown its source.</summary>
    public void OnImageOpened()
    {
        ApplyOpenedState();
        logger.LogDebug("Viewer load {LoadId}: image opened ({State})", _loadId, LoadState);
    }

    /// <summary>Called by the page when WinUI could not show the image source.</summary>
    public void OnImageFailed(string message)
    {
        logger.LogWarning("Viewer load {LoadId}: image failed to open ({Message})", _loadId, message);
        ShowError(Loc.Get("Viewer_LoadFailed"), "Error");
    }

    [RelayCommand]
    private Task RetryAsync() => ShowAsync(Index);

    /// <summary>Monotonic per-stage timings for one load, written to the local log. No paths or names.</summary>
    private sealed class LoadTiming(long id)
    {
        private readonly System.Diagnostics.Stopwatch _sw = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<string> _marks = [];

        public string Outcome { get; set; } = "completed";

        public string? Format { get; set; }

        public void Mark(string stage) => _marks.Add($"{stage}={_sw.ElapsedMilliseconds}ms");

        public void Log(ILogger logger, Asset? asset, ThumbnailStats stats) => logger.LogInformation(
            "Viewer load {LoadId} {Outcome} in {Ms} ms: {Stages} (asset {AssetId}, {Format}, {Bytes} bytes, {Width}x{Height}, edited {Edited}; {Stats})",
            id, Outcome, _sw.ElapsedMilliseconds, string.Join(", ", _marks), asset?.Id, asset?.Format, asset?.FileSize, asset?.PixelWidth, asset?.PixelHeight, asset?.HasEdits, stats);
    }

    private void ShowError(string message, string state = "Error")
    {
        HasError = true;
        ErrorMessage = message;
        LoadState = state;
    }

    private async Task LoadInspectorAsync(Asset asset, CancellationToken ct)
    {
        // Read first, then shown in one go: two loads in a row used to add the keywords of both.
        var keywords = await organization.GetKeywordsForAsync(asset.Id, ct);
        ct.ThrowIfCancellationRequested();
        Keywords.Clear();
        foreach (var k in keywords) Keywords.Add(k);
        var albums = await organization.GetAlbumsContainingAsync(asset.Id, ct);
        AlbumsText = albums.Count == 0 ? Loc.Get("Info_NoAlbums") : string.Join(", ", albums.Select(a => a.Name));
        await LoadPeopleAsync(asset, ct);

        var culture = CultureInfo.CurrentCulture;
        var file = await assets.GetOriginalFileAsync(asset.Id, ct);
        ct.ThrowIfCancellationRequested();
        Details.Clear();
        void Add(string key, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value)) Details.Add(new InfoRow(Loc.Get(key), value));
        }

        Add("Info_FileName", asset.FileName);
        var date = asset.CaptureDate.LocalDateTime.ToString("F", culture);
        if (asset.CaptureDate.UtcOffset is { } off) date += $" (UTC{(off < TimeSpan.Zero ? "-" : "+")}{off:hh\\:mm})";
        Add("Info_Captured", date + " · " + Loc.Get("DateSource_" + asset.CaptureDate.Source));
        Add("Info_Imported", asset.ImportedUtc.ToLocalTime().ToString("g", culture));
        var (w, h) = asset.DisplaySize;
        Add("Info_Dimensions", w > 0 ? $"{w} × {h} ({w * (double)h / 1_000_000:0.#} MP)" : null);
        Add("Info_Format", $"{asset.Format} · {SelectionActions.FormatBytes(asset.FileSize)}");
        if (asset.Duration is { } d) Add("Info_Duration", d.ToString(@"h\:mm\:ss", culture));
        Add("Info_Camera", asset.Camera.DisplayName);
        Add("Info_Lens", asset.Camera.Lens);
        var exposure = new List<string>();
        if (asset.Camera.FNumber is { } f) exposure.Add($"ƒ/{f:0.#}");
        if (asset.Camera.ExposureTimeSeconds is { } t) exposure.Add(t < 1 ? $"1/{Math.Round(1 / t)} s" : $"{t:0.#} s");
        if (asset.Camera.Iso is { } iso) exposure.Add($"ISO {iso}");
        if (asset.Camera.FocalLengthMm is { } fl) exposure.Add($"{fl:0} mm");
        Add("Info_Exposure", string.Join("  ", exposure));
        if (asset.Location is { } loc)
        {
            Add("Info_Location", string.Create(culture, $"{loc.Latitude:0.00000}, {loc.Longitude:0.00000}") + (loc.Altitude is { } alt ? string.Create(culture, $" · {alt:0} m") : string.Empty));
        }

        if (file is not null)
        {
            Add("Info_Storage", file.StorageMode == StorageMode.Managed ? Loc.Get("Info_StorageManaged") : Loc.Get("Info_StorageReferenced"));
            Add("Info_Path", context.Current?.Resolve(file));
            if (!file.IsAvailable) Add("Info_Status", Loc.Get("Viewer_Unavailable"));
        }
    }

    // Concurrent: a command that is running disables its button, so "next" could not be clicked while a photo loaded.
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task NextAsync() => CanGoNext ? ShowAsync(Index + 1) : Task.CompletedTask;

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task PreviousAsync() => CanGoPrevious ? ShowAsync(Index - 1) : Task.CompletedTask;

    [RelayCommand]
    private void RotateView() => ViewRotation = (ViewRotation + 1) % 4;

    [RelayCommand]
    private void ToggleInfo() => IsInfoOpen = !IsInfoOpen;

    [RelayCommand]
    private void ToggleFullScreen() => window.SetFullScreen(!window.IsFullScreen);

    public void ExitFullScreen()
    {
        if (window.IsFullScreen) window.SetFullScreen(false);
    }

    [RelayCommand]
    private async Task ToggleFavoriteAsync()
    {
        if (Asset is null) return;
        IsFavorite = !IsFavorite;
        await actions.SetFavoriteAsync([Asset.Id], IsFavorite);
    }

    /// <summary>Shows the unedited original (or back to the edit) without changing anything.</summary>
    [RelayCommand]
    private async Task CompareAsync()
    {
        if (Asset is not { } asset || !HasEdits) return;
        ShowingOriginal = !ShowingOriginal;
        ClearDetail();
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        IsLoading = true;
        try
        {
            _finished = (ShowingOriginal ? EditRecipe.Identity : _recipe).OutputSize(asset.DisplaySize.Width, asset.DisplaySize.Height);
            await RenderAsync(asset, TargetLongSide(1.0), preserveView: true, cts.Token);
        }
        catch (OperationCanceledException)
        {
            // superseded
        }
        catch (Exception ex) when (ex is MediaDecodeException or IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException or OutOfMemoryException)
        {
            logger.LogWarning(ex, "The comparison could not be shown");
            if (_cts == cts)
            {
                ShowingOriginal = !ShowingOriginal; // what is on screen has not changed
                _finished = (ShowingOriginal ? EditRecipe.Identity : _recipe).OutputSize(asset.DisplaySize.Width, asset.DisplaySize.Height);
                ShowError(Loc.Get("Viewer_LoadFailed"), "Preview");
            }
        }
        finally
        {
            // This may have replaced a load that was still running: end the "user is waiting" state it held, or the
            // background thumbnails stayed stopped for as long as this photo was open.
            if (_cts == cts)
            {
                IsLoading = false;
                LoadingMessage = string.Empty;
                ReleaseForegroundWhenIdle();
            }
        }
    }

    [RelayCommand]
    private async Task PlayLiveVideoAsync()
    {
        if (Asset is null || context.Current is not { } library) return;
        var files = await assets.GetFilesAsync(Asset.Id, CancellationToken.None);
        var live = files.FirstOrDefault(f => f.Role == FileRole.LiveVideo);
        if (live is null) return;
        var path = library.Resolve(live);
        if (File.Exists(path))
        {
            IsMotionClip = true;
            IsVideo = true;
            VideoSource = null; // playing it again: the same address would not count as a change
            VideoSource = new Uri(path);
        }
    }

    /// <summary>The video on screen is the clip of a Live Photo; the photo comes back when it ends.</summary>
    public bool IsMotionClip { get; private set; }

    public void EndMotionClip()
    {
        if (!IsMotionClip) return;
        IsMotionClip = false;
        VideoSource = null;
        IsVideo = false;
    }

    [RelayCommand]
    private void Edit()
    {
        if (Asset is { MediaType: MediaType.Photo } a && !HasError) navigation.ToEditor(a.Id);
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        if (Asset is null) return;
        if (Asset.IsInTrash) return;
        if (!await actions.MoveToTrashAsync([Asset.Id])) return;
        var remaining = _ids.Where(id => id != Asset.Id).ToList();
        if (remaining.Count == 0)
        {
            navigation.GoBack();
            return;
        }

        _deleted.Push((Asset.Id, Index));
        _ids = remaining;
        await ShowAsync(Math.Min(Index, remaining.Count - 1));
    }

    /// <summary>Photos deleted from this viewer and where they were, to show them again if that is undone.</summary>
    private readonly Stack<(long Id, int Index)> _deleted = new();

    /// <summary>Something was undone while the viewer is open: what it shows of it changes too.</summary>
    private void OnUndone(object? sender, UndoResult result) => ui.Post(() =>
    {
        if (result.Count == 0) return;
        switch (result.Change.Kind)
        {
            case UndoableKind.Favorite or UndoableKind.Unfavorite when Asset is { } shown && result.Change.Ids.Contains(shown.Id):
                IsFavorite = result.Change.Kind == UndoableKind.Unfavorite;
                break;
            case UndoableKind.CaptureDate when Asset is { } shown && result.Change.Ids.Contains(shown.Id):
                ShowAsync(Index).Forget();
                break;
            case UndoableKind.Trash when _deleted.TryPeek(out var last) && result.Change.Ids.Contains(last.Id):
                _deleted.Pop();
                var ids = _ids.ToList();
                var index = Math.Min(last.Index, ids.Count);
                ids.Insert(index, last.Id);
                _ids = ids;
                ShowAsync(index).Forget();
                break;
        }
    });

    [RelayCommand] private Task ExportAsync() => Asset is null ? Task.CompletedTask : actions.ExportAsync([Asset.Id]);

    [RelayCommand] private Task AddToAlbumAsync() => Asset is null ? Task.CompletedTask : actions.AddToAlbumAsync([Asset.Id]);

    [RelayCommand]
    private async Task SaveDetailsAsync()
    {
        if (Asset is null) return;
        await organization.UpdateDetailsAsync(Asset.Id, new AssetDetailsUpdate(EditTitle, EditDescription, Rating < 0 ? 0 : (int)Rating, null), CancellationToken.None);
    }

    [RelayCommand]
    private async Task ChangeDateAsync()
    {
        if (Asset is { } asset && await actions.ChangeDateAsync([asset.Id])) await ShowAsync(Index);
    }

    [RelayCommand]
    private async Task AddKeywordAsync(string? keyword)
    {
        if (Asset is null || string.IsNullOrWhiteSpace(keyword)) return;
        await organization.AddKeywordsAsync([Asset.Id], [keyword.Trim()], CancellationToken.None);
        if (!Keywords.Contains(keyword.Trim(), StringComparer.OrdinalIgnoreCase)) Keywords.Add(keyword.Trim());
    }

    [RelayCommand]
    private async Task RemoveKeywordAsync(string? keyword)
    {
        if (Asset is null || keyword is null) return;
        await organization.RemoveKeywordAsync([Asset.Id], keyword, CancellationToken.None);
        Keywords.Remove(keyword);
    }

    [RelayCommand]
    private async Task ClearLocationAsync()
    {
        if (Asset is null) return;
        await organization.UpdateDetailsAsync(Asset.Id, new AssetDetailsUpdate(EditTitle, EditDescription, Rating < 0 ? 0 : (int)Rating, null, ClearLocation: true), CancellationToken.None);
        await ShowAsync(Index);
    }

    public void Cancel()
    {
        undo.Undone -= OnUndone;
        _cts?.Cancel();
        ClearDetail();
        _prefetch?.Cancel();
        TakePrepared(0);
        _idle?.Cancel();
        _foreground?.Dispose();
        _foreground = null;
    }

    private async Task LoadPeopleAsync(Asset asset, CancellationToken ct)
    {
        ShowPeople = asset.MediaType == MediaType.Photo && await people.IsAvailableAsync();
        if (!ShowPeople) return;
        IsExcludedFromPeople = await people.People.IsExcludedAsync(asset.Id, ct);
        var faces = await people.People.GetFacesOfAssetAsync(asset.Id, ct);
        var names = new List<string>();
        foreach (var face in faces.Where(f => f.Review != FaceReview.Ignored))
        {
            var person = face.PersonId is { } id ? await people.People.GetPersonAsync(id, ct) : null;
            names.Add(person is null ? Loc.Get("People_UngroupedFace") : PeopleCoordinator.DisplayName(person));
        }

        PeopleText = IsExcludedFromPeople ? Loc.Get("Info_PeopleExcluded")
            : names.Count == 0 ? Loc.Get("Info_NoPeople")
            : string.Join(", ", names);
    }

    [RelayCommand]
    private async Task ExcludeFromPeopleAsync()
    {
        if (Asset is not { } asset) return;
        await people.People.ExcludeAsync([asset.Id], CancellationToken.None);
        await LoadPeopleAsync(asset, CancellationToken.None);
    }

    [RelayCommand]
    private async Task IncludeInPeopleAsync()
    {
        if (Asset is not { } asset) return;
        await people.People.IncludeAsync([asset.Id], CancellationToken.None);
        await people.AnalyzeAsync([asset.Id]);
        await LoadPeopleAsync(asset, CancellationToken.None);
    }

    /// <summary>Runs the analysis of this photo again; names given to its faces are kept.</summary>
    [RelayCommand]
    private async Task AnalyzePeopleAgainAsync()
    {
        if (Asset is not { } asset) return;
        await people.People.ResetAnalysisAsync([asset.Id], CancellationToken.None);
        await people.AnalyzeAsync([asset.Id]);
        await LoadPeopleAsync(asset, CancellationToken.None);
    }
}
