using System.Security.Cryptography;
using System.Text;

namespace PhotosWindows.Platform.Windows;

/// <summary>
/// One running app per profile folder. The first one owns a named event; the next ones find it, ask the first to show its
/// window and leave. Windows removes the event when its owner ends, however it ends, so a crash never blocks the app.
/// <para>
/// The first one answers that it has heard. One that is closing does not: the new one waits for it to end and starts, instead of
/// leaving the user with no window at all (closing takes a moment when there is work to stop).
/// </para>
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly EventWaitHandle _event;
    private readonly EventWaitHandle _heard;
    private RegisteredWaitHandle? _wait;

    private SingleInstance(EventWaitHandle handle, EventWaitHandle heard) => (_event, _heard) = (handle, heard);

    /// <summary>Null when another instance has the same profile: it has been asked to come to the front.</summary>
    public static SingleInstance? TryClaim(string profileFolder) => TryClaim(profileFolder, TimeSpan.FromSeconds(20));

    /// <param name="patience">How long one that does not answer is waited for: it is starting, or closing.</param>
    internal static SingleInstance? TryClaim(string profileFolder, TimeSpan patience)
    {
        var name = Path.GetFullPath(profileFolder).TrimEnd('\\', '/').ToUpperInvariant();
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 12));
        var heard = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PhotosWindows-heard-" + key);
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); ;)
        {
            var handle = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\PhotosWindows-" + key, out var first);
            if (first)
            {
                heard.Reset();
                return new SingleInstance(handle, heard);
            }

            handle.Set();
            handle.Dispose(); // held only for a moment: it would keep the name alive after its owner ends
            if (!heard.WaitOne(TimeSpan.FromMilliseconds(100)) && waited.Elapsed < patience) continue;
            heard.Dispose();
            return null;
        }
    }

    /// <summary><paramref name="show"/> runs on a worker thread every time another instance is started.</summary>
    public void OnAnotherStarted(Action show) => _wait = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) =>
    {
        _heard.Set();
        show();
    }, null, Timeout.Infinite, executeOnlyOnce: false);

    /// <summary>The window is closed: another one that starts now waits for this one to end.</summary>
    public void Closing()
    {
        _wait?.Unregister(null);
        _wait = null;
    }

    public void Dispose()
    {
        Closing();
        _event.Dispose();
        _heard.Dispose();
    }
}
