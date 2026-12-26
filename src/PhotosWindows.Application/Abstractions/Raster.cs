using PhotosWindows.Domain;

namespace PhotosWindows.Application.Abstractions;

/// <summary>
/// Decoded pixels in BGRA 8-bit, straight (non-premultiplied) alpha, row-major, stride = Width * 4.
/// EXIF orientation has NOT been applied: <see cref="Orientation"/> carries it.
/// </summary>
public sealed class RasterImage
{
    public RasterImage(int width, int height, byte[] pixels, int orientation = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentNullException.ThrowIfNull(pixels);
        if (pixels.LongLength != (long)width * height * 4)
        {
            throw new ArgumentException("Pixel buffer size does not match dimensions.", nameof(pixels));
        }

        Width = width;
        Height = height;
        Pixels = pixels;
        Orientation = orientation is >= 1 and <= 8 ? orientation : 1;
    }

    public int Width { get; }
    public int Height { get; }
    public byte[] Pixels { get; }
    public int Orientation { get; }

    /// <summary>Colour space of <see cref="Pixels"/> when it is not sRGB: the renderer converts them.</summary>
    public ColorProfile? Profile { get; init; }

    /// <summary>Known to have no transparency at all; false when nobody has looked.</summary>
    public bool IsOpaque { get; init; }
}

/// <summary>A rectangle of whole pixels.</summary>
public readonly record struct PixelArea(int X, int Y, int Width, int Height)
{
    /// <summary>With this many more pixels on every side, inside an image of the given size.</summary>
    public PixelArea Grow(int pixels, int imageWidth, int imageHeight)
    {
        var (x, y) = (Math.Max(0, X - pixels), Math.Max(0, Y - pixels));
        return new PixelArea(x, y, Math.Min(imageWidth, X + Width + pixels) - x, Math.Min(imageHeight, Y + Height + pixels) - y);
    }
}

/// <summary>An ICC profile, or Display P3 when the file only names it.</summary>
public sealed record ColorProfile(byte[]? Icc, bool DisplayP3);

/// <summary>
/// Pluggable still-image decoder. Several decoders can be registered; the first that supports a family wins.
/// The cross-platform implementation lives in PhotosWindows.Imaging; the Windows platform layer adds WIC
/// (HEIF, AVIF, TIFF, camera RAW through installed codecs).
/// </summary>
public interface IRasterDecoder
{
    string Name { get; }

    /// <summary>Lower runs first.</summary>
    int Priority { get; }

    bool CanDecode(FormatFamily family);

    /// <summary>
    /// Decodes the image, optionally downscaled so that its longest side is at least <paramref name="minLongSide"/>
    /// (decoders may use that hint to decode faster). Throws <see cref="MediaDecodeException"/> on failure.
    /// </summary>
    Task<RasterImage> DecodeAsync(string path, FormatFamily family, int? minLongSide, CancellationToken cancellationToken);

    /// <summary>Stored size and orientation, read from the header; null when this decoder cannot tell them.</summary>
    Task<(int Width, int Height, int Orientation)?> ReadLayoutAsync(string path, FormatFamily family, CancellationToken cancellationToken) =>
        Task.FromResult<(int, int, int)?>(null);

    /// <summary>
    /// Only the pixels of <paramref name="area"/> (stored pixels, orientation not applied) at full resolution; null when the
    /// decoder cannot read a part of a file.
    /// </summary>
    Task<RasterImage?> TryDecodeAreaAsync(string path, FormatFamily family, PixelArea area, CancellationToken cancellationToken) =>
        Task.FromResult<RasterImage?>(null);

    /// <summary>
    /// The thumbnail stored inside the file (HEIC, RAW…) when it exists and covers <paramref name="minLongSide"/> well
    /// enough; null otherwise. Never decodes the full image, so it is cheap enough for a first paint.
    /// </summary>
    Task<RasterImage?> TryDecodeEmbeddedThumbnailAsync(string path, FormatFamily family, int minLongSide, CancellationToken cancellationToken) =>
        Task.FromResult<RasterImage?>(null);
}

/// <summary>Extracts a representative still frame from a video file.</summary>
public interface IVideoFrameExtractor
{
    /// <summary>The frame, or null when this video cannot be decoded here. Throws <see cref="DecoderBusyException"/> when it can be tried later.</summary>
    Task<RasterImage?> ExtractPosterFrameAsync(string path, int maxLongSide, CancellationToken cancellationToken);
}

public sealed class MediaDecodeException : Exception
{
    public MediaDecodeException(string message) : base(message) { }
    public MediaDecodeException(string message, Exception inner) : base(message, inner) { }
    public MediaDecodeException() { }
}

/// <summary>The decoder is held by another file that does not end: nothing is wrong with this one, it can be tried later.</summary>
public sealed class DecoderBusyException : Exception
{
    public DecoderBusyException(string message) : base(message) { }
    public DecoderBusyException(string message, Exception inner) : base(message, inner) { }
    public DecoderBusyException() { }
}

/// <summary>Limits applied before decoding to defend against decompression bombs.</summary>
public static class DecodeLimits
{
    /// <summary>Maximum pixels accepted for a still image (~200 MP).</summary>
    public const long MaxPixels = 200L * 1000 * 1000;

    /// <summary>Maximum file size read for a still image (2 GiB).</summary>
    public const long MaxStillFileBytes = 2L * 1024 * 1024 * 1024;
}
