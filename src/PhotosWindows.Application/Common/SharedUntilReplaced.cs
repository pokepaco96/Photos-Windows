namespace PhotosWindows.Application.Common;

/// <summary>
/// Something costly that several threads use at once and that can be thrown away at any moment: it is only disposed when
/// nobody uses it any more. (Taking the face models out while photos were being analysed freed memory that native code was
/// reading, which ends the process.)
/// </summary>
public sealed class SharedUntilReplaced<T>(Func<T> create) : IDisposable
    where T : class, IDisposable
{
    private readonly Lock _gate = new();
    private Shared? _current;

    /// <summary>The current one, made now if there is none. It stays alive until this is disposed.</summary>
    public Use Rent()
    {
        lock (_gate)
        {
            _current ??= new Shared(create());
            _current.Users++;
            return new Use(this, _current);
        }
    }

    /// <summary>The next user gets a new one; the old one goes when its last user is done.</summary>
    public void Reset()
    {
        T? free = null;
        lock (_gate)
        {
            if (_current is null) return;
            _current.Replaced = true;
            if (_current.Users == 0) free = _current.Value;
            _current = null;
        }

        free?.Dispose();
    }

    public void Dispose() => Reset();

    private void Return(Shared shared)
    {
        bool free;
        lock (_gate) free = --shared.Users == 0 && shared.Replaced;
        if (free) shared.Value.Dispose();
    }

    internal sealed class Shared(T value)
    {
        public readonly T Value = value;
        public int Users;
        public bool Replaced;
    }

    public sealed class Use : IDisposable
    {
        private readonly SharedUntilReplaced<T> _owner;
        private Shared? _shared;

        internal Use(SharedUntilReplaced<T> owner, Shared shared) => (_owner, _shared) = (owner, shared);

        public T Value => _shared?.Value ?? throw new ObjectDisposedException(nameof(Use));

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _shared, null) is { } shared) _owner.Return(shared);
        }
    }
}
