using System.Collections.Concurrent;
using System.Diagnostics;
using PhotosWindows.Application.Common;

namespace PhotosWindows.Integration.Tests;

public class LatestProgressTests
{
    [Fact]
    public async Task A_burst_is_shown_a_few_times_and_ends_with_the_last_report()
    {
        var shown = new ConcurrentQueue<int>();
        var progress = new LatestProgress<int>(show => show(), shown.Enqueue, TimeSpan.FromMilliseconds(50));
        var sw = Stopwatch.StartNew();
        var last = 0;
        while (sw.ElapsedMilliseconds < 300) progress.Report(++last);
        var reported = sw.ElapsedMilliseconds;
        while (shown.LastOrDefault() != last && sw.ElapsedMilliseconds < 5000) await Task.Delay(10);

        Assert.Equal(last, shown.Last());
        Assert.InRange(shown.Count, 2, 2 + (int)(reported / 50));
        Assert.Equal(shown.Order(), shown);
    }

    [Fact]
    public void Only_one_update_waits_while_the_window_is_busy()
    {
        var waiting = new List<Action>();
        var shown = new List<int>();
        var progress = new LatestProgress<int>(waiting.Add, shown.Add);
        for (var i = 1; i <= 1000; i++) progress.Report(i);
        Assert.Single(waiting);

        waiting[0]();
        Assert.Equal([1000], shown);
    }

    [Fact]
    public void The_first_report_is_shown_at_once()
    {
        var shown = new List<string>();
        new LatestProgress<string>(show => show(), shown.Add, TimeSpan.FromHours(1)).Report("copying");
        Assert.Equal(["copying"], shown);
    }
}
