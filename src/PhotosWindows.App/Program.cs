using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Platform.Windows;

namespace PhotosWindows.App;

/// <summary>Replaces the Main that XAML generates, to leave before loading any interface when the app is already running.</summary>
public static class Program
{
    internal static SingleInstance? Instance { get; private set; }

    /// <summary>The services, made on another thread while XAML starts on this one.</summary>
    internal static Task<IServiceProvider> Services { get; private set; } = null!;

    /// <summary>The last library is being opened, with those services.</summary>
    internal static Task Opening { get; private set; } = null!;

    [STAThread]
    private static void Main()
    {
        StartupClock.Mark("main");
        Instance = SingleInstance.TryClaim(AppHost.Paths.AppDataPath);
        if (Instance is null)
        {
            // Lets the running instance take the foreground, which Windows otherwise denies to a background process.
            _ = NativeMethods.AllowSetForegroundWindow(-1);
            Thread.Sleep(300);
            return;
        }

        WinRT.ComWrappersSupport.InitializeComWrappers();
        ApplyQaLanguage();
        Services = Task.Run(AppHost.Build);
        Opening = OpenLastLibraryAsync();
        Microsoft.UI.Xaml.Application.Start(callback =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        Instance.Dispose();
    }

    private static async Task OpenLastLibraryAsync()
    {
        var services = await Services.ConfigureAwait(false);
        StartupClock.Mark("services");
        services.GetRequiredService<ILogger<App>>().LogInformation("Photos Windows {Version} starting", typeof(App).Assembly.GetName().Version);
        services.GetRequiredService<BackgroundProcessing>(); // from here on it works on whatever library is opened
        services.GetRequiredService<ShellViewModel>().StartOpening();
    }

    /// <summary>
    /// QA only: PW_QA_LANGUAGE (en-US or es-ES) runs the app in that language whatever the Windows display language, so
    /// the UI automation suite, written against the English strings, also runs on a Spanish desktop. Unset, nothing
    /// changes. Set before any resource or XAML is loaded, and before any other thread formats a date.
    /// </summary>
    private static void ApplyQaLanguage()
    {
        var language = Environment.GetEnvironmentVariable("PW_QA_LANGUAGE");
        if (language is not ("en-US" or "es-ES")) return;
        Microsoft.Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = language;
        var culture = System.Globalization.CultureInfo.GetCultureInfo(language);
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = culture;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = culture;
        System.Globalization.CultureInfo.CurrentCulture = culture;
        System.Globalization.CultureInfo.CurrentUICulture = culture;
    }
}
