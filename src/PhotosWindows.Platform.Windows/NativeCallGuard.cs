namespace PhotosWindows.Platform.Windows;

/// <summary>
/// For calls into Windows that now and then never return: waits for each one a limited time, and stops making more while
/// <paramref name="maxStuck"/> of them are still out there, so they can never pile up. As soon as one returns, however
/// late, calls are made again.
/// <para>
/// Seen in the UI suite of 2026-12-24: one of 120 video thumbnails was still running minutes later and held one of the four
/// background places all that time. A call can also be lost for good (see <see cref="OrdinaryThread"/>): it stops counting as
/// "out there" after <paramref name="writeOff"/>.
/// </para>
/// </summary>
internal sealed class NativeCallGuard(TimeSpan timeout, int maxStuck, TimeSpan? writeOff = null)
{
    private readonly TimeSpan _writeOff = writeOff ?? TimeSpan.FromMinutes(2);
    private int _timedOut;
    private int _stuck;

    /// <summary>False while too many calls have not come back: use another way.</summary>
    public bool IsOpen => Volatile.Read(ref _stuck) < maxStuck;

    /// <summary>Calls past the limit that are still running.</summary>
    public int Stuck => Volatile.Read(ref _stuck);

    /// <summary>Calls that did not answer in time since the app started.</summary>
    public int TimedOut => Volatile.Read(ref _timedOut);

    /// <summary>
    /// The result of <paramref name="call"/>, or Answered = false when it did not come in time. What a late call returns
    /// goes to <paramref name="discard"/>. An exception thrown in time is thrown here.
    /// </summary>
    public async Task<(bool Answered, T? Result)> RunAsync<T>(Func<Task<T>> call, Action<T>? discard = null)
    {
        var running = call();
        try
        {
            return (true, await running.WaitAsync(timeout).ConfigureAwait(false));
        }
        catch (TimeoutException) when (!running.IsCompleted)
        {
            Interlocked.Increment(ref _timedOut);
            Interlocked.Increment(ref _stuck);
            var counted = 1;
            void NoLongerCounts()
            {
                if (Interlocked.Exchange(ref counted, 0) == 1) Interlocked.Decrement(ref _stuck);
            }

            _ = Task.Delay(_writeOff).ContinueWith(_ => NoLongerCounts(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _ = running.ContinueWith(late =>
            {
                NoLongerCounts();
                if (late.Exception is null && !late.IsCanceled) discard?.Invoke(late.Result); // reading Exception marks it as seen
            }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return (false, default);
        }
        catch (TimeoutException) when (running.IsCompletedSuccessfully)
        {
            return (true, running.Result); // it finished while the wait was giving up
        }
    }
}
