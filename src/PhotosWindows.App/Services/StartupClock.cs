using System.Diagnostics;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PhotosWindows.App.Services;

/// <summary>Milliseconds from the start of the process to each step until the first photo is seen, in one line of the log.</summary>
internal static class StartupClock
{
    private static readonly StringBuilder Steps = new();
    private static readonly double Before = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
    private static readonly long Here = Stopwatch.GetTimestamp();

    public static bool IsRunning { get; private set; } = true;

    public static void Mark(string step)
    {
        if (!IsRunning) return;
        lock (Steps) Steps.Append(CultureInfo.InvariantCulture, $"{(Steps.Length == 0 ? "" : ", ")}{step} {Before + Stopwatch.GetElapsedTime(Here).TotalMilliseconds:0}");
    }

    /// <summary>The start is over (only the first time).</summary>
    public static void End(string step, ILogger logger)
    {
        if (!IsRunning) return;
        Mark(step);
        IsRunning = false;
        lock (Steps) logger.LogInformation("Start, ms: {Steps}", Steps.ToString());
    }
}
