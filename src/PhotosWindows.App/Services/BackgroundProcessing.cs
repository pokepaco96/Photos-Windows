using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Thumbnails;

namespace PhotosWindows.App.Services;

/// <summary>
/// Generates pending thumbnails and perceptual hashes while the app is idle, so a freshly imported library fills in
/// progressively. Restarted whenever the open library changes.
/// </summary>
public sealed class BackgroundProcessing : IDisposable
{
    private readonly ThumbnailService _thumbnails;
    private readonly ImportService _import;
    private readonly IAssetRepository _assets;
    private readonly ILogger<BackgroundProcessing> _logger;
    private readonly ThumbnailProgress _progress;
    private readonly UiThread _ui;
    private readonly NavigationService _navigation;
    private readonly CatalogActivity _changes;
    private CancellationTokenSource? _cts;

    public BackgroundProcessing(ThumbnailService thumbnails, ImportService import, ILibraryContext context, IAssetRepository assets, CatalogActivity changes, ThumbnailProgress progress, UiThread ui, NavigationService navigation,
        ILogger<BackgroundProcessing> logger)
    {
        _thumbnails = thumbnails;
        _import = import;
        _assets = assets;
        _changes = changes;
        _progress = progress;
        _ui = ui;
        _navigation = navigation;
        _logger = logger;
        context.LibraryChanged += (_, library) =>
        {
            Stop();
            if (library is not null) Start();
        };
    }

    private void Start()
    {
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        Task.Run(() => RunAsync(token), token).Forget();
        Task.Run(() => HeartbeatAsync(token), token).Forget();
        Task.Run(() => ProgressAsync(token), token).Forget();
    }

    /// <summary>Pending thumbnails → the pane's progress bar and time left: every 3 s while there are, and asleep until something changes when there are none.</summary>
    private async Task ProgressAsync(CancellationToken token)
    {
        var estimator = new ThumbnailProgressEstimator();
        try
        {
            while (true)
            {
                var change = _changes.NextChange;
                var pending = 1;
                try
                {
                    pending = await _assets.CountPendingThumbnailsAsync(token).ConfigureAwait(false);
                    var state = estimator.Update(DateTime.UtcNow, pending, paused: _import.IsRunning);
                    _ui.Post(() => _progress.Apply(state));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Thumbnail progress skipped");
                }

                if (pending == 0) await change.WaitAsync(token).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(3), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // library closed
        }
        finally
        {
            _ui.Post(() => _progress.Apply(default));
        }
    }

    /// <summary>
    /// Every 10 s while something goes on, and every minute otherwise, one log line with the queue and lane state, so a slow
    /// or busy app can be diagnosed from its log (counts and sizes only; no paths or names).
    /// </summary>
    private async Task HeartbeatAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        using var process = System.Diagnostics.Process.GetCurrentProcess();
        var idleTicks = 0;
        var change = _changes.NextChange;
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                try
                {
                    // Nothing going on: these are only numbers in memory, and an open but idle app stays idle.
                    var work = _thumbnails.TakeWorkStats();
                    idleTicks = change.IsCompleted || _import.IsRunning || _thumbnails.ForegroundBusy || work != "no work" ? 0 : idleTicks + 1;
                    if (idleTicks % 6 != 0) continue;
                    change = _changes.NextChange;
                    var pending = await _assets.CountPendingThumbnailsAsync(token).ConfigureAwait(false);
                    var unhashed = (await _assets.GetPhotosWithoutPerceptualHashAsync(100_000, token).ConfigureAwait(false)).Count;
                    process.Refresh();
                    ThreadPool.GetAvailableThreads(out var freeWorkers, out _);
                    ThreadPool.GetMaxThreads(out var maxWorkers, out _);
                    _logger.LogInformation(
                        "Heartbeat: pendingThumbs={Pending} unhashed={Unhashed} import={Import} | {Stats} | decodes {Decodes} | cpuMs={Cpu} wsMiB={Ws} privateMiB={Private} gcHeapMiB={Heap} threads={Threads} handles={Handles} gen2={Gen2} allocMiB={Alloc} poolBusy={PoolBusy} pending={PoolPending} pages=[{Pages}]",
                        pending, unhashed, _import.IsRunning, _thumbnails.Stats, DecodeActivity.Snapshot(),
                        (long)process.TotalProcessorTime.TotalMilliseconds, process.WorkingSet64 >> 20, process.PrivateMemorySize64 >> 20,
                        GC.GetTotalMemory(false) >> 20, process.Threads.Count, process.HandleCount, GC.CollectionCount(2), GC.GetTotalAllocatedBytes() >> 20,
                        maxWorkers - freeWorkers, ThreadPool.PendingWorkItemCount, _navigation.LivePages);
                    _logger.LogInformation("Work: {Work}", work);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogDebug(ex, "Heartbeat skipped");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // library closed
        }
    }

    private void Stop()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
    }

    private async Task RunAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try
            {
                // Imports have priority: copying and hashing originals is the work the user is waiting for. Thumbnails
                // the grid shows are still generated on demand; the rest of the queue resumes when the import ends.
                // The viewer or the visible grid is waiting for decodes: leave the CPU to them.
                if (_import.IsRunning || _thumbnails.ForegroundBusy)
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
                    continue;
                }

                var change = _changes.NextChange;
                if (await _thumbnails.ProcessPendingAsync(40, token).ConfigureAwait(false) > 0) continue;
                // Something may be left that could not be done now (the decoders are busy or stuck): that is tried again later.
                var left = await _assets.CountPendingThumbnailsAsync(token).ConfigureAwait(false) + (await _assets.GetPhotosWithoutPerceptualHashAsync(1, token).ConfigureAwait(false)).Count;
                await (left > 0 ? Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(30), token)) : change).WaitAsync(token).ConfigureAwait(false);
                await Task.Delay(200, token).ConfigureAwait(false); // changes come in bursts
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Never end the loop on an unexpected error: before, one codec exception (NotImplementedException from
                // a HEIC screenshot) ended it silently and no thumbnail or hash was made again until a restart.
                _logger.LogWarning(ex, "Background processing paused after an error");
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(10), token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    public void Dispose() => Stop();
}
