using System.Text.Json.Serialization;

namespace PhotosWindows.Application.Library;

/// <summary>A rectangle of the desktop in physical pixels; coordinates can be negative with several monitors.</summary>
public readonly record struct ScreenRect(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
}

/// <summary>Where the window was when it was closed. The size is the one it has when it is not maximised.</summary>
public sealed record SavedWindow(int X, int Y, int Width, int Height, bool Maximized)
{
    [JsonIgnore]
    public ScreenRect Bounds => new(X, Y, Width, Height);
}

/// <summary>Decides where the window opens.</summary>
public static class WindowPlacement
{
    private const int MinWidth = 500;
    private const int MinHeight = 400;

    /// <summary>
    /// The smallest window in which everything can be read and used: 760×520 at 100 %, more with a larger scale, and never
    /// more than the monitor has.
    /// </summary>
    public static (int Width, int Height) Smallest(double scale, ScreenRect area) =>
        (Math.Min((int)Math.Ceiling(760 * scale), area.Width), Math.Min((int)Math.Ceiling(520 * scale), area.Height));

    /// <summary>What has to be on a monitor for the user to be able to take the window: a piece of its title bar.</summary>
    private const int TitleBarHeight = 48;
    private const int VisibleWidth = 160;
    private const int VisibleHeight = 24;

    /// <summary>
    /// The saved place if it can still be seen. The monitor may no longer be there, or have another resolution: then the
    /// window is made smaller, or goes to the usual place on the main monitor.
    /// </summary>
    public static ScreenRect Restore(SavedWindow? saved, IReadOnlyList<ScreenRect> workAreas, ScreenRect main)
    {
        ArgumentNullException.ThrowIfNull(workAreas);
        if (saved is not { Width: >= MinWidth, Height: >= MinHeight }) return Usual(main);
        var title = saved.Bounds with { Height = TitleBarHeight };
        var (area, seen) = workAreas.Select(a => (Area: a, Seen: Overlap(title, a))).MaxBy(a => (long)a.Seen.Width * a.Seen.Height);
        if (seen.Width < VisibleWidth || seen.Height < VisibleHeight) return Usual(main);

        // The borders of a window next to the edge of the screen are outside it: only what is really too big is changed.
        const int borders = 32;
        var (x, width) = saved.Width > area.Width + borders ? (area.X, area.Width) : (saved.X, saved.Width);
        var (y, height) = saved.Height > area.Height + borders ? (area.Y, area.Height) : (saved.Y, saved.Height);
        return new ScreenRect(x, y, width, height);
    }

    /// <summary>1400×900, or 90 % of a smaller screen, in its centre.</summary>
    private static ScreenRect Usual(ScreenRect area)
    {
        var width = Math.Min(1400, (int)(area.Width * 0.9));
        var height = Math.Min(900, (int)(area.Height * 0.9));
        return new ScreenRect(area.X + (area.Width - width) / 2, area.Y + (area.Height - height) / 2, width, height);
    }

    private static ScreenRect Overlap(ScreenRect a, ScreenRect b)
    {
        var (x, y) = (Math.Max(a.X, b.X), Math.Max(a.Y, b.Y));
        return new ScreenRect(x, y, Math.Max(0, Math.Min(a.Right, b.Right) - x), Math.Max(0, Math.Min(a.Bottom, b.Bottom) - y));
    }
}
