using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Thumbnails;

/// <summary>Who is waiting for a thumbnail. Interactive work never queues behind background work.</summary>
public enum ThumbnailPriority
{
    /// <summary>The photo open in the viewer: its own lane, ahead of everything else.</summary>
    Viewer,

    /// <summary>The visible grid: the user is looking at it now.</summary>
    Interactive,

    /// <summary>Filling the cache for the whole library after an import.</summary>
    Background,
}

public enum ThumbnailSize
{
    /// <summary>Grid tiles (long side 360 px: crisp at 180 logical px on 200% DPI).</summary>
    Small = 360,

    /// <summary>Fast first paint in the viewer before the full-quality render arrives.</summary>
    Large = 2048,
}

/// <summary>
/// Generates and caches thumbnails: the small ones together in the <see cref="IThumbnailStore"/>, the large ones as files
/// &lt;cache&gt;/thumbs/&lt;2 hex&gt;/&lt;uid&gt;_2048_v&lt;editVersion&gt;r&lt;revision&gt;.jpg.
/// The cache is disposable: deleting it only costs regeneration time.
/// </summary>
public sealed class ThumbnailService
{
    private readonly ILibraryContext _context;
    private readonly IAssetRepository _assets;
    private readonly IEditRepository _edits;
    private readonly IImageRenderer _renderer;
    private readonly IThumbnailStore _store;
    private readonly IPerceptualHasher _hasher;
    private readonly IVideoFrameExtractor? _videoFrames;
    private readonly ILogger<ThumbnailService> _logger;
    // Three lanes with their own capacity: the viewer, the visible grid and background passes. A lane slot is held until
    // the underlying decode has really finished (even after a caller timed out), so the number of decodes running at
    // once can never exceed the lanes' capacity, whatever the native codec does.
    private readonly Lane _viewer;
    private readonly Lane _interactive;
    private readonly Lane _background;
    private readonly int _parallelism;
    private readonly IPcActivity? _pc;
    private readonly SemaphoreSlim _backgroundVideos;
    private readonly Lock _gate = new();
    private readonly Dictionary<(string Path, ThumbnailPriority Lane), Generation> _inFlight = [];
    /// <summary>Thumbnails not made because a decoder was busy with another file, or made and not kept (a full disk), since the start.</summary>
    private int _leftForLater;

    private readonly ConcurrentDictionary<string, byte> _overdue = new(StringComparer.Ordinal);
    private int _live;
    private int _foreground;
    private long _lastInteractiveTicks;

    /// <summary>
    /// Longest a caller waits for one thumbnail or hash. A native decode that does not finish keeps its slot (it is
    /// still using the CPU) and the same file is not started again while it runs; callers get "no thumbnail".
    /// </summary>
    internal TimeSpan GenerationTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A decode that has not come back this long after its timeout is not coming back (Windows can drop an operation without
    /// ever completing it): its slot is given back, so a session of days cannot run out of them one by one.
    /// </summary>
    internal TimeSpan SlotWriteOff { get; set; } = TimeSpan.FromMinutes(5);

    public ThumbnailService(ILibraryContext context, IAssetRepository assets, IEditRepository edits, IImageRenderer renderer, IThumbnailStore store, IPerceptualHasher hasher,
        IEnumerable<IVideoFrameExtractor> videoFrames, ISettingsStore settings, ILogger<ThumbnailService> logger, IPcActivity? pc = null)
    {
        _context = context;
        _assets = assets;
        _edits = edits;
        _renderer = renderer;
        _store = store;
        _hasher = hasher;
        _videoFrames = videoFrames.FirstOrDefault();
        _logger = logger;
        var workers = settings.Load().MaxBackgroundWorkers;
        _parallelism = Math.Clamp(workers, 1, 8);
        // Someone who asked for fewer workers than usual always has those.
        _pc = workers >= AppSettings.UsualBackgroundWorkers ? pc : null;
        _backgroundVideos = new SemaphoreSlim(_parallelism);
        _viewer = new Lane(2, DecodePriority.Viewer);
        _interactive = new Lane(Math.Max(2, _parallelism), DecodePriority.Interactive);
        _background = new Lane(_pc is null ? _parallelism : Math.Max(_parallelism, Environment.ProcessorCount), DecodePriority.Background);
    }

    private sealed class Lane(int capacity, DecodePriority priority)
    {
        public int Capacity { get; } = capacity;

        /// <summary>Priority of this lane's decodes at the process-wide <see cref="HeavyDecodeGate"/>.</summary>
        public DecodePriority Priority { get; } = priority;
        public SemaphoreSlim Slots { get; } = new(capacity);
        public int Waiting;
        public int Overdue;
        public int Busy => Capacity - Slots.CurrentCount;

        /// <summary>Every slot is held by a decode that is past the timeout: waiting would mean waiting for ever.</summary>
        public bool Stalled => Volatile.Read(ref Overdue) >= Capacity;
    }

    /// <summary>One generation shared by every caller asking for the same file in the same lane.</summary>
    private sealed class Generation
    {
        public TaskCompletionSource<CachedPicture?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>The finished picture, before the copy for the cache is written. Only when the first caller asked for it.</summary>
        public TaskCompletionSource<RasterImage> Pixels { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public CancellationTokenSource Cancel { get; } = new();
        public int Waiters;
    }

    /// <summary>Snapshot for diagnostics: lane use, decodes really running and those past the timeout.</summary>
    public ThumbnailStats Stats
    {
        get
        {
            lock (_gate)
            {
                return new ThumbnailStats(_viewer.Busy, _viewer.Waiting, _interactive.Busy, _interactive.Waiting, _background.Busy, _background.Waiting,
                    Volatile.Read(ref _live), _overdue.Count, _inFlight.Count, ForegroundBusy) { ForegroundReason = ForegroundReason };
            }
        }
    }

    /// <summary>
    /// True while the user is waiting for something on screen: the viewer is loading, or grid thumbnails were requested
    /// in the last two seconds. Background passes stop taking new work meanwhile.
    /// </summary>
    /// <remarks>
    /// Decodes past the timeout still hold their slots but are not counted here: the user is no longer waiting for them,
    /// and one stuck call (a shell video thumbnail that ran for minutes in the UI suite, 2026-11-21) otherwise stopped the
    /// whole background pass for as long as it lasted.
    /// </remarks>
    public bool ForegroundBusy => ForegroundReason is not null;

    /// <summary>Why the background pass is yielding right now (diagnostics); null when it is not.</summary>
    public string? ForegroundReason =>
        Volatile.Read(ref _foreground) > 0 ? "viewer-open"
        : _viewer.Busy - Volatile.Read(ref _viewer.Overdue) > 0 ? "viewer-lane"
        : _interactive.Busy - Volatile.Read(ref _interactive.Overdue) > 0 ? "grid-lane"
        : _interactive.Waiting > 0 ? "grid-waiting"
        : Environment.TickCount64 - Interlocked.Read(ref _lastInteractiveTicks) < 2000 ? "grid-requested"
        : null;

    /// <summary>Marks a foreground load (the viewer opening a photo) until disposed; background work yields meanwhile.</summary>
    public IDisposable BeginForeground()
    {
        Interlocked.Increment(ref _foreground);
        return new ForegroundScope(this);
    }

    private sealed class ForegroundScope(ThumbnailService owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Decrement(ref owner._foreground);
        }
    }

    /// <summary>Raised when a thumbnail becomes available (worker thread).</summary>
    public event EventHandler<long>? ThumbnailReady;

    /// <summary>
    /// Goes up when thumbnails made from now on would look different. Revision 2: colours are converted to sRGB. Those of
    /// the previous revision stay on screen until the background pass replaces them.
    /// </summary>
    private const int Revision = 2;

    /// <summary>The name of a thumbnail: its file for the large ones, and what tells the work on each apart for both.</summary>
    private static string PathFor(LibraryInfo library, Guid uid, ThumbnailSize size, int editVersion)
    {
        var n = uid.ToString("N");
        return Path.Combine(library.ThumbnailsPath, n[..2], $"{n}_{(int)size}_v{editVersion}r{Revision}.jpg");
    }

    /// <summary>Up to version 0.2.0 the small ones were files too, of the first revision.</summary>
    internal static string LooseSmallPath(LibraryInfo library, Guid uid, int editVersion) =>
        PathFor(library, uid, ThumbnailSize.Small, editVersion).Replace($"r{Revision}.jpg", ".jpg", StringComparison.Ordinal);

    /// <summary>Returns the cached thumbnail if there is one already (no generation). Waits for the disk: not for the UI thread.</summary>
    public CachedPicture? TryGetCached(AssetSummary asset, ThumbnailSize size) =>
        _context.Current is { } library ? FindCached(library, asset.Uid, size, asset.EditVersion) : null;

    /// <summary>
    /// The small one may be of the previous revision: a slightly different colour is better than an empty tile. The large one
    /// is what the viewer ends with, so it has to be right.
    /// </summary>
    private CachedPicture? FindCached(LibraryInfo library, Guid uid, ThumbnailSize size, int version)
    {
        if (size != ThumbnailSize.Small) return PathFor(library, uid, size, version) is var path && IsUsable(path) ? new CachedPicture { Path = path } : null;
        if (_store.Read(library, uid) is { } stored && stored.Version == version && stored.Jpeg.Length > 0) return new CachedPicture { Jpeg = stored.Jpeg, IsOutdated = stored.Revision != Revision };
        return LooseSmallPath(library, uid, version) is var loose && IsUsable(loose) ? new CachedPicture { Path = loose, IsOutdated = true } : null;
    }

    /// <summary>A cached thumbnail turned out to be damaged: it is removed, and made again the next time it is asked for.</summary>
    public async Task DiscardAsync(Guid uid, ThumbnailSize size)
    {
        if (_context.Current is not { } library) return;
        if (size == ThumbnailSize.Small) await _store.DeleteAsync(library, [uid]).ConfigureAwait(false);
        await Task.Run(() => DeleteFiles(library, uid, size, null)).ConfigureAwait(false);
    }

    /// <summary>An empty file is what a power cut leaves behind: it counts as missing, so the thumbnail is made again.</summary>
    private static bool IsUsable(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };

    /// <summary>Returns the cached thumbnail of the asset's current version if it exists, without generating anything.</summary>
    public Task<CachedPicture?> TryGetCachedAsync(long assetId, ThumbnailSize size, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        var asset = await _assets.GetAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (asset is null || _context.Current is not { } library) return null;
        var version = asset.HasEdits ? (await _edits.GetAsync(assetId, cancellationToken).ConfigureAwait(false))?.Version ?? 0 : 0;
        return FindCached(library, asset.Uid, size, version);
    }, cancellationToken);

    /// <summary>
    /// First paint for the viewer: the thumbnail embedded in the original (HEIC…), encoded as JPEG, without decoding the
    /// full image and outside the worker lanes. Null when the file has none, is edited, or is a format Skia scales
    /// cheaply (those use the small thumbnail instead). Never runs on the caller's UI thread.
    /// </summary>
    public Task<byte[]?> TryEmbeddedPreviewAsync(long assetId, CancellationToken cancellationToken) => Task.Run(async () =>
    {
        var asset = await _assets.GetAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (asset is null || asset.HasEdits || asset.MediaType != MediaType.Photo) return null;
        var file = await _assets.GetOriginalFileAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (file is null || _context.Current is not { } library) return null;
        var path = library.Resolve(file);
        var family = MediaFormats.FromExtension(path)?.Family ?? FormatFamily.Unknown;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // The viewer's first paint: served first at the process-wide limits on HEVC decodes (HeavyDecodeGate).
            Task<RenderedImage?> rendering;
            using (HeavyDecodeGate.Use(DecodePriority.Viewer))
            {
                rendering = _renderer.TryRenderEmbeddedThumbnailAsync(path, family, (int)ThumbnailSize.Small, EncodeOptions.ThumbnailJpeg, cancellationToken);
            }

            var rendered = await rendering.ConfigureAwait(false);
            return rendered?.Encoded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "No embedded preview for asset {Id}", assetId);
            return null;
        }
        finally
        {
            Record($"embedded-preview/{asset.Format}", sw.ElapsedMilliseconds);
        }
    }, CancellationToken.None);

    /// <summary>Returns the thumbnail, generating it if needed. Null when the asset cannot be rendered.</summary>
    public Task<CachedPicture?> GetOrCreateAsync(long assetId, ThumbnailSize size, CancellationToken cancellationToken) =>
        GetOrCreateCoreAsync(assetId, size, ThumbnailPriority.Interactive, cancellationToken);

    public Task<CachedPicture?> GetOrCreateAsync(long assetId, ThumbnailSize size, ThumbnailPriority priority, CancellationToken cancellationToken) =>
        GetOrCreateCoreAsync(assetId, size, priority, cancellationToken);

    /// <summary>
    /// The large picture for the viewer. When it has to be made, its pixels are given as soon as they exist: writing the copy
    /// for the cache, reading it and decoding it again took a third of the wait. That copy is always finished afterwards.
    /// </summary>
    public Task<CachedPicture?> OpenLargeAsync(long assetId, CancellationToken cancellationToken) =>
        Task.Run(() => FindOrMakeAsync(assetId, ThumbnailSize.Large, ThumbnailPriority.Viewer, true, cancellationToken), CancellationToken.None);

    /// <summary>Slots currently taken in the interactive and background lanes (diagnostics and tests).</summary>
    public (int Interactive, int Background) BusyWorkers => (_interactive.Busy, _background.Busy);

    private Lane LaneFor(ThumbnailPriority priority) => priority switch
    {
        ThumbnailPriority.Viewer => _viewer,
        ThumbnailPriority.Interactive => _interactive,
        _ => _background,
    };

    /// <summary>
    /// Never runs on the caller's UI thread. The catalog returns completed tasks, so without this hop everything up to
    /// the first truly asynchronous call (catalog queries, File.Exists and the StorageFile call of the WIC and video
    /// decoders) ran on the UI thread inside the grid's ContainerContentChanging. That StorageFile call is a
    /// cross-apartment COM call that pumps messages; the re-entrancy made WinUI fail fast (0xC000027B) while a large
    /// import filled the grid with videos (crash dumps of 2026-11-10 and 2026-11-14 on Windows 11).
    /// </summary>
    private Task<CachedPicture?> GetOrCreateCoreAsync(long assetId, ThumbnailSize size, ThumbnailPriority priority, CancellationToken cancellationToken)
    {
        // A grid request makes the background pass yield for 2 s, unless every grid slot is held by a decode past its
        // timeout: then the grid cannot serve it anyway, and yielding would stop the only lane that still makes
        // thumbnails (seen in the UI suite: tiles asked again and again kept the pass waiting for 8 minutes).
        if (priority == ThumbnailPriority.Interactive && !_interactive.Stalled) Interlocked.Exchange(ref _lastInteractiveTicks, Environment.TickCount64);
        return SynchronizationContext.Current is null
            ? FindOrMakeAsync(assetId, size, priority, false, cancellationToken)
            : Task.Run(() => FindOrMakeAsync(assetId, size, priority, false, cancellationToken), CancellationToken.None);
    }

    private async Task<CachedPicture?> FindOrMakeAsync(long assetId, ThumbnailSize size, ThumbnailPriority priority, bool pixels, CancellationToken cancellationToken)
    {
        // The request can wait a long time in its lane. Asset ids repeat between libraries: if the user opened another
        // one meanwhile, it went on with that library's photo of the same id and cached it as this one's thumbnail.
        if (_context.Current is not { } library) return null;
        using var pin = _context.Pin(library);
        var asset = await _assets.GetAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (asset is null) return null;
        var recipe = asset.HasEdits ? (await _edits.GetAsync(assetId, cancellationToken).ConfigureAwait(false)) : null;
        var version = recipe?.Version ?? 0;
        var path = PathFor(library, asset.Uid, size, version);
        if (FindCached(library, asset.Uid, size, version) is { IsOutdated: false } cached)
        {
            // Already made, but the catalog does not know (it was restored from an older copy): without this the background
            // pass found it pending again and again and never finished.
            if (size == ThumbnailSize.Small && asset.ThumbnailState != ThumbnailState.Ready) await _assets.SetThumbnailStateAsync(asset.Id, ThumbnailState.Ready, CancellationToken.None).ConfigureAwait(false);
            return cached;
        }

        // A decode of this file is still running past the timeout: do not start a second one.
        if (_overdue.ContainsKey(path)) return null;
        cancellationToken.ThrowIfCancellationRequested();

        var key = (path, priority);
        Generation generation;
        var start = false;
        lock (_gate)
        {
            if (!_inFlight.TryGetValue(key, out generation!))
            {
                generation = new Generation();
                _inFlight[key] = generation;
                start = true;
            }

            generation.Waiters++;
        }

        if (start) _ = RunGenerationAsync(generation, key, asset, recipe?.Recipe ?? EditRecipe.Identity, size, version, path, LaneFor(priority), pixels);

        try
        {
            if (pixels && await Task.WhenAny(generation.Pixels.Task, generation.Result.Task).WaitAsync(cancellationToken).ConfigureAwait(false) == generation.Pixels.Task)
            {
                return new CachedPicture { Pixels = await generation.Pixels.Task.ConfigureAwait(false) };
            }

            return await generation.Result.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Leave(generation, key);
        }
    }

    /// <summary>
    /// A caller stops waiting. When nobody waits any more, the generation is cancelled: if it has not started it never
    /// decodes; if it has, the decoder is asked to stop (it keeps its slot until it really does).
    /// </summary>
    private void Leave(Generation generation, (string, ThumbnailPriority) key)
    {
        lock (_gate)
        {
            // Once the picture is made, writing its copy takes less than making it again another day.
            if (--generation.Waiters > 0 || generation.Result.Task.IsCompleted || generation.Pixels.Task.IsCompleted) return;
            if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, generation)) _inFlight.Remove(key);
        }

        try
        {
            generation.Cancel.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // The generation finished (and disposed its source) between the check above and this call: nothing to stop.
        }
    }

    private async Task RunGenerationAsync(Generation generation, (string Path, ThumbnailPriority) key, Asset asset, EditRecipe recipe, ThumbnailSize size, int version, string path, Lane lane, bool pixels)
    {
        var token = generation.Cancel.Token;
        // Frames of videos come from Windows, which handles few at a time: a free PC does not ask for more of them at once.
        var video = lane == _background && asset.MediaType == MediaType.Video;
        var waited = false;
        try
        {
            if (video)
            {
                await _backgroundVideos.WaitAsync(token).ConfigureAwait(false);
                waited = true;
            }

            var result = await RunInLaneAsync(lane, ct => GenerateInSlotAsync(asset, recipe, size, version, path, lane == _background, pixels ? generation.Pixels : null, ct), token, () =>
            {
                _logger.LogWarning("Thumbnail for asset {Id} still running after {Timeout} s; it keeps its worker slot and is not started again", asset.Id, GenerationTimeout.TotalSeconds);
                if (size == ThumbnailSize.Small) _ = _assets.SetThumbnailStateAsync(asset.Id, ThumbnailState.Failed, CancellationToken.None);
            }, path).ConfigureAwait(false);
            generation.Result.TrySetResult(result);
        }
        catch (OperationCanceledException)
        {
            generation.Result.TrySetCanceled();
        }
        catch (LaneStalledException)
        {
            // Every slot of this lane is held by stuck decodes: answer "no thumbnail now" instead of waiting for ever.
            generation.Result.TrySetResult(null);
        }
        catch (Exception ex)
        {
            generation.Result.TrySetException(ex);
        }
        finally
        {
            if (waited) _backgroundVideos.Release();
            lock (_gate)
            {
                if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, generation)) _inFlight.Remove(key);
            }

            generation.Cancel.Dispose();
        }
    }

    /// <summary>
    /// Runs <paramref name="work"/> in a slot of <paramref name="lane"/>. The slot is released only when the work has
    /// finished, not when the caller stops waiting: a timed-out native decode is still counted (and still occupies its
    /// slot) until it returns. While it runs, <paramref name="overdueKey"/> marks the file so it is not started again.
    /// </summary>
    private async Task<T?> RunInLaneAsync<T>(Lane lane, Func<CancellationToken, Task<T?>> work, CancellationToken token, Action onOverdue, string overdueKey)
    {
        if (lane.Stalled) throw new LaneStalledException();
        Interlocked.Increment(ref lane.Waiting);
        try
        {
            // Re-check periodically: the lane may become stalled while this request waits.
            while (!await lane.Slots.WaitAsync(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false))
            {
                if (lane.Stalled) throw new LaneStalledException();
            }
        }
        finally
        {
            Interlocked.Decrement(ref lane.Waiting);
        }

        Task<T?> running;
        Interlocked.Increment(ref _live);
        try
        {
            // A slot that is freed at the same moment as the request is cancelled can still be given to it.
            token.ThrowIfCancellationRequested();
            // The lane's priority flows into the decoders (HeavyDecodeGate) through the async context.
            using (HeavyDecodeGate.Use(lane.Priority)) running = work(token);
        }
        catch
        {
            Interlocked.Decrement(ref _live);
            lane.Slots.Release();
            throw;
        }

        var overdue = 0;
        var held = 1;
        bool ReleaseSlot()
        {
            if (Interlocked.Exchange(ref held, 0) == 0) return false;
            Interlocked.Decrement(ref _live);
            if (Interlocked.Exchange(ref overdue, 0) == 1)
            {
                Interlocked.Decrement(ref lane.Overdue);
                _overdue.TryRemove(overdueKey, out var _);
            }

            lane.Slots.Release();
            return true;
        }

        _ = running.ContinueWith(_ => ReleaseSlot(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try
        {
            return await running.WaitAsync(GenerationTimeout, CancellationToken.None).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            if (!running.IsCompleted && Interlocked.CompareExchange(ref overdue, 1, 0) == 0)
            {
                Interlocked.Increment(ref lane.Overdue);
                _overdue.TryAdd(overdueKey, 0);
                onOverdue();
                // The decode may have finished between the check and the mark: undo so the slot is not counted twice.
                if (running.IsCompleted && Interlocked.Exchange(ref overdue, 0) == 1)
                {
                    Interlocked.Decrement(ref lane.Overdue);
                    _overdue.TryRemove(overdueKey, out var _);
                }
                else
                {
                    _ = Task.Delay(SlotWriteOff).ContinueWith(_ =>
                    {
                        if (ReleaseSlot()) _logger.LogWarning("A decode never came back; its worker slot is free again");
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }

            return default;
        }
    }

    /// <summary>Diagnostics: work done per kind ("thumb-360/HEIF", "hash/JPEG"…): count and total milliseconds.</summary>
    private readonly ConcurrentDictionary<string, (long Count, long Ms)> _workStats = new(StringComparer.Ordinal);

    /// <summary>Counts and average/total time per kind of work since the last call (resets).</summary>
    public string TakeWorkStats()
    {
        var parts = new List<string>();
        foreach (var key in _workStats.Keys.Order(StringComparer.Ordinal))
        {
            if (_workStats.TryRemove(key, out var v)) parts.Add($"{key}: {v.Count}x avg {v.Ms / Math.Max(1, v.Count)} ms");
        }

        return parts.Count == 0 ? "no work" : string.Join(", ", parts);
    }

/// <summary>
    /// Background thumbnail of a HEIC/AVIF/RAW: its embedded thumbnail when usable (~30 ms); otherwise a full decode,
    /// one at a time. Windows' HEVC decoder spreads one 12–24 MP decode over every core, so four background full
    /// decodes at once kept a multi-core PC at 80–100 % CPU while the app looked idle (Windows 11, phone photo library with
    /// ~9 % of HEICs lacking a usable embedded thumbnail). The visible grid and the viewer are not limited.
    /// </summary>
    private async Task<RenderedImage?> RenderHeavyInBackgroundAsync(string source, FormatFamily family, ThumbnailSize size, CancellationToken ct)
    {
        var embedded = await _renderer.TryRenderEmbeddedThumbnailAsync(source, family, (int)size, EncodeOptions.ThumbnailJpeg, ct).ConfigureAwait(false);
        if (embedded is not null) return embedded;
        await BackgroundFullDecodes.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _renderer.RenderAsync(source, family, EditRecipe.Identity, (int)size, EncodeOptions.ThumbnailJpeg, ct).ConfigureAwait(false);
        }
        finally
        {
            BackgroundFullDecodes.Release();
        }
    }

    private static readonly SemaphoreSlim BackgroundFullDecodes = new(1, 1);

    private void Record(string kind, long ms) => _workStats.AddOrUpdate(kind, (1, ms), (_, v) => (v.Count + 1, v.Ms + ms));

    private async Task<CachedPicture?> GenerateInSlotAsync(Asset asset, EditRecipe recipe, ThumbnailSize size, int version, string path, bool background, TaskCompletionSource<RasterImage>? pixels, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            return await GenerateInSlotCoreAsync(asset, recipe, size, version, path, background, pixels, ct).ConfigureAwait(false);
        }
        finally
        {
            Record($"thumb-{(int)size}/{asset.Format}", sw.ElapsedMilliseconds);
        }
    }

    private async Task<CachedPicture?> GenerateInSlotCoreAsync(Asset asset, EditRecipe recipe, ThumbnailSize size, int version, string path, bool background, TaskCompletionSource<RasterImage>? pixels, CancellationToken ct)
    {
        CachedPicture? made = null;
        try
        {
            var library = _context.RequireCurrent();
            var file = await _assets.GetOriginalFileAsync(asset.Id, CancellationToken.None).ConfigureAwait(false);
            if (file is null) return null;
            var source = library.Resolve(file);
            if (!File.Exists(source))
            {
                if (file.IsAvailable) await _assets.UpdateFileAvailabilityAsync(file.Id, false, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(false);
                return null;
            }

            if (!file.IsAvailable) await _assets.UpdateFileAvailabilityAsync(file.Id, true, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(false); // its disk is back
            var family = MediaFormats.FromExtension(source)?.Family ?? FormatFamily.Unknown;
            RenderedImage? rendered = null;
            if (asset.MediaType == MediaType.Video && size == ThumbnailSize.Small && LooseSmallPath(library, asset.Uid, version) is var loose && IsUsable(loose))
            {
                // Frames of a video are the same in both revisions, and slow to get.
                rendered = new RenderedImage(await File.ReadAllBytesAsync(loose, ct).ConfigureAwait(false), 0, 0, OutputFormat.Jpeg);
            }
            else if (asset.MediaType == MediaType.Video)
            {
                if (_videoFrames is not null)
                {
                    var frame = await _videoFrames.ExtractPosterFrameAsync(source, (int)size, ct).ConfigureAwait(false);
                    if (frame is not null)
                    {
                        rendered = await _renderer.RenderAsync(frame, recipe, (int)size, EncodeOptions.ThumbnailJpeg, ct).ConfigureAwait(false);
                    }
                }
            }
            else if (background && recipe.IsIdentity && family is FormatFamily.Heif or FormatFamily.Avif or FormatFamily.Raw)
            {
                rendered = await RenderHeavyInBackgroundAsync(source, family, size, ct).ConfigureAwait(false);
            }
            else if (pixels is not null)
            {
                var picture = await _renderer.RenderPixelsAsync(source, family, recipe, (int)size, ct).ConfigureAwait(false);
                pixels.TrySetResult(picture);
                rendered = await _renderer.EncodeAsync(picture, EncodeOptions.ThumbnailJpeg, CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                rendered = await _renderer.RenderAsync(source, family, recipe, (int)size, EncodeOptions.ThumbnailJpeg, ct).ConfigureAwait(false);
            }

            if (rendered is null)
            {
                await FailedAsync(asset, size).ConfigureAwait(false);
                return null;
            }

            made = new CachedPicture { Jpeg = rendered.Encoded };
            if (size != ThumbnailSize.Small)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                // Unique temporary name: the interactive and background lanes may write the same thumbnail at once.
                var temp = $"{path}.{Guid.NewGuid():N}.tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, rendered.Encoded).ConfigureAwait(false);
                    File.Move(temp, path, overwrite: true);
                }
                catch (IOException)
                {
                    File.Delete(temp); // half a picture, on a disk that is probably full
                    throw;
                }

                made = new CachedPicture { Path = path };
                DeleteFiles(library, asset.Uid, size, path);
            }
            else
            {
                await _store.SaveAsync(library, asset.Uid, new StoredThumbnail(rendered.Encoded, version, Revision)).ConfigureAwait(false);
                DeleteFiles(library, asset.Uid, size, null);
                var hash = background && asset is { MediaType: MediaType.Photo, HasEdits: false, PerceptualHash: null } ? await HashOfAsync(rendered.Encoded).ConfigureAwait(false) : null;
                await _assets.SetThumbnailReadyAsync(asset.Id, hash, CancellationToken.None).ConfigureAwait(false);
            }

            ThumbnailReady?.Invoke(this, asset.Id);
            return made;
        }
        catch (DecoderBusyException ex)
        {
            Interlocked.Increment(ref _leftForLater);
            _logger.LogInformation("The thumbnail of asset {Id} is left for later: {Reason}", asset.Id, ex.Message);
            return null;
        }
        catch (Exception ex) when (made is not null && ex is not OperationCanceledException)
        {
            // The photo is fine and it is shown. What failed is keeping its picture (the disk is full): another time.
            Interlocked.Increment(ref _leftForLater);
            _logger.LogWarning(ex, "The thumbnail of asset {Id} could not be kept", asset.Id);
            return made;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Any failure of one file (codecs throw NotImplementedException, COMException, …) only fails that file;
            // it must never escape into the background loop (it stopped all thumbnail work for the session).
            _logger.LogInformation(ex, "Thumbnail could not be created for asset {Id}", asset.Id);
            await FailedAsync(asset, size).ConfigureAwait(false);
            return null;
        }
    }

    /// <summary>
    /// The photo gave no thumbnail. If its disk was unplugged in the middle the photo is not at fault: it is unavailable, not a
    /// photo that cannot be shown, which would stay without a picture when the disk is back.
    /// </summary>
    private async Task FailedAsync(Asset asset, ThumbnailSize size)
    {
        if (await _assets.GetOriginalFileAsync(asset.Id, CancellationToken.None).ConfigureAwait(false) is { } file && !File.Exists(_context.RequireCurrent().Resolve(file)))
        {
            if (file.IsAvailable) await _assets.UpdateFileAvailabilityAsync(file.Id, false, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(false);
        }
        else if (size == ThumbnailSize.Small)
        {
            await _assets.SetThumbnailStateAsync(asset.Id, ThumbnailState.Failed, CancellationToken.None).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The hash of a thumbnail that was just made, to store it with its state: before, each photo went through the catalog and
    /// the disk a second time only for this. Null leaves it for <see cref="ComputePerceptualHashAsync"/>.
    /// </summary>
    private async Task<ulong?> HashOfAsync(byte[] thumbnail)
    {
        try
        {
            return _hasher.Compute(await _renderer.DecodeOrientedAsync(thumbnail, 64, CancellationToken.None).ConfigureAwait(false));
        }
        catch (MediaDecodeException ex)
        {
            _logger.LogDebug(ex, "The visual hash is left for later");
            return null;
        }
    }

    /// <summary>
    /// Background pass: generates small thumbnails for pending assets and perceptual hashes for photos.
    /// Returns the number of assets processed, without those left for later. Safe to call repeatedly.
    /// </summary>
    /// <remarks>
    /// With nobody at the PC it uses every processor and takes five times as many; at the first movement of the mouse the
    /// batch ends after the photos already started, and the next one is a usual one.
    /// </remarks>
    public async Task<int> ProcessPendingAsync(int batchSize, CancellationToken cancellationToken)
    {
        if (_context.Current is not { } library) return 0;
        using var pin = _context.Pin(library);
        // The batch runs on the background lane. Items are skipped (left pending for the next pass) while the user is
        // waiting for something on screen, so the viewer and the visible grid get the CPU.
        var everything = _pc is { IsFree: true };
        if (everything) batchSize *= 5;
        if (_background.Stalled)
        {
            _logger.LogWarning("Background thumbnails paused: all {Count} background slots are held by decodes that did not return", _background.Capacity);
            return 0;
        }

        var processed = 0;
        var later = Volatile.Read(ref _leftForLater);
        var pending = await _assets.GetIdsWithThumbnailStateAsync(ThumbnailState.Pending, batchSize, cancellationToken).ConfigureAwait(false);
        await ForEachAsync(pending, (id, ct) => GetOrCreateAsync(id, ThumbnailSize.Small, ThumbnailPriority.Background, ct)).ConfigureAwait(false);

        var unhashed = await _assets.GetPhotosWithoutPerceptualHashAsync(batchSize, cancellationToken).ConfigureAwait(false);
        await ForEachAsync(unhashed, ComputePerceptualHashAsync).ConfigureAwait(false);
        return Math.Max(0, processed - (Volatile.Read(ref _leftForLater) - later)); // those would be the first of the next batch again, at once

        Task ForEachAsync(IReadOnlyList<long> ids, Func<long, CancellationToken, Task> work)
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = everything ? _background.Capacity : _parallelism, CancellationToken = cancellationToken };
            return Parallel.ForEachAsync(ids, options, async (id, ct) =>
            {
                if (ForegroundBusy || _background.Stalled || (everything && !_pc!.IsFree)) return;
                await work(id, ct).ConfigureAwait(false);
                Interlocked.Increment(ref processed);
            });
        }
    }

    private async Task ComputePerceptualHashAsync(long assetId, CancellationToken cancellationToken)
    {
        var library = _context.RequireCurrent();
        var file = await _assets.GetOriginalFileAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (file is null) return;
        var path = library.Resolve(file);
        var family = MediaFormats.FromExtension(path)?.Family ?? FormatFamily.Unknown;

        // The hash only needs a 64 px image: decode the unedited grid thumbnail (already oriented, 360 px) instead of
        // decoding the full original a second time. Falls back to the original when there is no such thumbnail.
        var asset = await _assets.GetAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (asset is { HasEdits: false } && _store.Read(library, asset.Uid) is { Version: 0, Revision: Revision } stored && await HashOfAsync(stored.Jpeg).ConfigureAwait(false) is { } hash)
        {
            await _assets.SetPerceptualHashAsync(assetId, hash, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!File.Exists(path))
        {
            await _assets.UpdateFileAvailabilityAsync(file.Id, false, DateTime.UtcNow, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (!_renderer.CanDecode(family))
        {
            // Not decodable here: mark it so the background pass does not retry it forever.
            await _assets.SetThumbnailStateAsync(assetId, ThumbnailState.Failed, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (_overdue.ContainsKey(path)) return;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            // Same lane rules as thumbnails: the slot stays taken until the decode has really returned.
            var raster = await RunInLaneAsync(_background, ct => _renderer.DecodeOrientedAsync(path, family, 64, ct)!, cancellationToken,
                () => _logger.LogWarning("Perceptual hash for asset {Id} still running after {Timeout} s", assetId, GenerationTimeout.TotalSeconds), path).ConfigureAwait(false);
            if (raster is null)
            {
                await _assets.SetThumbnailStateAsync(assetId, ThumbnailState.Failed, CancellationToken.None).ConfigureAwait(false);
                return;
            }

            await _assets.SetPerceptualHashAsync(assetId, _hasher.Compute(raster), cancellationToken).ConfigureAwait(false);
        }
        catch (LaneStalledException)
        {
            // Left as is: retried when the lane recovers.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Perceptual hash skipped for asset {Id}", assetId);
            await _assets.SetThumbnailStateAsync(assetId, ThumbnailState.Failed, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Record($"hash/original-{family}", sw.ElapsedMilliseconds);
        }
    }

    /// <summary>Deletes what is cached of the given assets, also the pictures of their faces (after permanent deletion).</summary>
    public async Task DeleteForAsync(IReadOnlyCollection<Guid> uids)
    {
        if (_context.Current is not { } library || uids.Count == 0) return;
        await _store.DeleteAsync(library, uids).ConfigureAwait(false);
        foreach (var uid in uids)
        {
            DeleteFaces(Path.Combine(library.FacesPath, uid.ToString("N")));
            DeleteFiles(library, uid, ThumbnailSize.Small, null);
            DeleteFiles(library, uid, ThumbnailSize.Large, null);
        }
    }

    private void DeleteFaces(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "The pictures of the faces of a photo stay until the next cleaning (in use)");
        }
    }

    /// <summary>Deletes the files of one thumbnail: those of other edits and revisions, or all of them.</summary>
    private void DeleteFiles(LibraryInfo library, Guid uid, ThumbnailSize size, string? except)
    {
        var folder = Path.Combine(library.ThumbnailsPath, uid.ToString("N")[..2]);
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, $"{uid:N}_{(int)size}_v*.jpg"))
        {
            if (!string.Equals(file, except, StringComparison.Ordinal)) TryDelete(file);
        }
    }

    private void TryDelete(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (IOException ex)
        {
            _logger.LogDebug(ex, "Stale thumbnail kept (in use)");
        }
        catch (UnauthorizedAccessException ex)
        {
            _logger.LogDebug(ex, "Stale thumbnail kept (access denied)");
        }
    }
}

/// <summary>A thumbnail: in memory, in a file, or as pixels when it was just made for the viewer.</summary>
public sealed record CachedPicture
{
    public byte[]? Jpeg { get; init; }

    public string? Path { get; init; }

    public RasterImage? Pixels { get; init; }

    /// <summary>Made by a previous revision of the app: good enough to show while the new one is made.</summary>
    public bool IsOutdated { get; init; }

    /// <summary>The encoded picture. Null when its file is gone or it has only pixels.</summary>
    public async Task<byte[]?> ReadAsync(CancellationToken cancellationToken)
    {
        if (Jpeg is not null || Path is null) return Jpeg;
        try
        {
            return await File.ReadAllBytesAsync(Path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>Thumbnail service state for diagnostics. Counts only; no paths.</summary>
public sealed record ThumbnailStats(
    int ViewerBusy, int ViewerWaiting,
    int InteractiveBusy, int InteractiveWaiting,
    int BackgroundBusy, int BackgroundWaiting,
    int DecodesRunning, int DecodesPastTimeout, int Generations, bool ForegroundBusy)
{
    public string? ForegroundReason { get; init; }

    public override string ToString() =>
        $"viewer {ViewerBusy}+{ViewerWaiting}w, grid {InteractiveBusy}+{InteractiveWaiting}w, background {BackgroundBusy}+{BackgroundWaiting}w, " +
        $"decoding {DecodesRunning} ({DecodesPastTimeout} past timeout), generations {Generations}, foreground {ForegroundBusy}{(ForegroundReason is null ? string.Empty : $" ({ForegroundReason})")}, {HeavyDecodeGate.Shared.Stats}, embedded {HeavyDecodeGate.Embedded.Stats}";
}

/// <summary>All slots of a lane are held by decodes that did not return in time.</summary>
internal sealed class LaneStalledException : Exception
{
    public LaneStalledException()
        : base("All worker slots of this lane are held by decodes that did not return.")
    {
    }
}
