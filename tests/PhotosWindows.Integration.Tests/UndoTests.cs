using Dapper;
using Microsoft.Data.Sqlite;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Organization;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

public sealed class UndoTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private readonly TestHost _host = new();
    private IReadOnlyList<long> _ids = [];

    private UndoHistory Undo => _host.Get<UndoHistory>();

    public async Task InitializeAsync()
    {
        await _host.CreateLibraryAsync();
        var dir = _host.SourceDir("seed");
        for (var i = 0; i < 6; i++) Fixtures.Jpeg(Path.Combine(dir, $"photo{i}.jpg"), new Fixtures.PhotoSpec { Seed = i, Taken = new DateTime(2020 + i, 5, 1, 12, 0, 0) });
        await _host.ImportAsync(dir, ImportMode.AddInPlace);
        // By file name: the photos are read at the same time, and the first one to be ready is the first one added.
        _ids = (await _host.AllAsync()).OrderBy(s => s.FileName, StringComparer.Ordinal).Select(s => s.Id).ToList();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    /// <summary>Everything the undoable changes touch, exactly as it is in the catalog.</summary>
    private async Task<string> StateAsync()
    {
        await using var c = new SqliteConnection($"Data Source={_host.Get<ILibraryContext>().Current!.DatabasePath};Mode=ReadOnly");
        var assets = await c.QueryAsync<string>("SELECT id || ':' || is_favorite || is_hidden || ':' || coalesce(deleted_utc, '-') || ':' || capture_local || coalesce(capture_offset_min, '-') || date_source FROM assets ORDER BY id");
        var albums = await c.QueryAsync<string>("SELECT album_id || '/' || asset_id || '@' || position || ' ' || added_utc FROM album_assets ORDER BY album_id, asset_id");
        var found = await c.QueryAsync<string>("SELECT f.rowid || '=' || f.albums FROM assets_fts f ORDER BY f.rowid");
        return string.Join('\n', [.. assets, .. albums, .. found]);
    }

    [Fact]
    public async Task Only_what_the_change_changed_is_put_back()
    {
        await _host.Organization.SetFavoriteAsync([_ids[0]], true, Ct);
        await _host.Organization.SetFavoriteAsync([_ids[0], _ids[1]], true, Ct); // the first one already was

        var undone = await Undo.UndoAsync(Ct);

        Assert.Equal(UndoableKind.Favorite, undone!.Change.Kind);
        Assert.Equal([_ids[1]], undone.Change.Ids);
        Assert.Equal([_ids[0]], (await _host.AllAsync()).Where(a => a.IsFavorite).Select(a => a.Id));
    }

    [Fact]
    public async Task A_change_that_changed_nothing_is_not_something_to_undo()
    {
        await _host.Organization.SetHiddenAsync([_ids[0]], true, Ct);
        var told = 0;
        Undo.Added += (_, _) => told++;

        await _host.Organization.SetHiddenAsync([_ids[0]], true, Ct);
        await _host.Organization.SetFavoriteAsync([], true, Ct);

        Assert.Equal(0, told);
        Assert.Equal(UndoableKind.Hide, (await Undo.UndoAsync(Ct))!.Change.Kind);
        Assert.False(Undo.CanUndo);
        Assert.Null(await Undo.UndoAsync(Ct));
    }

    [Fact]
    public async Task Recovering_photos_can_be_undone_with_the_date_they_were_deleted()
    {
        await _host.Organization.MoveToTrashAsync([_ids[0]], Ct);
        _host.Clock.UtcNow = _host.Clock.UtcNow.AddDays(3);
        await _host.Organization.MoveToTrashAsync([_ids[1]], Ct);
        _host.Clock.UtcNow = _host.Clock.UtcNow.AddDays(3);
        var before = await StateAsync();

        await _host.Organization.RestoreAsync([_ids[0], _ids[1], _ids[2]], Ct);
        Assert.Equal(6, (await _host.AllAsync()).Count);
        Assert.Equal(2, (await Undo.UndoAsync(Ct))!.Count);

        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Photos_go_back_to_their_place_in_the_album_even_after_reordering_it()
    {
        var album = await _host.Organization.CreateAlbumAsync("Trip", null, _ids, Ct);
        var original = await StateAsync();
        await _host.Organization.RemoveFromAlbumAsync(album, [_ids[1], _ids[4]], Ct);
        var without = await StateAsync();
        await _host.Organization.SetAlbumOrderAsync(album, [_ids[5], _ids[3], _ids[2], _ids[0]], Ct);

        Assert.Equal(UndoableKind.ReorderAlbum, (await Undo.UndoAsync(Ct))!.Change.Kind);
        Assert.Equal(without, await StateAsync());
        Assert.Equal(UndoableKind.RemoveFromAlbum, (await Undo.UndoAsync(Ct))!.Change.Kind);
        Assert.Equal(original, await StateAsync());
        Assert.Equal(_ids, await _host.Get<IAlbumRepository>().GetAlbumAssetIdsAsync(album, Ct));
    }

    [Fact]
    public async Task Corrected_dates_move_together_and_go_back_to_what_they_were()
    {
        await _host.Assets.SetCaptureDatesAsync([new DatedAsset(_ids[2], new CaptureDate(new DateTime(2022, 3, 1, 0, 30, 15, 250), TimeSpan.FromHours(2), DateSource.ExifOriginal))], Ct);
        var before = await StateAsync();
        var span = (await _host.Organization.GetCaptureSpanAsync([_ids[0], _ids[2]], Ct))!;
        Assert.Equal(new CaptureSpan(2, new DateTime(2020, 5, 1, 12, 0, 0), new DateTime(2022, 3, 1, 0, 30, 15, 250)), span);

        await _host.Organization.ShiftCaptureDatesAsync([_ids[0], _ids[2]], TimeSpan.FromHours(-1), Ct);

        Assert.Equal(new CaptureDate(new DateTime(2020, 5, 1, 11, 0, 0), TimeSpan.FromHours(2), DateSource.Manual), (await _host.Assets.GetAsync(_ids[0], Ct))!.CaptureDate);
        Assert.Equal(new CaptureDate(new DateTime(2022, 2, 28, 23, 30, 15, 250), TimeSpan.FromHours(2), DateSource.Manual), (await _host.Assets.GetAsync(_ids[2], Ct))!.CaptureDate);
        Assert.Equal(2, (await Undo.UndoAsync(Ct))!.Count);
        Assert.Equal(before, await StateAsync());
    }

    [Fact]
    public async Task Dates_that_do_not_exist_change_nothing()
    {
        var before = await StateAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => _host.Organization.ShiftCaptureDatesAsync(_ids, new DateTime(1828, 1, 1) - new DateTime(2025, 5, 1), Ct));
        await _host.Organization.ShiftCaptureDatesAsync(_ids, TimeSpan.Zero, Ct);

        Assert.Equal(before, await StateAsync());
        Assert.False(Undo.CanUndo);
        Assert.Null(await _host.Organization.GetCaptureSpanAsync([-1], Ct));
    }

    [Fact]
    public async Task What_can_no_longer_be_undone_does_not_undo_something_older_instead()
    {
        var album = await _host.Organization.CreateAlbumAsync("Trip", null, _ids, Ct);
        await _host.Organization.SetFavoriteAsync([_ids[0]], true, Ct);
        await _host.Organization.RemoveFromAlbumAsync(album, [_ids[1]], Ct);
        await _host.Organization.DeleteAlbumAsync(album, Ct);

        var undone = await Undo.UndoAsync(Ct);

        Assert.Equal((UndoableKind.RemoveFromAlbum, 0), (undone!.Change.Kind, undone.Count));
        Assert.Contains(await _host.AllAsync(), a => a.IsFavorite);
        Assert.True(Undo.CanUndo);
    }

    [Fact]
    public async Task Photos_deleted_for_good_are_left_out_when_the_rest_is_put_back()
    {
        var album = await _host.Organization.CreateAlbumAsync("Trip", null, _ids, Ct);
        await _host.Organization.RemoveFromAlbumAsync(album, [_ids[0], _ids[1]], Ct);
        await _host.Assets.MoveToTrashAsync([_ids[0]], _host.Clock.UtcNow, Ct);
        await _host.Organization.DeletePermanentlyAsync(await _host.Organization.PlanPermanentDeletionAsync([_ids[0]], false, Ct), Ct);

        Assert.Equal(1, (await Undo.UndoAsync(Ct))!.Count);

        Assert.Equal(_ids.Skip(1), await _host.Get<IAlbumRepository>().GetAlbumAssetIdsAsync(album, Ct));
    }

    [Fact]
    public async Task Another_library_has_nothing_to_undo()
    {
        await _host.Organization.SetFavoriteAsync(_ids, true, Ct);
        await _host.Libs.CreateAsync(_host.Libraries, "Another", Ct);

        Assert.False(Undo.CanUndo);
        Assert.Null(await Undo.UndoAsync(Ct));
    }

    [Fact]
    public async Task An_undo_that_fails_can_be_tried_again()
    {
        var library = _host.Get<ILibraryContext>().Current!;
        var disconnected = true;
        Undo.Add(new UndoableChange(UndoableKind.Hide, [1]), library, _ => disconnected ? throw new IOException("The disk is not there") : Task.FromResult(1));

        await Assert.ThrowsAsync<IOException>(() => Undo.UndoAsync(Ct));
        disconnected = false;

        Assert.Equal(1, (await Undo.UndoAsync(Ct))!.Count);
    }

    [Fact]
    public async Task Only_the_last_changes_are_remembered()
    {
        var library = _host.Get<ILibraryContext>().Current!;
        for (var i = 0; i < UndoHistory.MaxSteps + 10; i++) Undo.Add(new UndoableChange(UndoableKind.Hide, [i]), library, _ => Task.FromResult(1));

        var undone = new List<long>();
        while (await Undo.UndoAsync(Ct) is { } step) undone.Add(step.Change.Ids[0]);

        Assert.Equal(Enumerable.Range(10, UndoHistory.MaxSteps).Reverse().Select(i => (long)i), undone);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Undoing_everything_goes_back_step_by_step_to_the_same_catalog(int seed)
    {
        var random = new Random(seed);
        var album = await _host.Organization.CreateAlbumAsync("Trip", null, _ids.Take(3).ToList(), Ct);
        var states = new Stack<string>();
        var before = await StateAsync();
        Undo.Added += (_, _) => states.Push(before);
        for (var i = 0; i < 40; i++)
        {
            before = await StateAsync();
            _host.Clock.UtcNow = _host.Clock.UtcNow.AddMinutes(7);
            var some = _ids.Where(_ => random.Next(2) == 0).ToList();
            var shuffled = _ids.OrderBy(_ => random.Next()).ToList();
            await (random.Next(9) switch
            {
                0 => _host.Organization.SetFavoriteAsync(some, random.Next(2) == 0, Ct),
                1 => _host.Organization.SetHiddenAsync(some, random.Next(2) == 0, Ct),
                2 => _host.Organization.MoveToTrashAsync(some, Ct),
                3 => _host.Organization.RestoreAsync(some, Ct),
                4 => _host.Organization.AddToAlbumAsync(album, shuffled.Take(3).ToList(), Ct),
                5 => _host.Organization.RemoveFromAlbumAsync(album, some, Ct),
                6 => _host.Organization.SetAlbumOrderAsync(album, shuffled, Ct),
                7 => _host.Organization.ShiftCaptureDatesAsync(some, TimeSpan.FromMinutes(random.Next(1, 100_000)), Ct),
                _ => MoveOneAsync(album, random),
            });
        }

        Assert.InRange(states.Count, 15, 40);
        while (states.TryPop(out var expected))
        {
            Assert.NotEqual(0, (await Undo.UndoAsync(Ct))!.Count);
            Assert.Equal(expected, await StateAsync());
        }

        Assert.False(Undo.CanUndo);
    }

    private async Task MoveOneAsync(long album, Random random)
    {
        var members = await _host.Get<IAlbumRepository>().GetAlbumAssetIdsAsync(album, Ct);
        if (members.Count > 0) await _host.Organization.MoveInAlbumAsync(album, members[random.Next(members.Count)], random.Next(members.Count), Ct);
    }
}
