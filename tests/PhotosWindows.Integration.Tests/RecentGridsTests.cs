using System.Runtime.CompilerServices;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

/// <summary>A grid is shown again without reading it only while nothing has been written to the catalog.</summary>
public class RecentGridsTests
{
    private static readonly AssetQuery Everything = new();

    private static RecentGrids.Grid Grid(AssetQuery query, Task change) => new(query, GroupingMode.Days, new GridContents([], [], []), change);

    [Fact]
    public async Task Any_write_to_the_catalog_leaves_it_out_of_date()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var (recent, changes) = (host.Get<RecentGrids>(), host.Get<CatalogActivity>());
        var kept = Grid(Everything, changes.NextChange);
        recent.Keep(kept);
        Assert.Same(kept, recent.Find(new AssetQuery()));
        Assert.Null(recent.Find(new AssetQuery { Favorite = true }));

        await host.Get<IAlbumRepository>().CreateAlbumAsync("New", AlbumKind.Manual, null, null, CancellationToken.None);
        Assert.Null(recent.Find(new AssetQuery()));
        recent.Keep(kept); // and it is not kept again
        Assert.Null(recent.Find(new AssetQuery()));
    }

    /// <summary>Imports and thumbnails write in groups: who asked for the write must not find the grid from before it.</summary>
    [Fact]
    public async Task When_a_shared_write_ends_the_old_grid_is_already_gone()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var (recent, changes, db) = (host.Get<RecentGrids>(), host.Get<CatalogActivity>(), host.Get<Infrastructure.Persistence.SqliteDb>());
        for (var i = 0; i < 300; i++)
        {
            recent.Keep(Grid(Everything, changes.NextChange));
            await db.WriteTogetherAsync((_, _) => Task.FromResult(true), CancellationToken.None);
            Assert.Null(recent.Find(Everything));
        }
    }

    [Fact]
    public async Task What_depends_on_the_time_is_always_read()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var (recent, changes) = (host.Get<RecentGrids>(), host.Get<CatalogActivity>());
        foreach (var query in new[] { new AssetQuery { Scope = LibraryScope.RecentlyAdded }, new AssetQuery { Smart = SmartAlbumDefinition.Empty } })
        {
            recent.Keep(Grid(query, changes.NextChange));
            Assert.Null(recent.Find(query));
        }
    }

    [Fact]
    public async Task Only_the_last_two_are_in_memory_and_none_of_another_library()
    {
        await using var host = new TestHost();
        await host.CreateLibraryAsync();
        var (recent, changes) = (host.Get<RecentGrids>(), host.Get<CatalogActivity>());
        var (first, second) = Fill(recent, changes);
        GC.Collect();
        Assert.False(first.IsAlive);
        Assert.True(second.IsAlive);
        Assert.NotNull(recent.Find(new AssetQuery { Text = "2" }));

        host.Get<LibraryManager>().Close();
        Assert.Null(recent.Find(new AssetQuery { Text = "2" }));
        Assert.Null(recent.Find(new AssetQuery { Text = "3" }));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference First, WeakReference Second) Fill(RecentGrids recent, CatalogActivity changes)
    {
        var grids = Enumerable.Range(1, 3).Select(i => Grid(new AssetQuery { Text = $"{i}" }, changes.NextChange)).ToArray();
        foreach (var grid in grids) recent.Keep(grid);
        return (new WeakReference(grids[0]), new WeakReference(grids[1]));
    }
}
