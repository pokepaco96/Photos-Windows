using System.Numerics;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Duplicates;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>Rewritten for speed in December 2026: the results must be those of the simple, slow version.</summary>
public class BulkOperationTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Similar_clusters_are_the_connected_groups_of_close_hashes(int seed)
    {
        var random = new Random(seed);
        var hashes = new List<(long Id, ulong Hash)>();
        for (var i = 0; i < 600; i++)
        {
            var near = i > 0 && random.Next(4) == 0;
            var hash = near ? hashes[random.Next(hashes.Count)].Hash : (ulong)random.NextInt64(long.MinValue, long.MaxValue);
            if (near) for (var b = random.Next(0, 9); b > 0; b--) hash ^= 1UL << random.Next(64);
            hashes.Add((10_000 - i * 3, hash)); // ids are not in the order of the list
        }

        var dismissed = new HashSet<(long, long)>();
        for (var i = 0; i < 600; i++)
        {
            for (var j = i + 1; j < 600; j++)
            {
                if (BitOperations.PopCount(hashes[i].Hash ^ hashes[j].Hash) <= 6 && random.Next(5) == 0) dismissed.Add((Math.Min(hashes[i].Id, hashes[j].Id), Math.Max(hashes[i].Id, hashes[j].Id)));
            }
        }

        // Every pair compared, then flood fill.
        var byId = hashes.ToDictionary(h => h.Id, h => h.Hash);
        bool Close(long a, long b) => BitOperations.PopCount(byId[a] ^ byId[b]) <= 6 && !dismissed.Contains((Math.Min(a, b), Math.Max(a, b)));
        var expected = new List<string>();
        var left = byId.Keys.Order().ToList();
        while (left.Count > 0)
        {
            var group = new List<long> { left[0] };
            left.RemoveAt(0);
            for (var i = 0; i < group.Count; i++)
            {
                var found = left.Where(x => Close(group[i], x)).ToList();
                group.AddRange(found);
                left.RemoveAll(found.Contains);
            }

            if (group.Count > 1) expected.Add(string.Join(',', group.Order()));
        }

        var actual = DuplicateService.FindSimilarClusters(hashes, 6, dismissed, CancellationToken.None);

        Assert.NotEmpty(expected);
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Select(c => string.Join(',', c.Ids)).Order(StringComparer.Ordinal));
        Assert.All(actual, c => Assert.InRange(c.MaxDistance, 0, 6));
    }

    private static async Task<List<long>> AlbumWithAsync(TestHost host, int photos)
    {
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        for (var i = 0; i < photos; i++) Fixtures.Jpeg(Path.Combine(dir, $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i, Width = 40, Height = 30 });
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        return (await host.AllAsync()).Select(a => a.Id).ToList();
    }

    [Fact]
    public async Task Saving_the_visible_order_of_an_album_keeps_the_place_of_what_is_not_shown()
    {
        await using var host = new TestHost();
        var ids = await AlbumWithAsync(host, 6);
        var album = await host.Organization.CreateAlbumAsync("Trip", null, ids, CancellationToken.None);
        await host.Organization.SetHiddenAsync([ids[2]], true, CancellationToken.None);

        // On screen: 0 1 3 4 5. The user drags 4 and 5 together to the front.
        await host.Organization.SetAlbumOrderAsync(album, [ids[4], ids[5], ids[0], ids[1], ids[3]], CancellationToken.None);

        var stored = await host.Get<IAlbumRepository>().GetAlbumAssetIdsAsync(album, CancellationToken.None);
        Assert.Equal([ids[4], ids[5], ids[2], ids[0], ids[1], ids[3]], stored);

        // Photos of other albums or repeated ones are ignored.
        await host.Organization.SetAlbumOrderAsync(album, [999, ids[0], ids[0], ids[4]], CancellationToken.None);
        Assert.Equal([ids[0], ids[5], ids[2], ids[4], ids[1], ids[3]], await host.Get<IAlbumRepository>().GetAlbumAssetIdsAsync(album, CancellationToken.None));
    }

    [Fact]
    public async Task Emptying_the_trash_deletes_only_the_managed_copies_of_the_plan()
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        var copied = host.SourceDir("copied");
        var kept = host.SourceDir("kept");
        for (var i = 0; i < 5; i++) Fixtures.Jpeg(Path.Combine(copied, $"c{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        for (var i = 0; i < 5; i++) Fixtures.Jpeg(Path.Combine(kept, $"k{i}.jpg"), new Fixtures.PhotoSpec { Seed = 50 + i });
        await host.ImportAsync(copied, ImportMode.CopyToLibrary);
        await host.ImportAsync(kept, ImportMode.AddInPlace);
        var ids = (await host.AllAsync()).Select(a => a.Id).ToList();
        await host.Organization.MoveToTrashAsync(ids, CancellationToken.None);

        var plan = await host.Organization.PlanPermanentDeletionAsync(ids, false, CancellationToken.None);
        Assert.Equal((10, 5, 5), (plan.Files.Count, plan.PhysicalFileCount, plan.KeptReferencedFiles));
        var result = await host.Organization.DeletePermanentlyAsync(plan, CancellationToken.None);

        Assert.Equal((10, 5), (result.AssetsRemoved, result.FilesDeleted));
        Assert.Empty(result.Errors);
        Assert.Empty(Directory.EnumerateFiles(library.OriginalsPath, "*", SearchOption.AllDirectories));
        Assert.Equal(5, Directory.EnumerateFiles(kept).Count());
    }

    [Fact]
    public async Task Hashing_and_copying_agree_with_the_framework_for_any_size()
    {
        await using var host = new TestHost();
        foreach (var size in new[] { 0, 1, 1024 * 1024 - 1, 1024 * 1024, 1024 * 1024 + 1, 5 * 1024 * 1024 + 123 })
        {
            var data = new byte[size];
            new Random(size).NextBytes(data);
            var source = Path.Combine(host.Root, $"{size}.bin");
            var copy = source + ".copy";
            await File.WriteAllBytesAsync(source, data);
            var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data));

            Assert.Equal(expected, await FileHashing.Sha256Async(source, CancellationToken.None));
            Assert.Equal(expected, await FileHashing.CopyWithHashAsync(source, copy, CancellationToken.None));
            Assert.Equal(data, await File.ReadAllBytesAsync(copy));
            Assert.Equal(File.GetLastWriteTimeUtc(source), File.GetLastWriteTimeUtc(copy));
        }
    }

    [Fact]
    public async Task A_cancelled_copy_leaves_nothing_behind()
    {
        await using var host = new TestHost();
        var source = Path.Combine(host.Root, "big.bin");
        await File.WriteAllBytesAsync(source, new byte[8 * 1024 * 1024]);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileHashing.CopyWithHashAsync(source, source + ".copy", cancelled.Token));
        Assert.False(File.Exists(source + ".copy"));
    }

    [Fact]
    public async Task Reading_the_grid_rows_gives_the_same_values_as_reading_each_photo()
    {
        await using var host = new TestHost();
        var ids = await AlbumWithAsync(host, 4);
        await host.Organization.SetFavoriteAsync([ids[1]], true, CancellationToken.None);
        await host.Organization.MoveToTrashAsync([ids[2]], CancellationToken.None);
        foreach (var row in (await host.AllAsync()).Concat(await host.AllAsync(LibraryScope.RecentlyDeleted)))
        {
            var asset = (await host.Assets.GetAsync(row.Id, CancellationToken.None))!;
            Assert.Equal((asset.Uid, asset.FileName, asset.CaptureDate.LocalDateTime, asset.IsFavorite, asset.DeletedUtc, asset.DisplaySize), (row.Uid, row.FileName, row.CaptureLocal, row.IsFavorite, row.DeletedUtc, (row.DisplayWidth, row.DisplayHeight)));
        }
    }
}
