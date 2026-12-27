using Microsoft.Extensions.DependencyInjection;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>Failures found while reviewing the code (December 2026): each test failed before its fix.</summary>
public class RobustnessTests
{
    private static Task<IReadOnlyList<AssetSummary>> Visible(TestHost host) => host.AllAsync();

    [Fact]
    public async Task One_file_with_an_unexpected_error_does_not_stop_the_import()
    {
        // The metadata of a damaged file can make a library throw anything, not only I/O errors.
        await using var host = new TestHost(s => s.Intercept<IMetadataReader>((method, args) =>
        {
            if (method == "Read" && ((string)args[0]!).EndsWith("bad.jpg", StringComparison.Ordinal)) throw new NotSupportedException("odd file");
        }));
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        Fixtures.Jpeg(Path.Combine(dir, "bad.jpg"), new Fixtures.PhotoSpec { Seed = 1 });
        for (var i = 0; i < 5; i++) Fixtures.Jpeg(Path.Combine(dir, $"good{i}.jpg"), new Fixtures.PhotoSpec { Seed = 10 + i });

        var result = await host.ImportAsync(dir, ImportMode.AddInPlace);

        Assert.Equal((5, 1), (result.NewAssetIds.Count, result.Failed));
        Assert.Equal(ImportJobStatus.CompletedWithErrors, result.Status);
    }

    [Fact]
    public async Task A_copy_of_a_file_that_failed_is_imported_not_reported_as_a_duplicate()
    {
        // Two identical files; saving the first one fails. The second is the only chance to keep that photo.
        var fail = 1;
        await using var host = new TestHost(s => s.Intercept<IAssetRepository>((method, _) =>
        {
            if (method == "InsertAsync" && Interlocked.Exchange(ref fail, 0) == 1) throw new IOException("disk hiccup");
        }));
        var settings = host.Get<ISettingsStore>();
        settings.Save(settings.Load() with { MaxBackgroundWorkers = 1 });
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        var first = Fixtures.Jpeg(Path.Combine(dir, "a.jpg"), new Fixtures.PhotoSpec { Seed = 1 });
        File.Copy(first, Path.Combine(dir, "b.jpg"));

        var result = await host.ImportAsync(dir, ImportMode.CopyToLibrary);

        Assert.Equal((1, 1, 0), (result.NewAssetIds.Count, result.Failed, result.Duplicates));
        Assert.Single(await Visible(host));
    }

    [Fact]
    public async Task Copying_onto_a_name_already_taken_leaves_the_existing_file_alone()
    {
        await using var host = new TestHost();
        var source = Fixtures.Jpeg(Path.Combine(host.Sources, "a.jpg"));
        var taken = Path.Combine(host.Root, "taken.pwpartial");
        await File.WriteAllTextAsync(taken, "another worker's finished copy");

        await Assert.ThrowsAnyAsync<IOException>(() => FileHashing.CopyWithHashAsync(source, taken, CancellationToken.None));

        Assert.Equal("another worker's finished copy", await File.ReadAllTextAsync(taken));
    }

    [Fact]
    public async Task Many_files_with_the_same_name_are_all_copied()
    {
        // Memory cards and phones repeat names: the workers compete for the same target name in the same month. Ten times:
        // two of them ended with the same name once in many runs (GitHub Actions, Linux, 2026-12-27).
        await using var cards = new TestHost();
        var dir = cards.SourceDir("cards");
        for (var i = 0; i < 120; i++) Fixtures.Jpeg(Path.Combine(dir, $"card{i:000}", "IMG_0001.JPG"), new Fixtures.PhotoSpec { Seed = i, Width = 40, Height = 30 });
        for (var round = 0; round < 10; round++)
        {
            await using var host = new TestHost();
            var settings = host.Get<ISettingsStore>();
            settings.Save(settings.Load() with { MaxBackgroundWorkers = 8 });
            await host.CreateLibraryAsync();

            var result = await host.ImportAsync(dir, ImportMode.CopyToLibrary);

            var failures = (await host.Jobs.GetItemsAsync(result.JobId, null, CancellationToken.None)).Where(i => i.Status == ImportItemStatus.Failed).Select(i => i.Message);
            Assert.True(result.Failed == 0, $"round {round}: {string.Join("; ", failures)}");
            Assert.Equal(120, result.NewAssetIds.Count);
            var originals = host.Get<ILibraryContext>().Current!.OriginalsPath;
            Assert.Equal(120, Directory.EnumerateFiles(originals, "*.JPG", SearchOption.AllDirectories).Count());
            Assert.Empty(Directory.EnumerateFiles(originals, "*" + PathSafety.PartialSuffix, SearchOption.AllDirectories));
        }
    }

    [Fact]
    public async Task Opening_another_library_never_sends_a_running_import_to_it()
    {
        LibraryInfo? other = null;
        TestHost? running = null;
        var reads = 0;
        await using var host = new TestHost(s => s.Intercept<IMetadataReader>((method, _) =>
        {
            if (method == "Read" && Interlocked.Increment(ref reads) == 3) running!.Libs.OpenAsync(other!.RootPath, CancellationToken.None).GetAwaiter().GetResult();
        }));
        running = host;
        var settings = host.Get<ISettingsStore>();
        settings.Save(settings.Load() with { MaxBackgroundWorkers = 1 });
        other = await host.CreateLibraryAsync("Other");
        var first = await host.CreateLibraryAsync("First");
        var dir = host.SourceDir("in");
        for (var i = 0; i < 12; i++) Fixtures.Jpeg(Path.Combine(dir, $"p{i:00}.jpg"), new Fixtures.PhotoSpec { Seed = i });

        try
        {
            await host.ImportAsync(dir, ImportMode.CopyToLibrary);
        }
        catch (InvalidOperationException)
        {
            // Stopping with an error is fine; writing to the other library is not.
        }

        Assert.Equal(other.RootPath, host.Get<ILibraryContext>().Current!.RootPath);
        Assert.Empty(await Visible(host));
        Assert.Empty(await host.Jobs.GetJobsAsync(10, CancellationToken.None));

        // Back in the first library the job can be resumed and nothing is lost.
        await host.Libs.OpenAsync(first.RootPath, CancellationToken.None);
        var job = Assert.Single(await host.Jobs.GetJobsAsync(10, CancellationToken.None));
        await host.Import.ResumeAsync(job.Id, null, CancellationToken.None);
        Assert.Equal(12, (await Visible(host)).Count);
    }

    /// <summary>Blocks every render until released, like slow decodes that fill the worker lane.</summary>
    private sealed class GatedRenders
    {
        public ManualResetEventSlim Open { get; } = new(false);
        public int Waiting;

        public void Before(string method, object?[] args)
        {
            if (method != "RenderAsync" || args[0] is not string) return;
            Interlocked.Increment(ref Waiting);
            Open.Wait(TimeSpan.FromSeconds(20));
        }
    }

    [Fact]
    public async Task A_thumbnail_queued_before_opening_another_library_never_shows_a_photo_of_that_library()
    {
        var gate = new GatedRenders();
        await using var host = new TestHost(s => s.Intercept<IImageRenderer>(gate.Before));
        var settings = host.Get<ISettingsStore>();
        settings.Save(settings.Load() with { MaxBackgroundWorkers = 1 });

        gate.Open.Set();
        var other = await host.CreateLibraryAsync("Other");
        var otherDir = host.SourceDir("other");
        for (var i = 0; i < 6; i++) Fixtures.Jpeg(Path.Combine(otherDir, $"o{i}.jpg"), new Fixtures.PhotoSpec { Seed = 100 + i });
        await host.ImportAsync(otherDir, ImportMode.AddInPlace);
        var first = await host.CreateLibraryAsync("First");
        var dir = host.SourceDir("first");
        for (var i = 0; i < 6; i++) Fixtures.Jpeg(Path.Combine(dir, $"f{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        gate.Open.Reset();

        // The grid's lane is full (2 slots) and more tiles wait behind it when the user opens the other library.
        var requests = (await Visible(host)).Select(a => Task.Run(() => host.Thumbnails.GetOrCreateAsync(a.Id, ThumbnailSize.Small, CancellationToken.None))).ToList();
        // All six must be queued before the switch: one that starts later rightly belongs to the library open by then.
        Assert.True(SpinWait.SpinUntil(() => host.Thumbnails.Stats is { InteractiveBusy: 2, InteractiveWaiting: 4 } && Volatile.Read(ref gate.Waiting) >= 2, 20_000), host.Thumbnails.Stats.ToString());
        await host.Libs.OpenAsync(other.RootPath, CancellationToken.None);
        gate.Open.Set();
        await Task.WhenAll(requests.Select(async r => { try { await r; } catch (OperationCanceledException) { } }));

        // Nothing of the first library's work is recorded in the other one...
        Assert.All(await Visible(host), a => Assert.Equal(ThumbnailState.Pending, a.ThumbnailState));
        // ...and whatever was cached for the first library is really its own photo.
        await host.Libs.OpenAsync(first.RootPath, CancellationToken.None);
        foreach (var photo in await Visible(host))
        {
            var cached = host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small);
            if (cached is null) continue;
            var original = (await host.Assets.GetOriginalFileAsync(photo.Id, CancellationToken.None))!.StoredPath;
            Assert.Equal(await Rendered(host, original), await cached.ReadAsync(CancellationToken.None));
        }
    }

    private static async Task<byte[]> Rendered(TestHost host, string file) =>
        (await host.Get<IImageRenderer>().RenderAsync(file, FormatFamily.Jpeg, EditRecipe.Identity, (int)ThumbnailSize.Small, EncodeOptions.ThumbnailJpeg, CancellationToken.None)).Encoded;

    [Fact]
    public async Task An_empty_cached_thumbnail_is_made_again()
    {
        // A power cut right after the rename can leave a file without content.
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        Fixtures.Jpeg(Path.Combine(dir, "a.jpg"));
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        var photo = Assert.Single(await Visible(host));
        var path = (await host.Thumbnails.GetOrCreateAsync(photo.Id, ThumbnailSize.Large, CancellationToken.None))!.Path;
        await File.WriteAllBytesAsync(path!, []);

        Assert.Null(host.Thumbnails.TryGetCached(photo, ThumbnailSize.Large));
        Assert.Equal(path, (await host.Thumbnails.GetOrCreateAsync(photo.Id, ThumbnailSize.Large, CancellationToken.None))!.Path);
        Assert.True(new FileInfo(path!).Length > 0);

        // The small ones, which are kept together.
        var small = (await host.Thumbnails.GetOrCreateAsync(photo.Id, ThumbnailSize.Small, CancellationToken.None))!.Jpeg;
        await host.Get<IThumbnailStore>().SaveAsync(host.Get<ILibraryContext>().Current!, photo.Uid, new StoredThumbnail([], 0, 2));
        Assert.Null(host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small));
        Assert.Equal(small, (await host.Thumbnails.GetOrCreateAsync(photo.Id, ThumbnailSize.Small, CancellationToken.None))!.Jpeg);
        Assert.Equal(small, host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small)!.Jpeg);
    }

    [Fact]
    public async Task Moving_or_clearing_the_cache_queues_every_thumbnail_again()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        for (var i = 0; i < 4; i++) Fixtures.Jpeg(Path.Combine(dir, $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        while (await host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None) > 0) { }
        Assert.Equal(0, (await host.Assets.GetStatisticsAsync(CancellationToken.None)).PendingThumbnails);

        // The new folder starts empty: without this, nothing would refill it until each photo is seen again.
        await host.Libs.SetCacheLocationAsync(Path.Combine(host.Root, "elsewhere"), CancellationToken.None);
        Assert.Equal(4, (await host.Assets.GetStatisticsAsync(CancellationToken.None)).PendingThumbnails);

        while (await host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None) > 0) { }
        await host.Organization.MoveToTrashAsync([(await Visible(host))[0].Id], CancellationToken.None);
        await host.Libs.ClearCacheAsync(CancellationToken.None);
        Assert.Equal(4, (await host.Assets.GetStatisticsAsync(CancellationToken.None)).PendingThumbnails);
    }

    [Fact]
    public async Task A_failed_catalog_restore_leaves_the_library_open_and_intact()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        Fixtures.Jpeg(Path.Combine(dir, "a.jpg"));
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        var backup = await host.Backup.CreateBackupAsync(Path.Combine(host.Root, "backups"), true, null, CancellationToken.None);
        // The catalog cannot be replaced: something that cannot be overwritten has the name of the incoming copy.
        Directory.CreateDirectory(host.Get<ILibraryContext>().Current!.DatabasePath + ".restore");
        await Assert.ThrowsAnyAsync<Exception>(() => host.Backup.RestoreCatalogInPlaceAsync(backup, CancellationToken.None));

        Assert.NotNull(host.Get<ILibraryContext>().Current);
        Assert.Single(await Visible(host));
    }
}
