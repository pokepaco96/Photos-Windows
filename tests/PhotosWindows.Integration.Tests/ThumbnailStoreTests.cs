using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>All the small thumbnails of a library in one file: it is only a cache, and no accident with it may cost more than making them again.</summary>
public class ThumbnailStoreTests : IAsyncLifetime
{
    private readonly TestHost _host = new();
    private LibraryInfo _library = null!;
    private IThumbnailStore _store = null!;

    private string File_ => Path.Combine(_library.ThumbnailsPath, "small.db");

    public async Task InitializeAsync()
    {
        _library = await _host.CreateLibraryAsync();
        _store = _host.Get<IThumbnailStore>();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static byte[] Bytes(int seed)
    {
        var bytes = new byte[8_000 + seed % 7 * 9_000];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private async Task<IReadOnlyList<AssetSummary>> PhotosAsync(int count)
    {
        var dir = _host.SourceDir("in");
        for (var i = 0; i < count; i++) Fixtures.Jpeg(Path.Combine(dir, $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await _host.ImportAsync(dir, ImportMode.AddInPlace);
        while (await _host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None) > 0) { }
        return await _host.AllAsync();
    }

    [Fact]
    public async Task Many_at_once_are_all_kept_and_replaced()
    {
        var uids = Enumerable.Range(0, 600).Select(_ => Guid.NewGuid()).ToList();
        Assert.Null(_store.Read(_library, uids[0]));
        await Parallel.ForAsync(0, uids.Count, new ParallelOptions { MaxDegreeOfParallelism = 32 }, async (i, _) =>
        {
            await _store.SaveAsync(_library, uids[i], new StoredThumbnail(Bytes(i), 0, 2));
            Assert.Equal(Bytes(i), _store.Read(_library, uids[i])!.Jpeg); // at once, not when some batch ends
        });
        await _store.SaveAsync(_library, uids[5], new StoredThumbnail(Bytes(9_000), 3, 2));
        await _store.DeleteAsync(_library, [uids[6], uids[7]]);

        // After closing and opening the library too.
        _host.Libs.Close();
        _library = await _host.Libs.OpenAsync(_library.RootPath, CancellationToken.None);
        for (var i = 0; i < uids.Count; i++)
        {
            var stored = _store.Read(_library, uids[i]);
            if (i is 6 or 7) Assert.Null(stored);
            else Assert.Equal((i == 5 ? 3 : 0, true), (stored!.Version, stored.Jpeg.AsSpan().SequenceEqual(Bytes(i == 5 ? 9_000 : i))));
        }
    }

    [Theory]
    [InlineData("damaged")]
    [InlineData("deleted")]
    [InlineData("cut")]
    [InlineData("not a database")]
    public async Task A_damaged_or_missing_store_only_costs_making_the_thumbnails_again(string accident)
    {
        var photos = await PhotosAsync(8);
        var before = photos.Select(p => _host.Thumbnails.TryGetCached(p, ThumbnailSize.Small)!.Jpeg!).ToList();
        _host.Libs.Close();
        var length = new FileInfo(File_).Length;
        switch (accident)
        {
            case "deleted":
                File.Delete(File_);
                break;
            case "not a database":
                await File.WriteAllTextAsync(File_, new string('x', 40_000));
                break;
            default:
                await using (var f = new FileStream(File_, FileMode.Open))
                {
                    if (accident == "cut") f.SetLength(length / 2);
                    else
                    {
                        f.Position = 200;
                        f.Write(new byte[(int)length - 200]); // the header still says it is a database
                    }
                }

                break;
        }

        await _host.Libs.OpenAsync(_library.RootPath, CancellationToken.None);
        for (var i = 0; i < photos.Count; i++)
        {
            // What the grid does: look for it, and ask for it when there is none. It was already made once: the same bytes.
            var shown = _host.Thumbnails.TryGetCached(photos[i], ThumbnailSize.Small) ?? await _host.Thumbnails.GetOrCreateAsync(photos[i].Id, ThumbnailSize.Small, CancellationToken.None);
            Assert.Equal(before[i], shown!.Jpeg);
        }

        Assert.All(photos, p => Assert.NotNull(_host.Thumbnails.TryGetCached(p, ThumbnailSize.Small)));
    }

    [Fact]
    public async Task Clearing_the_cache_works_while_the_grid_is_reading_it()
    {
        if (!OperatingSystem.IsWindows()) return; // elsewhere a file in use can be deleted: there is nothing to check
        var photos = await PhotosAsync(6);
        using var stop = new CancellationTokenSource();
        var reading = Enumerable.Range(0, 4).Select(reader => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested) foreach (var p in photos) _ = _host.Thumbnails.TryGetCached(p, ThumbnailSize.Small);
        })).ToList();
        for (var i = 0; i < 10; i++)
        {
            await _host.Libs.ClearCacheAsync(CancellationToken.None);
            Assert.All(photos, p => Assert.Null(_host.Thumbnails.TryGetCached(p, ThumbnailSize.Small)));
            while (await _host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None) > 0) { }
            Assert.All(photos, p => Assert.NotNull(_host.Thumbnails.TryGetCached(p, ThumbnailSize.Small)));
        }

        await stop.CancelAsync();
        await Task.WhenAll(reading);
    }

    [Fact]
    public async Task Photos_deleted_for_good_leave_no_thumbnail()
    {
        var photos = await PhotosAsync(3);
        await _host.Thumbnails.GetOrCreateAsync(photos[0].Id, ThumbnailSize.Large, CancellationToken.None);
        await _host.Thumbnails.DeleteForAsync([photos[0].Uid]);
        Assert.Null(_host.Thumbnails.TryGetCached(photos[0], ThumbnailSize.Small));
        Assert.Null(_host.Thumbnails.TryGetCached(photos[0], ThumbnailSize.Large));
        Assert.NotNull(_host.Thumbnails.TryGetCached(photos[1], ThumbnailSize.Small));
    }

    [Fact]
    public async Task A_thumbnail_that_cannot_be_shown_is_removed_and_made_again()
    {
        var photo = (await PhotosAsync(1))[0];
        var good = _host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small)!.Jpeg;
        await _store.SaveAsync(_library, photo.Uid, new StoredThumbnail([1, 2, 3], 0, 2));
        await _host.Thumbnails.DiscardAsync(photo.Uid, ThumbnailSize.Small);
        Assert.Null(_host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small));
        Assert.Equal(good, (await _host.Thumbnails.GetOrCreateAsync(photo.Id, ThumbnailSize.Small, CancellationToken.None))!.Jpeg);
    }

    [Fact]
    public async Task The_thumbnail_of_a_video_from_an_earlier_version_is_taken_over_without_reading_the_video_again()
    {
        var dir = _host.SourceDir("in");
        Fixtures.QuickTime(Path.Combine(dir, "clip.mov"), TimeSpan.FromMinutes(1), new DateTime(2020, 1, 1)); // no frame can be read from it
        await _host.ImportAsync(dir, ImportMode.AddInPlace);
        var video = Assert.Single(await _host.AllAsync());
        var loose = Path.Combine(_library.ThumbnailsPath, video.Uid.ToString("N")[..2], $"{video.Uid:N}_360_v0.jpg");
        Directory.CreateDirectory(Path.GetDirectoryName(loose)!);
        await File.WriteAllBytesAsync(loose, Bytes(2));
        Assert.True(_host.Thumbnails.TryGetCached(video, ThumbnailSize.Small)!.IsOutdated);

        await _host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None);

        var shown = _host.Thumbnails.TryGetCached(video, ThumbnailSize.Small)!;
        Assert.Equal((false, true), (shown.IsOutdated, shown.Jpeg.AsSpan().SequenceEqual(Bytes(2))));
        Assert.False(File.Exists(loose));
    }
}
