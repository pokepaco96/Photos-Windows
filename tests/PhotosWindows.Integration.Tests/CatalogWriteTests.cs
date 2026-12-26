using Dapper;
using Microsoft.Data.Sqlite;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using PhotosWindows.Infrastructure.Persistence;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>Small writes that share a transaction, and the queries rewritten for speed: same results as before.</summary>
public sealed class CatalogWriteTests : IAsyncLifetime
{
    private readonly TestHost _host = new();
    private LibraryInfo _library = null!;

    public async Task InitializeAsync() => _library = await _host.CreateLibraryAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private static CancellationToken Ct => CancellationToken.None;

    private static NewAssetRecord Photo(int i, string? path = null, string? name = null, string[]? keywords = null)
    {
        var fileName = name ?? $"IMG_{i:0000}.JPG";
        var asset = new Asset
        {
            FileName = fileName,
            Format = "JPEG",
            FileSize = 1000 + i,
            PixelWidth = 400,
            PixelHeight = 300,
            Orientation = i % 8 + 1,
            CaptureDate = new CaptureDate(new DateTime(2020, 1, 1).AddMinutes(i * 97).AddMilliseconds(i % 1000), null, DateSource.ExifOriginal),
            Camera = CameraInfo.Empty with { Make = "QA", Model = "Cam " + i % 3 },
        };
        path ??= $"Z:\\qa\\{i}.jpg";
        return new NewAssetRecord(asset, [new AssetFile { StoredPath = path, SizeBytes = 1000 + i, Sha256 = i.ToString("x64"), FileModifiedUtc = DateTime.UtcNow, Format = "JPEG" }], keywords ?? []);
    }

    [Fact]
    public async Task One_bad_photo_does_not_take_its_group_with_it()
    {
        await _host.Assets.InsertAsync(Photo(0, "Z:\\qa\\taken.jpg"), Ct);
        var tasks = Enumerable.Range(1, 200).Select(i => _host.Assets.InsertAsync(Photo(i, i % 50 == 0 ? "Z:\\QA\\TAKEN.JPG" : null), Ct)).ToList();
        var failed = 0;
        foreach (var task in tasks)
        {
            try
            {
                Assert.True(await task > 0);
            }
            catch (SqliteException ex)
            {
                Assert.Equal(19, ex.SqliteErrorCode); // the unique path
                failed++;
            }
        }

        Assert.Equal(4, failed);
        var all = await _host.AllAsync();
        Assert.Equal(197, all.Count);
        // Each identifier given back is that of its own photo, and nothing of the failed ones is left.
        for (var i = 0; i < tasks.Count; i++)
        {
            if ((i + 1) % 50 != 0) Assert.Equal($"IMG_{i + 1:0000}.JPG", (await _host.Assets.GetAsync(await tasks[i], Ct))!.FileName);
        }

        Assert.Equal(197, await CountAsync("assets_fts"));
        Assert.Equal(197, await CountAsync("asset_files"));
    }

    [Fact]
    public async Task Writes_waiting_for_each_other_share_transactions()
    {
        var ids = new List<long>();
        for (var i = 0; i < 100; i++) ids.Add(await _host.Assets.InsertAsync(Photo(i), Ct));
        var db = _host.Get<SqliteDb>();
        // While one long write is running the others wait, and then they go together.
        var transactions = new HashSet<SqliteTransaction>();
        var hold = new TaskCompletionSource();
        var first = db.WriteAsync(async (_, _) => await hold.Task, Ct);
        var rest = ids.Select(id => db.WriteTogetherAsync(async (c, t) =>
        {
            lock (transactions) transactions.Add(t);
            return await c.ExecuteAsync("UPDATE assets SET thumb_state = 1 WHERE id = @id", new { id }, t);
        }, Ct)).ToList();
        hold.SetResult();
        await first;
        Assert.All(await Task.WhenAll(rest), n => Assert.Equal(1, n));
        Assert.InRange(transactions.Count, 1, 3);
        Assert.Equal(0, await _host.Assets.CountPendingThumbnailsAsync(Ct));
    }

    [Fact]
    public async Task A_cancelled_write_that_was_still_waiting_is_never_done()
    {
        var id = await _host.Assets.InsertAsync(Photo(1), Ct);
        var other = await _host.Assets.InsertAsync(Photo(2), Ct);
        var db = _host.Get<SqliteDb>();
        var hold = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var first = db.WriteAsync(async (_, _) => { started.SetResult(); await hold.Task; }, Ct);
        await started.Task;
        using var cancel = new CancellationTokenSource();
        var cancelled = _host.Assets.SetPerceptualHashAsync(id, 7, cancel.Token);
        var kept = _host.Assets.SetPerceptualHashAsync(other, 9, Ct);
        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        hold.SetResult();
        await Task.WhenAll(first, kept);
        Assert.Null((await _host.Assets.GetAsync(id, Ct))!.PerceptualHash);
        Assert.Equal(9UL, (await _host.Assets.GetAsync(other, Ct))!.PerceptualHash);
    }

    [Fact]
    public async Task A_catalog_locked_by_another_program_only_makes_them_wait()
    {
        await using var other = await SqliteDb.OpenAsync(_library.DatabasePath, Ct, pooled: false);
        await using (var transaction = other.BeginTransaction())
        {
            await other.ExecuteAsync("UPDATE library_info SET value = value", transaction: transaction);
            var writes = Enumerable.Range(1, 40).Select(i => _host.Assets.InsertAsync(Photo(i), Ct)).ToList();
            await Task.Delay(600, Ct);
            Assert.DoesNotContain(writes, w => w.IsCompleted);
            transaction.Commit();
            await Task.WhenAll(writes);
        }

        Assert.Equal(40, (await _host.AllAsync()).Count);
    }

    [Fact]
    public async Task Many_writes_leave_the_log_small_and_no_file_open()
    {
        var big = new string('x', 200_000);
        for (var i = 0; i < 400; i++) await _host.Get<SqliteDb>().WriteAsync((c, t) => c.ExecuteAsync("INSERT OR REPLACE INTO library_info(key, value) VALUES (@k, @v)", new { k = "qa" + i % 40, v = big + i }, t), Ct);
        _host.Libs.Close();
        _host.Get<ICatalogStore>().ReleaseConnections();
        // About 80 MB went through the log: it was moved into the catalog and started again several times meanwhile.
        var log = new FileInfo(_library.DatabasePath + "-wal");
        Assert.True(!log.Exists || log.Length < 70_000_000, $"{(log.Exists ? log.Length : 0):N0}");
        File.Move(_library.DatabasePath, _library.DatabasePath + ".moved"); // fails if anything still has it open
    }

    [Fact]
    public async Task The_search_text_of_a_new_photo_is_the_same_with_and_without_keywords()
    {
        await _host.Assets.InsertAsync(Photo(1, name: "Playa ñandú.JPG"), Ct);
        await _host.Assets.InsertAsync(Photo(2, name: "Playa ñandú 2.JPG", keywords: ["mar"]), Ct);
        await using var c = await SqliteDb.OpenAsync(_library.DatabasePath, Ct, pooled: false);
        const string Texts = "SELECT rowid, file_name, title, description, camera, lens, albums, format FROM assets_fts ORDER BY rowid";
        var before = (await c.QueryAsync(Texts)).Select(r => string.Join('|', ((IDictionary<string, object>)r).Values)).ToList();
        Assert.Equal(["1|Playa ñandú.JPG|||QA Cam 1|||JPEG", "2|Playa ñandú 2.JPG|||QA Cam 2|||JPEG"], before);
        // Refreshing the row (what an edit of the title does) writes the same again.
        await _host.Assets.UpdateDetailsAsync(1, new AssetDetailsUpdate(null, null, 0, null), Ct);
        Assert.Equal(before, (await c.QueryAsync(Texts)).Select(r => string.Join('|', ((IDictionary<string, object>)r).Values)).ToList());
    }

    [Fact]
    public async Task The_grid_reads_every_field_as_the_photo_has_it()
    {
        for (var i = 0; i < 40; i++) await _host.Assets.InsertAsync(Photo(i, name: i % 5 == 0 ? $"Año {i} 海.JPG" : null), Ct);
        await _host.Assets.SetFavoriteAsync([3, 4], true, Ct);
        await _host.Assets.MoveToTrashAsync([7, 8], new DateTime(2026, 2, 3, 4, 5, 6, 789, DateTimeKind.Utc), Ct);
        await using (var c = await SqliteDb.OpenAsync(_library.DatabasePath, Ct, pooled: false))
        {
            await c.ExecuteAsync("UPDATE assets SET duration_ms = 1234, media_type = 1 WHERE id = 5; UPDATE assets SET edit_version = 3, has_live_video = 1 WHERE id = 6; UPDATE assets SET has_raw_pair = 1, original_available = 0, thumb_state = 2 WHERE id = 9;");
        }

        foreach (var scope in new[] { LibraryScope.All, LibraryScope.RecentlyDeleted })
        {
            var rows = await _host.AllAsync(scope);
            Assert.Equal(scope == LibraryScope.RecentlyDeleted ? 2 : 38, rows.Count);
            foreach (var row in rows)
            {
                var asset = (await _host.Assets.GetAsync(row.Id, Ct))!;
                Assert.Equal((asset.Uid, asset.MediaType, asset.CaptureDate.LocalDateTime, asset.Duration, asset.IsFavorite, asset.HasLiveVideo, asset.HasRawPair, asset.ThumbnailState, asset.FileName, asset.DeletedUtc),
                    (row.Uid, row.MediaType, row.CaptureLocal, row.Duration, row.IsFavorite, row.HasLiveVideo, row.HasRawPair, row.ThumbnailState, row.FileName, row.DeletedUtc));
                Assert.Equal(row.Id == 6 ? 3 : 0, row.EditVersion);
                Assert.Equal(row.Id != 9, row.IsAvailable);
                Assert.Equal(asset.Orientation >= 5 ? (300, 400) : (400, 300), (row.DisplayWidth, row.DisplayHeight));
            }
        }
    }

    /// <summary>The query until 0.2.0: two subqueries that go through every photo of each album.</summary>
    private const string OldAlbumList = """
        SELECT al.id,
            (SELECT count(*) FROM album_assets x JOIN assets a ON a.id = x.asset_id WHERE x.album_id = al.id AND a.deleted_utc IS NULL AND a.is_hidden = 0) AS items,
            (SELECT x.asset_id FROM album_assets x JOIN assets a ON a.id = x.asset_id WHERE x.album_id = al.id AND a.deleted_utc IS NULL AND a.is_hidden = 0 ORDER BY x.position LIMIT 1) AS cover
        FROM albums al ORDER BY al.sort_order, al.name COLLATE NOCASE
        """;

    [Fact]
    public async Task The_album_list_has_the_same_counts_and_covers_as_the_old_query()
    {
        const int Photos = 300;
        for (var i = 1; i <= Photos; i++) await _host.Assets.InsertAsync(Photo(i), Ct);
        var random = new Random(5);
        var albums = _host.Get<IAlbumRepository>();
        for (var a = 0; a < 30; a++)
        {
            var id = await albums.CreateAlbumAsync($"Album {a}", AlbumKind.Manual, null, null, Ct);
            var members = Enumerable.Range(1, Photos).Where(_ => random.Next(10) < a % 10).Select(i => (long)i).OrderBy(_ => random.Next()).ToList();
            if (members.Count > 0) await albums.AddAssetsAsync(id, members, Ct);
        }

        for (var round = 0; round < 6; round++)
        {
            await _host.Assets.SetHiddenAsync(Enumerable.Range(0, 40).Select(_ => (long)random.Next(1, Photos + 1)).ToList(), round % 2 == 0, Ct);
            await _host.Assets.MoveToTrashAsync(Enumerable.Range(0, 40).Select(_ => (long)random.Next(1, Photos + 1)).ToList(), DateTime.UtcNow, Ct);
            if (round == 4) await _host.Assets.MoveToTrashAsync(Enumerable.Range(1, Photos).Select(i => (long)i).ToList(), DateTime.UtcNow, Ct);
            if (round == 5) await _host.Assets.RestoreFromTrashAsync(Enumerable.Range(1, Photos).Select(i => (long)i).ToList(), Ct);
            await using var c = await SqliteDb.OpenAsync(_library.DatabasePath, Ct, pooled: false);
            var expected = (await c.QueryAsync<(long, long, long?)>(OldAlbumList)).ToList();
            var actual = (await albums.GetAlbumsAsync(Ct)).Select(a => (a.Id, (long)a.ItemCount, a.CoverAssetId)).ToList();
            Assert.Equal(expected, actual);
            Assert.Equal(expected[7], await albums.GetAlbumAsync(expected[7].Item1, Ct) is { } one ? (one.Id, one.ItemCount, one.CoverAssetId) : default);
        }
    }

    private async Task<long> CountAsync(string table)
    {
        await using var c = await SqliteDb.OpenAsync(_library.DatabasePath, Ct, pooled: false);
        return await c.ExecuteScalarAsync<long>($"SELECT count(*) FROM {table}");
    }
}
