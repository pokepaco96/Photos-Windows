namespace PhotosWindows.Application.Common;

/// <summary>
/// One load at a time for a page: starting another one cancels the one before, whose results must be dropped. For the
/// thread of the page only.
/// <code>
/// var ct = _load.Start();
/// var rows = await ReadAsync();
/// if (ct.IsCancellationRequested) return; // the user asked for something else meanwhile, or left
/// </code>
/// Without it, two quick changes of folder or filter ended with whichever answered last, and lists filled after an await
/// got the rows of both.
/// </summary>
public sealed class LatestLoad
{
    private CancellationTokenSource? _current;

    /// <summary>Cancels the load under way and returns the token of a new one.</summary>
    public CancellationToken Start()
    {
        Cancel();
        _current = new CancellationTokenSource();
        return _current.Token;
    }

    /// <summary>The page was left, or what it showed is gone: nothing that was loading matters any more.</summary>
    public void Cancel()
    {
        var current = _current;
        _current = null;
        if (current is null) return;
        current.Cancel();
        current.Dispose(); // a token already handed out keeps saying it was cancelled
    }
}
