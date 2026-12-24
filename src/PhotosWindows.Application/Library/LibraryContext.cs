using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Application.Library;

/// <summary>Holds the currently opened library. Set only by <see cref="LibraryManager"/>.</summary>
public sealed class LibraryContext : ILibraryContext
{
    private readonly AsyncLocal<LibraryInfo?> _pinned = new();
    private volatile LibraryInfo? _current;

    public LibraryInfo? Current => _pinned.Value ?? _current;

    public IDisposable Pin(LibraryInfo library)
    {
        var scope = new PinScope(this, _pinned.Value);
        _pinned.Value = library;
        return scope;
    }

    private sealed class PinScope(LibraryContext owner, LibraryInfo? previous) : IDisposable
    {
        public void Dispose() => owner._pinned.Value = previous;
    }

    public event EventHandler<LibraryInfo?>? LibraryChanged;

    public LibraryInfo RequireCurrent() => Current ?? throw new InvalidOperationException("No library is open.");

    internal void Set(LibraryInfo? library)
    {
        _current = library;
        LibraryChanged?.Invoke(this, library);
    }
}
