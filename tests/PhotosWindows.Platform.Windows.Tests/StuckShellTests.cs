using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Storage.FileProperties;

namespace PhotosWindows.Platform.Windows.Tests;

/// <summary>
/// Windows sometimes never answers when asked for the thumbnail of a video (1 of 120 in the UI suite of 2026-12-24). That
/// kept a place of the thumbnail queue for as long as the app was open, and the video without a picture.
/// </summary>
public sealed class StuckShellTests(MediaFoundationFrameReaderTests.Clips clips) : IClassFixture<MediaFoundationFrameReaderTests.Clips>
{
    private string Clip => clips.Get("stuck-shell.mp4", "-f lavfi -i testsrc=s=320x240:r=10:d=1 {H264}");

    [SkippableFact]
    public async Task A_video_whose_shell_thumbnail_never_comes_gets_a_decoded_frame()
    {
        var asked = 0;
        var never = new TaskCompletionSource<StorageItemThumbnail>();
        var extractor = new WindowsVideoFrameExtractor(NullLogger<WindowsVideoFrameExtractor>.Instance, (_, _) => { Interlocked.Increment(ref asked); return never.Task; }, TimeSpan.FromMilliseconds(300));
        var path = Clip;

        var sw = Stopwatch.StartNew();
        for (var i = 0; i < 5; i++)
        {
            var frame = await extractor.ExtractPosterFrameAsync(path, 360, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotNull(frame);
            Assert.Equal(320, frame.Width);
        }

        Assert.Equal(2, asked); // two are waiting for an answer: the shell is not asked again meanwhile
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");

        never.SetException(new System.Runtime.InteropServices.COMException("late failure")); // it answers at last: it is asked again
        await extractor.ExtractPosterFrameAsync(path, 360, CancellationToken.None);
        Assert.Equal(3, asked);
    }

    /// <summary>
    /// The answer comes on a thread of the shell that ends at once, and took the image decoder with it: about one of seven
    /// was lost when six videos were asked for together, which is what a page of the grid does (see OrdinaryThread).
    /// </summary>
    [SkippableFact]
    public async Task No_thumbnail_is_lost_when_several_videos_are_asked_for_at_once()
    {
        var extractor = new WindowsVideoFrameExtractor(NullLogger<WindowsVideoFrameExtractor>.Instance);
        var path = Clip;
        for (var wave = 0; wave < 40; wave++)
        {
            var frames = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => extractor.ExtractPosterFrameAsync(path, 360, CancellationToken.None))));
            Assert.All(frames, Assert.NotNull);
            Assert.Equal(0, extractor.ShellTimeouts);
        }
    }

    /// <summary>"Busy" is not "this video cannot be shown": that one is written down and never tried again.</summary>
    [SkippableFact]
    public async Task With_the_decoder_of_windows_stuck_a_video_is_left_for_later()
    {
        var closed = new NativeCallGuard(TimeSpan.FromSeconds(1), maxStuck: 0);
        var extractor = new WindowsVideoFrameExtractor(NullLogger<WindowsVideoFrameExtractor>.Instance, (_, _) => throw new System.Runtime.InteropServices.COMException("no thumbnail"), TimeSpan.FromSeconds(1), closed);
        await Assert.ThrowsAsync<PhotosWindows.Application.Abstractions.DecoderBusyException>(() => extractor.ExtractPosterFrameAsync(Clip, 360, CancellationToken.None));
    }

    [Fact]
    public async Task A_call_that_is_lost_for_good_stops_counting_after_a_while()
    {
        var guard = new NativeCallGuard(TimeSpan.FromMilliseconds(20), maxStuck: 1, writeOff: TimeSpan.FromMilliseconds(100));
        Assert.Equal((false, 0), await guard.RunAsync(() => new TaskCompletionSource<int>().Task));
        Assert.False(guard.IsOpen);
        Assert.True(SpinWait.SpinUntil(() => guard.IsOpen, 5000));
        Assert.Equal((1, 0), (guard.TimedOut, guard.Stuck));
    }

    [Fact]
    public async Task What_a_late_call_returns_is_discarded_once_and_calls_go_on()
    {
        var guard = new NativeCallGuard(TimeSpan.FromMilliseconds(50), maxStuck: 1);
        var late = new TaskCompletionSource<string>();
        var discarded = new List<string>();
        Assert.Equal((false, null), await guard.RunAsync(() => late.Task, discarded.Add));
        Assert.False(guard.IsOpen);
        late.SetResult("late");
        Assert.True(SpinWait.SpinUntil(() => guard.IsOpen, 5000));
        Assert.Equal(["late"], discarded);
        Assert.Equal((true, "now"), await guard.RunAsync(() => Task.FromResult("now"), discarded.Add));
        await Assert.ThrowsAsync<InvalidOperationException>(() => guard.RunAsync<string>(() => throw new InvalidOperationException()));
        await Assert.ThrowsAsync<TimeoutException>(() => guard.RunAsync(() => Task.FromException<string>(new TimeoutException()))); // the call's own
        Assert.Single(discarded);
        Assert.Equal(0, guard.Stuck);
    }

    [Fact]
    public async Task A_call_that_ends_as_the_wait_gives_up_is_never_lost_nor_counted()
    {
        var guard = new NativeCallGuard(TimeSpan.FromMilliseconds(15), maxStuck: 1000);
        var discarded = 0;
        var answered = 0;
        await Task.WhenAll(Enumerable.Range(0, 400).Select(async i =>
        {
            var (ok, value) = await guard.RunAsync(async () => { await Task.Delay(14 + (i % 4)); return i; }, _ => Interlocked.Increment(ref discarded));
            if (ok) { Assert.Equal(i, value); Interlocked.Increment(ref answered); }
        }));
        Assert.True(SpinWait.SpinUntil(() => guard.Stuck == 0 && Volatile.Read(ref discarded) + answered == 400, 5000), $"{discarded} + {answered}, stuck {guard.Stuck}");
    }
}
