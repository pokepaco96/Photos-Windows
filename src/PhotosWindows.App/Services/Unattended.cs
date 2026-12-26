using System.Runtime.CompilerServices;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace PhotosWindows.App.Services;

/// <summary>
/// For work nobody awaits. An error in it used to disappear: at best a line in the log when the garbage collector found the
/// task, without saying what it was doing. Being cancelled is not an error.
/// </summary>
internal static class Unattended
{
    /// <summary>Something the page can live without (a cover, a thumbnail): an error goes to the log.</summary>
    public static void Forget(this Task task, [CallerArgumentExpression(nameof(task))] string what = "") => Watch(task, what, tellUser: false);

    /// <summary>Something the user asked for: an error goes to the log and is shown.</summary>
    public static void OrTellUser(this Task task, [CallerArgumentExpression(nameof(task))] string what = "") => Watch(task, what, tellUser: true);

    private static void Watch(Task task, string what, bool tellUser)
    {
        if (!task.IsCompletedSuccessfully) _ = WatchAsync(task, what, tellUser);
    }

    private static async Task WatchAsync(Task task, string what, bool tellUser)
    {
        try
        {
            await task;
        }
        catch (OperationCanceledException)
        {
            // Left or replaced by newer work.
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Unattended work failed: {What}", what);
            if (!tellUser) return;
            try
            {
                await App.Services.GetRequiredService<UiThread>().RunAsync(() => App.Services.GetRequiredService<DialogService>().ShowErrorAsync(Loc.Get("Error_Unexpected"), ex));
            }
            catch (Exception shown) when (shown is System.Runtime.InteropServices.COMException or InvalidOperationException)
            {
                Logger.LogDebug(shown, "The error could not be shown (closing)");
            }
        }
    }

    private static ILogger Logger => App.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(Unattended));
}
