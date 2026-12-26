using System.Globalization;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;

namespace PhotosWindows.Integration.Tests;

/// <summary>What a library view asks the catalog for, and what changes in the grid with the answer.</summary>
public class LibraryViewTests
{
    private static readonly Album Manual = new() { Id = 5, Kind = AlbumKind.Manual };
    private static readonly Album Smart = new() { Id = 6, Kind = AlbumKind.Smart, SmartDefinition = SmartAlbumDefinition.Empty };

    [Fact]
    public void Each_view_has_its_order()
    {
        const AssetSort Setting = AssetSort.CaptureDateAscending;
        AssetSort Of(LibraryNavigation view, Album? album = null) => view.Query(album, null, false, Setting).Sort;
        Assert.Equal(Setting, Of(LibraryNavigation.AllPhotos));
        Assert.Equal(Setting, Of(new(LibraryScope.All, AlbumId: 6), Smart));
        Assert.Equal(AssetSort.AlbumOrder, Of(new(LibraryScope.All, AlbumId: 5), Manual));
        Assert.Equal(AssetSort.ImportDateDescending, Of(new(LibraryScope.RecentlyAdded)));
    }

    [Fact]
    public void Days_are_shown_only_when_the_photos_come_by_date()
    {
        Assert.True(LibraryNavigation.AllPhotos.IsByDate(null, AssetSort.CaptureDateDescending));
        Assert.True(new LibraryNavigation(LibraryScope.All, AlbumId: 6).IsByDate(Smart, AssetSort.CaptureDateAscending));
        Assert.False(new LibraryNavigation(LibraryScope.All, AlbumId: 5).IsByDate(Manual, AssetSort.CaptureDateDescending));
        Assert.False(new LibraryNavigation(LibraryScope.RecentlyAdded).IsByDate(null, AssetSort.CaptureDateDescending));
        Assert.False(LibraryNavigation.AllPhotos.IsByDate(null, AssetSort.ImportDateDescending));
    }

    [Fact]
    public void A_smart_album_is_its_rules_and_a_manual_one_its_photos()
    {
        var smart = new LibraryNavigation(LibraryScope.All, AlbumId: 6).Query(Smart, null, false, AssetSort.CaptureDateDescending);
        Assert.Equal((null, Smart.SmartDefinition), (smart.AlbumId, smart.Smart));
        var manual = new LibraryNavigation(LibraryScope.All, AlbumId: 5).Query(Manual, MediaType.Video, true, AssetSort.CaptureDateDescending);
        Assert.Equal((5, null, MediaType.Video, true), (manual.AlbumId, manual.Smart, manual.MediaType, manual.Favorite));
    }

    [Fact]
    public void The_filter_wins_over_the_text_and_the_text_over_nothing()
    {
        var search = new LibraryNavigation(LibraryScope.All, SearchText: "videos playa");
        Assert.Equal((MediaType.Video, "playa"), (search.Query(null, null, false, AssetSort.CaptureDateDescending).MediaType, search.Query(null, null, false, AssetSort.CaptureDateDescending).Text));
        Assert.Equal(MediaType.Photo, search.Query(null, MediaType.Photo, false, AssetSort.CaptureDateDescending).MediaType);
    }

    /// <summary>The first grid of a start is read ahead with this query: it is only used when it is exactly the same.</summary>
    [Fact]
    public void The_same_view_asks_for_the_same_every_time() =>
        Assert.Equal(new AssetQuery { Scope = LibraryScope.All, Sort = AssetSort.CaptureDateDescending }, LibraryNavigation.AllPhotos.Query(null, null, false, AssetSort.CaptureDateDescending));

    private static AssetSummary Row(long id, DateTime taken, bool favorite = false, MediaType type = MediaType.Photo) =>
        new(id, Guid.Empty, type, taken, 4, 3, null, favorite, false, 0, false, false, true, ThumbnailState.Ready, $"{id}.jpg", null);

    private static GridUpdate Plan(GridContents shown, IReadOnlyList<AssetSummary> rows, bool years = false) =>
        GridUpdate.Plan(shown, rows, GroupingMode.Days, years, CultureInfo.InvariantCulture, CancellationToken.None);

    private static List<AssetSummary> Days(int count) => [.. Enumerable.Range(0, count).Select(i => Row(i + 1, new DateTime(2024, 5, 20).AddDays(-(i / 3))))];

    [Fact]
    public void The_first_time_everything_is_new()
    {
        var rows = Days(7);
        rows[2] = rows[2] with { MediaType = MediaType.Video };
        var update = Plan(GridContents.Empty, rows, years: true);
        Assert.Null(update.Changes);
        Assert.Equal((6, 3, 7), (update.Photos, update.Contents.Groups.Count, update.Contents.Years.Single().Count));
        Assert.Equal(rows.Select(r => r.Id), update.Contents.Groups.SelectMany(g => g.Ids));
    }

    [Fact]
    public void A_favourite_changes_one_photo_and_no_position()
    {
        var rows = Days(9);
        var shown = Plan(GridContents.Empty, rows).Contents;
        var update = Plan(shown, [.. rows.Select(r => r.Id == 5 ? r with { IsFavorite = true } : r)]);
        Assert.Empty(update.Changes!);
        Assert.True(update.Changed.Single().Value.IsFavorite);
    }

    [Fact]
    public void A_new_photo_is_inserted_and_a_deleted_one_removed()
    {
        var rows = Days(9);
        var shown = Plan(GridContents.Empty, rows).Contents;
        var next = rows.Where(r => r.Id != 4).Append(Row(100, new DateTime(2024, 5, 1))).ToList();
        var update = Plan(shown, next);
        Assert.Equal([new GridChange(GridChangeKind.RemoveItem, 1, 0), new GridChange(GridChangeKind.InsertGroup, 3)], update.Changes);
        Assert.Equal([100], update.Changed.Keys);
    }

    [Fact]
    public void Hundreds_of_photos_replace_the_grid_instead_of_stopping_the_window()
    {
        var rows = Days(3000);
        var shown = Plan(GridContents.Empty, rows).Contents;
        Assert.NotNull(Plan(shown, rows.Skip(600).ToList()).Changes);
        Assert.Null(Plan(shown, rows.Skip(601).ToList()).Changes);
    }

    [Fact]
    public void A_newer_query_stops_the_comparison()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => GridUpdate.Plan(GridContents.Empty, Days(3), GroupingMode.Days, false, CultureInfo.InvariantCulture, cts.Token));
    }
}
