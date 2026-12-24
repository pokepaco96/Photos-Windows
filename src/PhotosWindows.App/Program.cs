using Microsoft.UI.Dispatching;
using PhotosWindows.App.Services;
using PhotosWindows.Platform.Windows;

namespace PhotosWindows.App;

/// <summary>Replaces the Main that XAML generates, to leave before loading any interface when the app is already running.</summary>
public static class Program
{
    internal static SingleInstance? Instance { get; private set; }

    [STAThread]
    private static void Main()
    {
        Instance = SingleInstance.TryClaim(AppHost.Paths.AppDataPath);
        if (Instance is null)
        {
            // Lets the running instance take the foreground, which Windows otherwise denies to a background process.
            _ = NativeMethods.AllowSetForegroundWindow(-1);
            Thread.Sleep(300);
            return;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Microsoft.UI.Xaml.Application.Start(callback =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        Instance.Dispose();
    }
}
