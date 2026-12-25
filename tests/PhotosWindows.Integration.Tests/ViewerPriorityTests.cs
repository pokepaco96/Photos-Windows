using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>
/// Reproduces the "black viewer that never finishes loading" pattern: background thumbnail work that never completes
/// (a native poster-frame call that ignores cancellation) must not block the photo the user opens.
/// </summary>
public class ViewerPriorityTests
{
    /// <summary>Poster-frame extraction that never returns and ignores cancellation, like a stuck native call.</summary>
    private sealed class HangingVideoFrames : IVideoFrameExtractor
    {
        public int Started;

        public Task<RasterImage?> ExtractPosterFrameAsync(string path, int maxLongSide, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Started);
            return new TaskCompletionSource<RasterImage?>().Task;
        }
    }

    private static async Task<(TestHost Host, HangingVideoFrames Frames, long PhotoId)> LibraryWithStuckBackgroundAsync(int videos)
    {
        var frames = new HangingVideoFrames();
        var host = new TestHost(s => s.AddSingleton<IVideoFrameExtractor>(frames));
        var settings = host.Get<ISettingsStore>();
        settings.Save(settings.Load() with { MaxBackgroundWorkers = 2 });
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("lib");
        for (var i = 0; i < videos; i++) Fixtures.QuickTime(Path.Combine(dir, $"v{i}.mov"), TimeSpan.FromMinutes(1), new DateTime(2020, 1, 1).AddDays(i));
        Fixtures.Jpeg(Path.Combine(dir, "IMG_0529.JPG"), new Fixtures.PhotoSpec { Width = 1600, Height = 1200, Seed = 529 });
        await host.Import.ImportAsync(new ImportRequest([dir], ImportMode.AddInPlace), null, CancellationToken.None);
        var photo = (await host.AllAsync()).Single(a => a.MediaType == MediaType.Photo);
        return (host, frames, photo.Id);
    }

    /// <summary>
    /// Passes until two videos hold both slots of the background. One is not always enough: on a busy PC reading a photo or the
    /// catalog can take longer than the time limit too, and that slot comes back. The limits are for a disk that stops for a while.
    /// </summary>
    private static async Task UntilTwoAreStuckAsync(ThumbnailService thumbs, HangingVideoFrames frames)
    {
        var sw = Stopwatch.StartNew();
        while (thumbs.Stats is not { DecodesRunning: 2, DecodesPastTimeout: 2 } || frames.Started < 2)
        {
            Assert.True(sw.Elapsed < TimeSpan.FromMinutes(2), $"{thumbs.Stats}, {frames.Started} started");
            await thumbs.ProcessPendingAsync(40, CancellationToken.None).WaitAsync(TimeSpan.FromMinutes(1));
        }
    }

    [Fact]
    public async Task Opening_a_photo_is_not_blocked_by_stuck_background_thumbnails()
    {
        var (host, frames, photoId) = await LibraryWithStuckBackgroundAsync(videos: 6);
        await using var _ = host;
        var thumbs = host.Get<ThumbnailService>();

        using var stopBackground = new CancellationTokenSource();
        var background = Task.Run(() => thumbs.ProcessPendingAsync(40, stopBackground.Token));
        var sw = Stopwatch.StartNew();
        // The time counts from the moment they are stuck: getting there takes longer when the disk is busy with something else.
        while (frames.Started < 2 && sw.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(20);
        Assert.True(frames.Started >= 2, "background work should be stuck in poster-frame extraction");

        sw.Restart();
        using var viewer = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var preview = await thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Large, ViewerCancellation(viewer));
        Assert.NotNull(preview);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"viewer preview took {sw.Elapsed}");
        stopBackground.Cancel();
    }

    [Fact]
    public async Task Stuck_background_decodes_stay_counted_are_never_relaunched_and_never_block_the_foreground()
    {
        var (host, frames, photoId) = await LibraryWithStuckBackgroundAsync(videos: 3);
        await using var _ = host;
        var thumbs = host.Get<ThumbnailService>();
        thumbs.GenerationTimeout = TimeSpan.FromMilliseconds(300);

        // The background pass ends (it does not wait for ever behind the stuck decodes). On a busy PC a photo or the catalog
        // can take more than the 300 ms too: passes go on until both slots are held by videos...
        await UntilTwoAreStuckAsync(thumbs, frames);

        // ...and more of them change nothing.
        for (var i = 0; i < 3; i++) await thumbs.ProcessPendingAsync(40, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));

        // A timeout is not a cancellation: the two stuck native calls still hold their slots and are counted, and no
        // third one is started (the lane is full of stuck work, so it stops instead of piling up more).
        var stats = thumbs.Stats;
        Assert.Equal(2, frames.Started);
        Assert.Equal(2, stats.DecodesRunning);
        Assert.Equal(2, stats.DecodesPastTimeout);
        Assert.Equal(2, stats.BackgroundBusy);

        // The photo the user opens is unaffected (normal time limit again: only the stuck decodes needed the short one).
        thumbs.GenerationTimeout = TimeSpan.FromSeconds(30);
        using var viewer = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.NotNull(await thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Large, ThumbnailPriority.Viewer, viewer.Token));
        Assert.NotNull(await thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Small, ThumbnailPriority.Interactive, viewer.Token));
        Assert.Equal(2, frames.Started);
    }

    [Fact]
    public async Task The_slots_of_decodes_that_never_come_back_are_free_again_after_a_while()
    {
        // Windows dropped one of seven video thumbnails without ever completing it: each one kept a slot until the app was
        // closed, and after four of them no thumbnail was made in the background any more (2026-12-24).
        var (host, frames, photoId) = await LibraryWithStuckBackgroundAsync(videos: 3);
        await using var _ = host;
        var thumbs = host.Get<ThumbnailService>();
        thumbs.GenerationTimeout = TimeSpan.FromMilliseconds(300);
        // Well over what the pass takes on a busy PC: with 700 ms the first slot was sometimes back before the pass ended.
        thumbs.SlotWriteOff = TimeSpan.FromSeconds(3);

        await UntilTwoAreStuckAsync(thumbs, frames);
        var started = frames.Started; // the third one too, when the PC was so busy that a slot came back before two were stuck
        var sw = Stopwatch.StartNew();
        while (thumbs.Stats.BackgroundBusy > 0 && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
        Assert.Equal((0, 0, 0), (thumbs.Stats.BackgroundBusy, thumbs.Stats.DecodesRunning, thumbs.Stats.DecodesPastTimeout));

        thumbs.GenerationTimeout = TimeSpan.FromSeconds(30);
        Assert.NotNull(await thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Small, ThumbnailPriority.Background, CancellationToken.None));
        Assert.Equal(started, frames.Started);
    }

    [Fact]
    public async Task A_grid_decode_stuck_past_the_timeout_does_not_hold_the_background_pass_for_ever()
    {
        // Seen in the UI suite (2026-11-21): one shell video thumbnail on the grid lane ran for minutes; the lane stayed
        // busy, ForegroundBusy stayed true, and the background pass yielded the whole time (ETA 1 h 34 min for 66 clips).
        var (host, frames, _) = await LibraryWithStuckBackgroundAsync(videos: 1);
        await using var _ = host;
        var thumbs = host.Get<ThumbnailService>();
        thumbs.GenerationTimeout = TimeSpan.FromMilliseconds(300);
        var video = (await host.AllAsync()).Single(a => a.MediaType == MediaType.Video);

        Assert.Null(await thumbs.GetOrCreateAsync(video.Id, ThumbnailSize.Small, CancellationToken.None)); // times out, keeps its slot
        Assert.Equal(1, frames.Started);
        Assert.Equal(1, thumbs.BusyWorkers.Interactive);

        // Past the 2 s "the user just asked for tiles" window, a stuck decode is not the user waiting.
        await Task.Delay(TimeSpan.FromSeconds(2.2));
        Assert.False(thumbs.ForegroundBusy, "a decode past its timeout keeps the background pass waiting");
        Assert.Equal(1, thumbs.BusyWorkers.Interactive); // still counted, never relaunched
    }

    [Fact]
    public async Task Tiles_asking_again_while_every_grid_slot_is_stuck_do_not_hold_the_background_pass()
    {
        var (host, frames, photoId) = await LibraryWithStuckBackgroundAsync(videos: 3);
        await using var _ = host;
        var thumbs = host.Get<ThumbnailService>();
        thumbs.GenerationTimeout = TimeSpan.FromMilliseconds(300);
        var videos = (await host.AllAsync()).Where(a => a.MediaType == MediaType.Video).Select(a => a.Id).ToList();

        // Fill every grid slot with a decode that never returns.
        await Task.WhenAll(videos.Select(id => thumbs.GetOrCreateAsync(id, ThumbnailSize.Small, CancellationToken.None)));
        await Task.Delay(TimeSpan.FromSeconds(2.2));
        Assert.False(thumbs.ForegroundBusy);

        // Tiles keep asking (scrolling, a screen reader walking the grid): the stalled grid answers at once, and the
        // background pass is not told to wait for it.
        for (var i = 0; i < 10; i++)
        {
            Assert.Null(await thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Small, CancellationToken.None));
            Assert.False(thumbs.ForegroundBusy, $"request {i} made the background pass wait behind a stalled grid ({thumbs.Stats.ForegroundReason})");
        }
    }

    [Fact]
    public async Task Same_preview_requested_twice_is_generated_once_and_in_flight_entries_are_cleared()
    {
        var (host, _, photoId) = await LibraryWithStuckBackgroundAsync(videos: 0);
        await using var __ = host;
        var thumbs = host.Get<ThumbnailService>();
        var a = thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Large, CancellationToken.None);
        var b = thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Large, CancellationToken.None);
        Assert.Equal(await a, await b);
        Assert.Equal((0, 0), thumbs.BusyWorkers);

        // A caller that gives up does not leave a stuck entry: a later request still gets the file.
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Small, cancelled.Token));
        Assert.NotNull(await thumbs.GetOrCreateAsync(photoId, ThumbnailSize.Small, CancellationToken.None));
        Assert.Single(Directory.EnumerateFiles(Path.GetDirectoryName((await a)!.Path)!, "*", SearchOption.TopDirectoryOnly), f => f == a.Result!.Path);
        Assert.Empty(Directory.EnumerateFiles(host.Get<ILibraryContext>().Current!.ThumbnailsPath, "*.tmp", SearchOption.AllDirectories));
    }

    /// <summary>Poster frames that wait until they are told to go on.</summary>
    private sealed class HeldVideoFrames : IVideoFrameExtractor
    {
        public TaskCompletionSource GoOn { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public System.Collections.Concurrent.ConcurrentBag<string> Started { get; } = [];

        public async Task<RasterImage?> ExtractPosterFrameAsync(string path, int maxLongSide, CancellationToken cancellationToken)
        {
            Started.Add(Path.GetFileName(path));
            await GoOn.Task;
            return null;
        }
    }

    [Fact]
    public async Task Tiles_that_went_by_while_scrolling_are_never_decoded()
    {
        var frames = new HeldVideoFrames();
        await using var host = new TestHost(s => s.AddSingleton<IVideoFrameExtractor>(frames));
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("lib");
        for (var i = 0; i < 24; i++) Fixtures.QuickTime(Path.Combine(dir, $"v{i:00}.mov"), TimeSpan.FromMinutes(1), new DateTime(2020, 1, 1).AddDays(i));
        await host.Import.ImportAsync(new ImportRequest([dir], ImportMode.AddInPlace), null, CancellationToken.None);
        var tiles = (await host.AllAsync()).OrderBy(a => a.FileName).ToList();
        var thumbs = host.Get<ThumbnailService>();

        // The first ones take every slot of the grid, and the next ones wait for their turn...
        using var scrolledAway = new CancellationTokenSource();
        var first = new List<Task>();
        while (thumbs.Stats.InteractiveWaiting == 0)
        {
            first.Add(thumbs.GetOrCreateAsync(tiles[first.Count].Id, ThumbnailSize.Small, CancellationToken.None));
            while (thumbs.Stats is var s && s.InteractiveBusy + s.InteractiveWaiting < first.Count) await Task.Delay(1);
        }

        var wentBy = tiles.Skip(first.Count).Take(5).Select(t => thumbs.GetOrCreateAsync(t.Id, ThumbnailSize.Small, scrolledAway.Token)).ToList();
        while (thumbs.Stats.InteractiveWaiting < 6) await Task.Delay(5);

        // ...but the user goes on scrolling, and stops at another one.
        scrolledAway.Cancel();
        foreach (var tile in wentBy) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tile);
        var stopped = thumbs.GetOrCreateAsync(tiles[^1].Id, ThumbnailSize.Small, CancellationToken.None);
        frames.GoOn.SetResult();
        await Task.WhenAll(first.Append(stopped)).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(tiles.Take(first.Count).Append(tiles[^1]).Select(t => t.FileName).Order(), frames.Started.Order());
    }

    private static CancellationToken ViewerCancellation(CancellationTokenSource cts) => cts.Token;
}
