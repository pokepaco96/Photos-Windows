using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PhotosWindows.Application.Common;

namespace PhotosWindows.App.Services;

/// <summary>
/// The libraries that every start loads. The antivirus looks at each one the first time it is opened after it was copied (or
/// after its own update), and the start waited for them one after another: 2 of the 4 seconds. Opened several at a
/// time, it looks at them at the same time.
/// </summary>
internal static class StartupFiles
{
    /// <summary>A library already looked at opens in 0.1 ms, and a new one takes 15 or more.</summary>
    private const int NewMilliseconds = 3;

    /// <summary>
    /// Before anything else of the app, that already waits for its own libraries. Only types of System.Runtime are used here:
    /// each of the others is one more library to load first.
    /// </summary>
    [ModuleInitializer]
    internal static void OpenAhead() => _ = Task.Factory.StartNew(() =>
    {
        var names = StartupLibraries.Names.Split(' ');
        var clock = Stopwatch.GetTimestamp();
        Open(names[^1]);
        if (Stopwatch.GetElapsedTime(clock).TotalMilliseconds < NewMilliseconds) return;
        // Threads of their own: they only wait, and those of the pool are making the services.
        var threads = Environment.ProcessorCount;
        for (var i = 0; i < threads; i++)
        {
            var first = i;
            _ = Task.Factory.StartNew(() =>
            {
                for (var n = first; n < names.Length; n += threads) Open(names[n]);
            }, TaskCreationOptions.LongRunning);
        }
    }, TaskCreationOptions.LongRunning);

    private static unsafe void Open(string name)
    {
        // As an image, which is how it will be loaded: read as a file, it was looked at once more when loaded.
        fixed (char* path = AppContext.BaseDirectory + name + ".dll")
        {
            var library = LoadLibraryExW(path, 0, LoadLibraryAsImageResource);
            if (library != 0) _ = FreeLibrary(library);
        }
    }

    /// <summary>Maps the file as a library without running anything of it.</summary>
    private const uint LoadLibraryAsImageResource = 0x20;

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern unsafe nint LoadLibraryExW(char* fileName, nint reserved, uint flags);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int FreeLibrary(nint library);
}
