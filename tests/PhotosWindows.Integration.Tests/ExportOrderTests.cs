using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Export;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>Several photos are exported at once: the result has to be the one of exporting them one by one.</summary>
public class ExportOrderTests
{
    [Theory]
    [InlineData(ExportKind.Edited)]
    [InlineData(ExportKind.Original)]
    public async Task Names_and_contents_are_those_of_exporting_one_by_one(ExportKind kind)
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        // The same few names in every folder, as a camera writes them, and of very different sizes: they end in any order.
        for (var folder = 0; folder < 6; folder++)
        {
            for (var i = 0; i < 4; i++)
            {
                var side = 60 + (folder * 4 + i) * 37 % 11 * 150;
                Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), $"card{folder}", $"IMG_{i}.jpg"), new Fixtures.PhotoSpec { Seed = folder * 4 + i, Width = side, Height = side });
            }
        }

        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var ids = (await host.AllAsync()).Select(a => a.Id).Order().ToList();
        Assert.Equal(24, ids.Count);
        // One in the middle has lost its original and another does not exist: they fail, and take no name.
        File.Delete(library.Resolve((await host.Assets.GetOriginalFileAsync(ids[9], CancellationToken.None))!));
        ids.Insert(5, 999_999);

        host.Export.Parallelism = 1;
        var expected = await ExportToAsync("one by one");
        host.Export.Parallelism = 8;
        for (var round = 0; round < 4; round++)
        {
            Assert.Equal(expected, await ExportToAsync("together " + round));
        }

        async Task<List<string>> ExportToAsync(string name)
        {
            var folder = Path.Combine(host.Root, name);
            var reports = new List<ExportProgress>();
            var results = await host.Export.ExportAsync(ids, folder, new ExportOptions { Kind = kind }, new SyncProgress<ExportProgress>(reports.Add), CancellationToken.None);
            Assert.Equal(ids, results.Select(r => r.AssetId));
            Assert.Equal(2, results.Count(r => r.Error is not null));
            Assert.Equal(reports.Select(r => r.Done).Order(), reports.Select(r => r.Done));
            Assert.Equal(results.Sum(r => r.OutputPaths.Count), Directory.GetFiles(folder).Length);
            return results.Select(r => $"{r.AssetId} {r.Error is null} {string.Join('|', r.OutputPaths.Select(p => Path.GetFileName(p) + " " + Fixtures.Sha256(p)))}").ToList();
        }
    }

    [Fact]
    public async Task Cancelling_leaves_no_half_made_file()
    {
        // The tenth photo is not ready until the export is cancelled: the first nine get their name, and the ones behind it
        // are waiting for their turn. On a computer that finishes them all at once there would be nothing left to cancel.
        long tenth = 0;
        using var cancel = new CancellationTokenSource();
        await using var host = new TestHost(s => s.Intercept<IAssetRepository>((method, args) =>
        {
            if (method == nameof(IAssetRepository.GetAsync) && tenth != 0 && args[0] is long id && id == tenth) Assert.True(cancel.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(60)));
        }));
        await host.CreateLibraryAsync();
        for (var i = 0; i < 30; i++) Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i, Width = 900, Height = 700 });
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        var ids = (await host.AllAsync()).Select(a => a.Id).ToList();
        var folder = Path.Combine(host.Root, "out");
        host.Export.Parallelism = 8;
        tenth = ids[9];
        var progress = new SyncProgress<ExportProgress>(p =>
        {
            if (p.Done != 9) return;
            // Some of those behind are already written, with a provisional name.
            Assert.True(SpinWait.SpinUntil(() => new DirectoryInfo(folder).GetFiles("*" + PathSafety.PartialSuffix).Count(f => f.Length > 0) >= 2, TimeSpan.FromSeconds(60)));
            cancel.Cancel();
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => host.Export.ExportAsync(ids, folder, new ExportOptions(), progress, cancel.Token));

        var files = Directory.GetFiles(folder);
        Assert.Equal(9, files.Length);
        Assert.All(files, f => Assert.Equal(".jpg", Path.GetExtension(f)));
    }
}

public class MemoryBudgetTests
{
    [Fact]
    public async Task Lets_in_what_fits_in_the_order_it_asked()
    {
        var budget = new MemoryBudget(100);
        var first = await budget.EnterAsync(60, CancellationToken.None);
        var second = budget.EnterAsync(60, CancellationToken.None);
        var small = budget.EnterAsync(10, CancellationToken.None);
        Assert.False(second.IsCompleted);
        Assert.False(small.IsCompleted); // it would fit, but what is big would wait for ever behind what is small

        first.Dispose();
        first.Dispose(); // twice gives nothing extra back
        using var a = await second.WaitAsync(TimeSpan.FromSeconds(10));
        using var b = await small.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(budget.EnterAsync(40, CancellationToken.None).IsCompleted);
    }

    [Fact]
    public async Task Something_bigger_than_everything_goes_in_alone()
    {
        var budget = new MemoryBudget(100);
        var small = await budget.EnterAsync(1, CancellationToken.None);
        var huge = budget.EnterAsync(5_000, CancellationToken.None);
        Assert.False(huge.IsCompleted);
        small.Dispose();
        var inside = await huge.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(budget.EnterAsync(1, CancellationToken.None).IsCompleted);
        inside.Dispose();
    }

    [Fact]
    public async Task Giving_up_does_not_block_the_ones_behind()
    {
        var budget = new MemoryBudget(100);
        using var first = await budget.EnterAsync(60, CancellationToken.None);
        using var cancel = new CancellationTokenSource();
        var given = budget.EnterAsync(80, cancel.Token);
        var behind = budget.EnterAsync(40, CancellationToken.None);
        Assert.False(behind.IsCompleted);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => given);
        using var inside = await behind.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Never_goes_over_whatever_happens_at_once()
    {
        var budget = new MemoryBudget(100);
        var used = 0;
        var most = 0;
        await Parallel.ForAsync(0, 2_000, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (i, _) =>
        {
            var cost = 1 + i * 7 % 45;
            using var cancel = new CancellationTokenSource();
            var entering = budget.EnterAsync(cost, cancel.Token);
            if (i % 5 == 0) cancel.Cancel();
            try
            {
                using var room = await entering;
                var now = Interlocked.Add(ref used, cost);
                Assert.InRange(now, 0, 100);
                InterlockedMax(ref most, now);
                await Task.Yield();
                Interlocked.Add(ref used, -cost);
            }
            catch (OperationCanceledException)
            {
                // gave up
            }
        });

        Assert.Equal(0, used);
        Assert.InRange(most, 50, 100);
        using var all = await budget.EnterAsync(100, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)); // everything was given back
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int seen;
        while ((seen = Volatile.Read(ref target)) < value) Interlocked.CompareExchange(ref target, value, seen);
    }
}

public class CatalogActivityTests
{
    [Fact]
    public async Task Every_change_of_the_catalog_is_announced_and_reading_is_not()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), "a.jpg"));
        var activity = host.Get<CatalogActivity>();

        var change = activity.NextChange;
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        await change.WaitAsync(TimeSpan.FromSeconds(10));
        var id = Assert.Single(await host.AllAsync()).Id;

        change = activity.NextChange;
        await host.AllAsync();
        await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None);
        await Task.Delay(100);
        Assert.False(change.IsCompleted);

        await host.Organization.SetFavoriteAsync([id], true, CancellationToken.None);
        await change.WaitAsync(TimeSpan.FromSeconds(10));

        // One thumbnail made: the bar that counts them has to know.
        change = activity.NextChange;
        while (await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None) > 0)
        {
        }

        await change.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_photo_in_the_trash_is_not_a_pending_thumbnail()
    {
        // The background pass leaves out what is in the trash, but the count did not: its progress bar never went away.
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        for (var i = 0; i < 3; i++) Fixtures.Jpeg(Path.Combine(host.SourceDir("in"), $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(host.SourceDir("in"), ImportMode.CopyToLibrary);
        await host.Organization.MoveToTrashAsync([(await host.AllAsync())[0].Id], CancellationToken.None);

        while (await host.Thumbnails.ProcessPendingAsync(10, CancellationToken.None) > 0)
        {
        }

        Assert.Equal(0, await host.Assets.CountPendingThumbnailsAsync(CancellationToken.None));
    }
}
