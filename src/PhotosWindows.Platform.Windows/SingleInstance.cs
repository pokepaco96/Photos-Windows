using System.Security.Cryptography;
using System.Text;

namespace PhotosWindows.Platform.Windows;

/// <summary>
/// One running app per profile folder. The first one owns a named event; the next ones find it, ask the first to show its
/// window and leave. Windows removes the event when its owner ends, however it ends, so a crash never blocks the app.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly EventWaitHandle _event;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(EventWaitHandle handle) => _event = handle;

    /// <summary>Null when another instance has the same profile: it has been asked to come to the front.</summary>
    public static SingleInstance? TryClaim(string profileFolder)
    {
        var name = Path.GetFullPath(profileFolder).TrimEnd('\\', '/').ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 12));
        var handle = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PhotosWindows-" + key, out var first);
        if (first) return new SingleInstance(handle);
        handle.Set();
        handle.Dispose();
        return null;
    }

    /// <summary><paramref name="show"/> runs on a worker thread every time another instance is started.</summary>
    public void OnAnotherStarted(Action show) => _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) => show(), null, Timeout.Infinite, executeOnlyOnce: false);

    public void Dispose()
    {
        _wait?.Unregister(null);
        _event.Dispose();
    }
}
