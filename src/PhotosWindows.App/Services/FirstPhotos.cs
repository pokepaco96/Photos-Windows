using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;

namespace PhotosWindows.App.Services;

/// <summary>
/// The photos of the first grid, read while the window is still being made. They are used once, and only when the grid asks
/// for exactly that and nothing of the catalog has changed since.
/// </summary>
public sealed class FirstPhotos(IAssetRepository assets, ISettingsStore settings, CatalogActivity changes)
{
    private sealed record Reading(AssetQuery Query, Task Change, Task<IReadOnlyList<AssetSummary>> Rows);

    private Reading? _reading;

    /// <summary>Call it with the library open and off the UI thread.</summary>
    public void Read()
    {
        var change = changes.NextChange;
        var query = LibraryNavigation.AllPhotos.Query(null, null, false, settings.Load().DefaultSort);
        _reading = new Reading(query, change, assets.QueryAsync(query, CancellationToken.None));
    }

    public Task<IReadOnlyList<AssetSummary>>? Take(AssetQuery query) =>
        Interlocked.Exchange(ref _reading, null) is { } reading && reading.Query == query && !reading.Change.IsCompleted ? reading.Rows : null;
}
