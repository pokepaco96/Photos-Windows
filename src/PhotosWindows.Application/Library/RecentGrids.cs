using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Library;

/// <summary>
/// The rows of the last grids that were left, for when the user comes back to them (from the viewer, an album or another
/// section) and nothing has been written to the catalog since. With 50,000 photos, reading them again took 100 ms and gave
/// the garbage collector so many new objects that it stopped the window for 30 ms.
/// </summary>
public sealed class RecentGrids
{
    /// <summary>The whole library and the section or album being looked at.</summary>
    private const int Kept = 2;

    private readonly object _gate = new();
    private readonly List<Grid> _grids = [];
    private Task? _watched;

    public RecentGrids(ILibraryContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.LibraryChanged += (_, _) => Clear();
    }

    /// <param name="Query">What was asked for.</param>
    /// <param name="Mode">How it was grouped.</param>
    /// <param name="Contents">What came out.</param>
    /// <param name="Change"><see cref="CatalogActivity.NextChange"/>, taken before asking: when it completes, this is out of date.</param>
    public sealed record Grid(AssetQuery Query, GroupingMode Mode, GridContents Contents, Task Change);

    public void Keep(Grid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        // These two also depend on the time.
        if (grid.Query.Scope == LibraryScope.RecentlyAdded || grid.Query.Smart is not null || grid.Change.IsCompleted) return;
        lock (_gate)
        {
            _grids.RemoveAll(g => g.Query == grid.Query);
            _grids.Insert(0, grid);
            if (_grids.Count > Kept) _grids.RemoveAt(Kept);
            if (_watched == grid.Change) return;
            _watched = grid.Change;
        }

        // Once out of date nobody will ask for them: their memory is given back without waiting for the next grid.
        grid.Change.ContinueWith((_, me) => ((RecentGrids)me!).DropOld(), this, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>The same question answered before, however it was grouped, or null when it has to be asked again.</summary>
    public Grid? Find(AssetQuery query)
    {
        lock (_gate) return _grids.Find(g => g.Query == query && !g.Change.IsCompleted);
    }

    private void DropOld()
    {
        lock (_gate) _grids.RemoveAll(g => g.Change.IsCompleted);
    }

    private void Clear()
    {
        lock (_gate) _grids.Clear();
    }
}
