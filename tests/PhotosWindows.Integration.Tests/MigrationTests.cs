using Dapper;
using Microsoft.Data.Sqlite;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;
using PhotosWindows.Infrastructure.Persistence;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>Libraries of every earlier version open with all their data, a copy of the old catalog, and their thumbnails on screen.</summary>
public class MigrationTests
{
    /// <summary>The same catalog as the app of that version left it: only its own migrations, with this library's rows.</summary>
    private static async Task GoBackToAsync(string databasePath, int version)
    {
        SqliteConnection.ClearAllPools();
        var old = databasePath + ".old";
        await using (var c = new SqliteConnection($"Data Source={old};Pooling=False"))
        {
            await c.OpenAsync();
            foreach (var (_, _, sql) in Migrations.All.Where(m => m.Version <= version)) await c.ExecuteAsync(sql);
            await c.ExecuteAsync("ATTACH @databasePath AS now", new { databasePath });
            await c.ExecuteAsync("PRAGMA foreign_keys = OFF;");
            var tables = (await c.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '%fts%'")).ToList();
            foreach (var table in tables) await c.ExecuteAsync($"DELETE FROM main.{table}; INSERT INTO main.{table} SELECT * FROM now.{table};");
            await c.ExecuteAsync($"DELETE FROM main.schema_migrations WHERE version > {version}; PRAGMA main.user_version = {version};");
            await c.ExecuteAsync("DETACH now");
        }

        File.Move(old, databasePath, overwrite: true);
        foreach (var sidecar in new[] { "-wal", "-shm" }) File.Delete(databasePath + sidecar);
    }

    /// <summary>Thumbnails as version 0.2.0 kept them: one file for each.</summary>
    private static async Task<int> BackToLooseFilesAsync(LibraryInfo library, IEnumerable<AssetSummary> photos)
    {
        var count = 0;
        var store = Path.Combine(library.ThumbnailsPath, "small.db");
        await using (var c = new SqliteConnection($"Data Source={store};Pooling=False"))
        {
            foreach (var photo in photos)
            {
                var jpeg = await c.QuerySingleAsync<byte[]>("SELECT jpeg FROM thumbnails WHERE uid = @uid AND version = @version", new { uid = photo.Uid.ToByteArray(), version = photo.EditVersion });
                var file = Path.Combine(library.ThumbnailsPath, photo.Uid.ToString("N")[..2], $"{photo.Uid:N}_360_v{photo.EditVersion}.jpg");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, jpeg);
                count++;
            }
        }

        foreach (var file in new[] { store, store + "-wal", store + "-shm" }) File.Delete(file);
        return count;
    }

    private static async Task<int> ProcessAllAsync(TestHost host)
    {
        for (var pass = 1; pass <= 20; pass++)
        {
            if (await host.Thumbnails.ProcessPendingAsync(40, CancellationToken.None) == 0) return pass;
        }

        return int.MaxValue;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task A_library_of_an_earlier_version_keeps_everything(int version)
    {
        await using var host = new TestHost();
        var library = await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        for (var i = 0; i < 6; i++) Fixtures.Jpeg(Path.Combine(dir, $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(dir, ImportMode.CopyToLibrary);
        await ProcessAllAsync(host);
        var photos = await host.AllAsync();
        await host.Organization.SetFavoriteAsync([photos[1].Id], true, CancellationToken.None);
        var album = await host.Organization.CreateAlbumAsync("Trip", null, [photos[0].Id, photos[2].Id], CancellationToken.None);
        await host.Editing.SaveAsync(photos[3].Id, new EditRecipe { QuarterTurns = 1 }, CancellationToken.None);
        await ProcessAllAsync(host);
        var before = await host.AllAsync();
        var hashes = await host.Assets.GetPerceptualHashesAsync(CancellationToken.None);

        host.Libs.Close();
        await GoBackToAsync(library.DatabasePath, version);
        Assert.Equal(6, await BackToLooseFilesAsync(library, before));
        await host.Libs.OpenAsync(library.RootPath, CancellationToken.None);

        // The catalog as it was is kept next to the backups.
        var copy = Assert.Single(Directory.EnumerateFiles(library.RootPath, $"pre-migration-v{version}-*.db", SearchOption.AllDirectories));
        Assert.Equal(version, await host.Get<ICatalogStore>().GetSchemaVersionAsync(copy, CancellationToken.None));
        Assert.Empty(await host.Get<ICatalogStore>().CheckIntegrityAsync(CancellationToken.None));

        // Every photo, favourite, album and edit; and the old thumbnails are shown until the new ones are ready.
        var after = await host.AllAsync();
        Assert.Equal(before.Select(a => a with { ThumbnailState = ThumbnailState.Pending }), after);
        Assert.Equal([photos[0].Id, photos[2].Id], (await host.Assets.QueryAsync(new AssetQuery { AlbumId = album, Sort = AssetSort.FileNameAscending }, CancellationToken.None)).Select(a => a.Id));
        Assert.Equal(1, (await host.Editing.GetRecipeAsync(photos[3].Id, CancellationToken.None)).QuarterTurns);
        Assert.Equal(hashes.OrderBy(h => h.Id), (await host.Assets.GetPerceptualHashesAsync(CancellationToken.None)).OrderBy(h => h.Id));
        foreach (var photo in after)
        {
            var shown = host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small);
            Assert.True(shown is { IsOutdated: true, Path: not null });
            Assert.Null(host.Thumbnails.TryGetCached(photo, ThumbnailSize.Large));
        }

        // The background pass makes the new ones and removes the old ones.
        Assert.InRange(await ProcessAllAsync(host), 1, 5);
        foreach (var photo in after)
        {
            var shown = host.Thumbnails.TryGetCached(photo, ThumbnailSize.Small);
            Assert.True(shown is { IsOutdated: false, Jpeg.Length: > 0 } && !File.Exists(ThumbnailService.LooseSmallPath(library, photo.Uid, photo.EditVersion)));
        }

        await using var check = new SqliteConnection($"Data Source={library.DatabasePath};Pooling=False");
        var plan = string.Join('\n', (await check.QueryAsync("EXPLAIN QUERY PLAN SELECT id FROM assets WHERE thumb_state = 0 AND deleted_utc IS NULL ORDER BY capture_local DESC LIMIT 40")).Select(r => (string)r.detail));
        Assert.Contains("ix_assets_thumb", plan);
        Assert.DoesNotContain("TEMP B-TREE", plan);
        plan = string.Join('\n', (await check.QueryAsync("EXPLAIN QUERY PLAN SELECT id FROM assets WHERE phash IS NULL AND media_type = 0 AND deleted_utc IS NULL AND original_available = 1 AND thumb_state = 1 LIMIT 40")).Select(r => (string)r.detail));
        Assert.Contains("ix_assets_unhashed", plan);
    }

    [Fact]
    public async Task Thumbnails_that_already_exist_do_not_keep_the_background_pass_busy_for_ever()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var dir = host.SourceDir("in");
        for (var i = 0; i < 3; i++) Fixtures.Jpeg(Path.Combine(dir, $"{i}.jpg"), new Fixtures.PhotoSpec { Seed = i });
        await host.ImportAsync(dir, ImportMode.AddInPlace);
        await ProcessAllAsync(host);
        // What a restored catalog looks like: the thumbnails are there, but it was saved before they were made.
        foreach (var photo in await host.AllAsync()) await host.Assets.SetThumbnailStateAsync(photo.Id, ThumbnailState.Pending, CancellationToken.None);
        Assert.InRange(await ProcessAllAsync(host), 1, 3);
        Assert.All(await host.AllAsync(), a => Assert.Equal(ThumbnailState.Ready, a.ThumbnailState));
    }
}
