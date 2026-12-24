namespace PhotosWindows.Application.Common;

/// <summary>
/// Lets work in while the memory it will use fits, in the order it asked. Something bigger than the whole budget goes in
/// alone, so nothing waits for ever.
/// </summary>
public sealed class MemoryBudget(long total)
{
    private readonly Lock _gate = new();
    private readonly LinkedList<(long Cost, TaskCompletionSource Entered)> _waiting = new();
    private long _used;

    /// <summary>A quarter of what this PC has for the app, and never more than 2 GB.</summary>
    public static MemoryBudget ForThisPc() => new(Math.Min(2L << 30, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 4));

    /// <summary>The space taken is given back when the result is disposed.</summary>
    public async Task<IDisposable> EnterAsync(long cost, CancellationToken cancellationToken)
    {
        cost = Math.Clamp(cost, 0, total);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        LinkedListNode<(long, TaskCompletionSource)> place;
        lock (_gate)
        {
            place = _waiting.AddLast((cost, entered));
            LetIn();
        }

        try
        {
            await entered.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            lock (_gate)
            {
                if (place.List is null) _used -= cost; // it was let in at the same moment
                else _waiting.Remove(place);
                LetIn();
            }

            throw;
        }

        return new Room(this, cost);
    }

    private void LetIn()
    {
        while (_waiting.First is { } next && _used + next.Value.Cost <= total)
        {
            _used += next.Value.Cost;
            _waiting.RemoveFirst();
            next.Value.Entered.SetResult();
        }
    }

    private sealed class Room(MemoryBudget budget, long cost) : IDisposable
    {
        private int _left;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) == 1) return;
            lock (budget._gate)
            {
                budget._used -= cost;
                budget.LetIn();
            }
        }
    }
}
