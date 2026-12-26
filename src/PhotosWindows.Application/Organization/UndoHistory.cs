using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Application.Organization;

public enum UndoableKind
{
    Favorite,
    Unfavorite,
    Hide,
    Unhide,
    Trash,
    Restore,
    AddToAlbum,
    RemoveFromAlbum,
    ReorderAlbum,
    CaptureDate,
}

/// <summary>Something the user did that can be taken back. <paramref name="Ids"/> are only the photos that really changed.</summary>
public sealed record UndoableChange(UndoableKind Kind, IReadOnlyList<long> Ids);

/// <summary>What was undone. <paramref name="Count"/> is 0 when nothing of it was left (its album no longer exists, for example).</summary>
public sealed record UndoResult(UndoableChange Change, int Count);

/// <summary>
/// The last changes made in the open library, to take them back one by one, newest first. It lasts as long as the library is
/// open and is not saved: what it holds only makes sense against the catalog as it was left.
/// </summary>
public sealed class UndoHistory
{
    /// <summary>More than anybody goes back.</summary>
    internal const int MaxSteps = 50;

    /// <summary>Photos remembered in all the steps together (8 MB); the oldest steps are forgotten first.</summary>
    internal const int MaxPhotos = 1_000_000;

    private readonly ILibraryContext _context;
    private readonly LinkedList<Step> _steps = new();
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly Lock _gate = new();

    public UndoHistory(ILibraryContext context)
    {
        _context = context;
        context.LibraryChanged += (_, _) =>
        {
            lock (_gate) _steps.Clear();
        };
    }

    private sealed record Step(UndoableChange Change, LibraryInfo Library, Func<CancellationToken, Task<int>> Revert);

    /// <summary>Something that can be undone has just been done.</summary>
    public event EventHandler<UndoableChange>? Added;

    /// <summary>A change has just been undone.</summary>
    public event EventHandler<UndoResult>? Undone;

    public bool CanUndo
    {
        get
        {
            lock (_gate) return _steps.Count > 0;
        }
    }

    /// <summary><paramref name="revert"/> takes the change back and says how many photos that changed.</summary>
    internal void Add(UndoableChange change, LibraryInfo library, Func<CancellationToken, Task<int>> revert)
    {
        if (change.Ids.Count == 0) return;
        lock (_gate)
        {
            if (!IsOpen(library)) return; // another library was opened meanwhile
            _steps.AddLast(new Step(change, library, revert));
            while (_steps.Count > 1 && (_steps.Count > MaxSteps || _steps.Sum(s => (long)s.Change.Ids.Count) > MaxPhotos)) _steps.RemoveFirst();
        }

        Added?.Invoke(this, change);
    }

    /// <summary>Takes back the last change. Null when there is none.</summary>
    public async Task<UndoResult?> UndoAsync(CancellationToken ct)
    {
        await _one.WaitAsync(ct).ConfigureAwait(false); // Ctrl+Z held down: one after another, in order
        try
        {
            Step? step;
            lock (_gate)
            {
                step = _steps.Last?.Value;
                if (step is null) return null;
                _steps.RemoveLast();
            }

            UndoResult result;
            using (_context.Pin(step.Library))
            {
                try
                {
                    result = new UndoResult(step.Change, await step.Revert(ct).ConfigureAwait(false));
                }
                catch
                {
                    // Not undone (the disk is full, the catalog is busy): it can be tried again.
                    lock (_gate)
                    {
                        if (IsOpen(step.Library)) _steps.AddLast(step);
                    }

                    throw;
                }
            }

            Undone?.Invoke(this, result);
            return result;
        }
        finally
        {
            _one.Release();
        }
    }

    private bool IsOpen(LibraryInfo library) => _context.Current is { } open && string.Equals(open.RootPath, library.RootPath, StringComparison.OrdinalIgnoreCase);
}
