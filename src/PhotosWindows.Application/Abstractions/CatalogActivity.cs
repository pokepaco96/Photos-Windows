namespace PhotosWindows.Application.Abstractions;

/// <summary>
/// Tells when something was written to the catalog, whoever did it. Background work waits for this instead of asking every
/// few seconds whether there is anything to do: with the app open and nobody using it, nothing runs.
/// </summary>
public sealed class CatalogActivity
{
    private TaskCompletionSource _next = New();

    /// <summary>
    /// Completes at the next change. Take it before looking whether there is work and wait for it after: a change in between
    /// is not missed.
    /// </summary>
    public Task NextChange => Volatile.Read(ref _next).Task;

    public void Changed() => Interlocked.Exchange(ref _next, New()).TrySetResult();

    private static TaskCompletionSource New() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
