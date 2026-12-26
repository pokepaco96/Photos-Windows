namespace PhotosWindows.Application.Common;

/// <summary>Whether a service is in the middle of something the user should finish or cancel before leaving the library.</summary>
public sealed class WorkUnderWay
{
    private int _count;

    public bool Any => Volatile.Read(ref _count) > 0;

    /// <summary>Counts until it is disposed.</summary>
    public IDisposable Begin()
    {
        Interlocked.Increment(ref _count);
        return new Piece(this);
    }

    private sealed class Piece(WorkUnderWay all) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0) Interlocked.Decrement(ref all._count);
        }
    }
}
