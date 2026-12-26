namespace PhotosWindows.Application.Common;

/// <summary>
/// Progress for the screen: workers report as often as they like, and only the most recent report is shown, at most once
/// per interval. An import from a phone reported every file on its own: hundreds of updates waiting in line kept the window
/// from answering for up to 0.9 s at a time (measured on 2026-12-25).
/// </summary>
/// <param name="post">Runs an action on the thread that shows the progress.</param>
/// <param name="show">Shows a report, on that thread. The last one always arrives; it can do so after the work has ended.</param>
public sealed class LatestProgress<T>(Action<Action> post, Action<T> show, TimeSpan? interval = null) : IProgress<T>
{
    /// <summary>Fifteen times a second: more is not seen, and costs a layout of the page each time.</summary>
    private readonly long _interval = (long)(interval ?? TimeSpan.FromMilliseconds(66)).TotalMilliseconds;
    private readonly Lock _gate = new();
    private T _latest = default!;
    private bool _pending;
    private long? _shown;

    public void Report(T value)
    {
        long wait;
        lock (_gate)
        {
            _latest = value;
            if (_pending) return;
            _pending = true;
            wait = _shown is { } at ? at + _interval - Environment.TickCount64 : 0;
        }

        if (wait <= 0) post(Show);
        else _ = Task.Delay(TimeSpan.FromMilliseconds(wait)).ContinueWith(_ => post(Show), CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
    }

    private void Show()
    {
        T value;
        lock (_gate)
        {
            value = _latest;
            _pending = false;
            _shown = Environment.TickCount64;
        }

        show(value);
    }
}
