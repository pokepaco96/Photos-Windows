using Microsoft.UI.Dispatching;

namespace PhotosWindows.App.Services;

/// <summary>
/// Marshals work to the UI thread. Services raise events on worker threads; view models use this to update bindings.
/// The services are made before that thread has a queue: what they send meanwhile waits for <see cref="Attach"/>.
/// </summary>
public sealed class UiThread
{
    private readonly Lock _gate = new();
    private readonly List<Action> _waiting = [];
    private volatile DispatcherQueue? _dispatcher;

    public void Attach(DispatcherQueue dispatcher)
    {
        lock (_gate)
        {
            foreach (var action in _waiting) dispatcher.TryEnqueue(() => action());
            _waiting.Clear();
            _dispatcher = dispatcher;
        }
    }

    public bool HasAccess => _dispatcher is { HasThreadAccess: true };

    public void Post(Action action)
    {
        if (HasAccess) action();
        else Enqueue(action);
    }

    public Task RunAsync(Func<Task> action)
    {
        if (HasAccess) return action();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued = Enqueue(async () =>
        {
            try
            {
                await action();
                tcs.SetResult();
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        if (!queued) tcs.SetCanceled();
        return tcs.Task;
    }

    /// <summary>False when the UI thread has already finished.</summary>
    private bool Enqueue(Action action)
    {
        if (_dispatcher is null)
        {
            lock (_gate)
            {
                if (_dispatcher is null)
                {
                    _waiting.Add(action);
                    return true;
                }
            }
        }

        return _dispatcher!.TryEnqueue(() => action());
    }
}
