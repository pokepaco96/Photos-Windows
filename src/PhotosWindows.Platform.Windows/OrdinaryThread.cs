namespace PhotosWindows.Platform.Windows;

/// <summary>
/// The shell answers a request for a thumbnail on a thread of its own (an STA that ends at once), and an await that does not
/// capture the context goes on right there. An image decoder created on it belongs to that apartment: when the thread ends,
/// its operation is dropped without ever completing, and whoever waits for it waits for ever.
/// <para>
/// Measured on Windows 11 with 6 calls at a time: 71 of 480 never ended. Going back to a thread of the pool first: 0 of
/// 1,440. In the app each one kept a place of the thumbnail queue until it was closed, and with four the background
/// thumbnails stopped.
/// </para>
/// </summary>
internal static class OrdinaryThread
{
    /// <summary>Await this right after an answer from the shell, before calling anything else.</summary>
    public static async Task ReturnAsync() => await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);

    /// <summary>The result of <paramref name="call"/>, going on in a thread of the pool.</summary>
    public static async Task<T> ReturnAsync<T>(Task<T> call)
    {
        try
        {
            return await call.ConfigureAwait(false);
        }
        finally
        {
            await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        }
    }
}
