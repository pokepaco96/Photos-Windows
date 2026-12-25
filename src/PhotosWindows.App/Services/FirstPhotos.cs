using System.Globalization;
using Microsoft.Extensions.Logging;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;

namespace PhotosWindows.App.Services;

/// <summary>
/// The first grid, read and grouped while the window is still being made: the page is then laid out once, with its photos,
/// instead of empty and again. It is used once, and only when the grid asks for exactly that and nothing of the catalog has
/// changed since.
/// </summary>
public sealed class FirstPhotos(IAssetRepository assets, ISettingsStore settings, CatalogActivity changes, ThumbnailService thumbnails, ILogger<FirstPhotos> logger)
{
    private sealed record Reading(AssetQuery Query, GroupingMode Mode, Task Change, PreparedGrid Grid);

    /// <summary>What fits in a window of an ordinary size; the others are read when their tile is made.</summary>
    private const int ThumbnailsRead = 40;

    private Reading? _reading;

    /// <summary>Call it with the library open and off the UI thread.</summary>
    public async Task ReadAsync()
    {
        try
        {
            var change = changes.NextChange;
            var sort = settings.Load().DefaultSort;
            var query = LibraryNavigation.AllPhotos.Query(null, null, false, sort);
            var byDate = LibraryNavigation.AllPhotos.IsByDate(null, sort);
            var mode = byDate ? GroupingMode.Days : GroupingMode.None;
            var rows = await assets.QueryAsync(query, CancellationToken.None).ConfigureAwait(false);
            var grid = PreparedGrid.Make(GridContents.Empty, rows, mode, byDate, CultureInfo.CurrentCulture, CancellationToken.None);
            foreach (var (group, i) in grid.Groups.SelectMany(g => Enumerable.Range(0, g.Count).Select(i => (g, i))).Take(ThumbnailsRead))
            {
                var (picture, stream) = await ImageLoader.ReadAsync(() => thumbnails.TryGetCached(group.Photo(i), ThumbnailSize.Small), CancellationToken.None).ConfigureAwait(false);
                if (stream is not null) group.Tile(i).Prepare(picture!, stream);
            }

            _reading = new Reading(query, mode, change, grid);
        }
        catch (Exception ex) when (ex is System.Data.Common.DbException or IOException or InvalidOperationException)
        {
            logger.LogWarning(ex, "The first photos could not be read ahead"); // the page reads them again, and tells the user
        }
    }

    /// <summary>The grid, and the change of the catalog that will leave it out of date.</summary>
    public (PreparedGrid Grid, Task Change)? Take(AssetQuery query, GroupingMode mode) =>
        Interlocked.Exchange(ref _reading, null) is { } reading && reading.Query == query && reading.Mode == mode && !reading.Change.IsCompleted ? (reading.Grid, reading.Change) : null;
}
