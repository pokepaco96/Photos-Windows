using PhotosWindows.Domain;

namespace PhotosWindows.Application.Viewing;

/// <summary>How many pixels of a photo the viewer needs for what is on screen.</summary>
/// <param name="Width">Pixels of the finished picture (with its edits); 0 when not known.</param>
/// <param name="Height">Pixels of the finished picture (with its edits); 0 when not known.</param>
/// <param name="StageLongSide">Long side of the place where it is shown, in screen pixels.</param>
public readonly record struct ViewerResolution(int Width, int Height, int StageLongSide)
{
    /// <summary>
    /// Largest picture kept whole in memory (12 MP photos fit as they are). With more zoom on a bigger photo only the visible
    /// part is rendered, at full detail.
    /// </summary>
    public const int LargestWhole = 4096;

    /// <summary>Pixels of the part rendered at full detail, at most.</summary>
    private const double LargestPart = 12_000_000;

    /// <summary>Long side of the picture in its own pixels; 0 when its size is not known.</summary>
    public int LongSide => Math.Max(Width, Height) is > 1 and var side ? side : 0;

    /// <summary>Long side the screen can show at this zoom (1: the whole photo in the window), never more than the picture has.</summary>
    public int Needed(double zoom)
    {
        var needed = (int)Math.Ceiling(Math.Max(320, StageLongSide) * Math.Max(1, zoom));
        return LongSide > 0 ? Math.Min(needed, LongSide) : needed;
    }

    /// <summary>The same, up to the largest picture that is kept whole.</summary>
    public int Whole(double zoom) => Math.Min(Needed(zoom), LargestWhole);

    /// <summary>The whole picture (now with <paramref name="shown"/> pixels on its long side) is not enough at this zoom: the part on screen needs its own pixels.</summary>
    public bool NeedsPart(double zoom, int shown) => Needed(zoom) > Math.Max(shown, LargestWhole) * 1.1;

    /// <summary>What is on screen is inside the part rendered already, and that part has enough pixels.</summary>
    public static bool Covers(NormalizedRect part, int partLongSide, NormalizedRect visible, int needed) =>
        partLongSide >= needed * 0.95
        && visible.X >= part.X - 1e-3 && visible.Y >= part.Y - 1e-3
        && visible.X + visible.Width <= part.X + part.Width + 1e-3 && visible.Y + visible.Height <= part.Y + part.Height + 1e-3;

    /// <summary>
    /// What is rendered for <paramref name="visible"/>: a quarter more on each side, so that small moves need nothing, unless
    /// that would be too much memory (a 4K window: 12 MP at most). Its edges are whole pixels of the picture: with a
    /// fraction, the part was stretched by up to one pixel and fine lines blurred in bands.
    /// </summary>
    public NormalizedRect Part(NormalizedRect visible, int longSide)
    {
        var scale = longSide / (double)Math.Max(1, LongSide);
        var (width, height) = (Math.Max(1, Math.Round(Width * scale)), Math.Max(1, Math.Round(Height * scale)));
        var pixels = visible.Width * width * visible.Height * height;
        var margin = Math.Clamp((Math.Sqrt(LargestPart / Math.Max(1, pixels)) - 1) / 2, 0.02, 0.25);
        var x = Math.Floor(Math.Max(0, visible.X - visible.Width * margin) * width) / width;
        var y = Math.Floor(Math.Max(0, visible.Y - visible.Height * margin) * height) / height;
        var right = Math.Ceiling(Math.Min(1, visible.X + visible.Width * (1 + margin)) * width) / width;
        var bottom = Math.Ceiling(Math.Min(1, visible.Y + visible.Height * (1 + margin)) * height) / height;
        return new NormalizedRect(x, y, right - x, bottom - y);
    }
}
