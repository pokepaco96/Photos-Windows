using PhotosWindows.Domain;

namespace PhotosWindows.Application.Abstractions;

public enum OutputFormat
{
    Jpeg = 0,
    Png = 1,
    WebP = 2,
}

public sealed record EncodeOptions(OutputFormat Format = OutputFormat.Jpeg, int Quality = 90)
{
    public static EncodeOptions PreviewJpeg { get; } = new(OutputFormat.Jpeg, 88);
    public static EncodeOptions ThumbnailJpeg { get; } = new(OutputFormat.Jpeg, 82);

    public string FileExtension => Format switch
    {
        OutputFormat.Png => ".png",
        OutputFormat.WebP => ".webp",
        _ => ".jpg",
    };
}

public sealed record RenderedImage(byte[] Encoded, int Width, int Height, OutputFormat Format);

/// <summary>
/// Applies EXIF orientation + an <see cref="EditRecipe"/> and encodes the result.
/// The same pipeline is used for thumbnails, the viewer, the editor preview and export,
/// so what the user sees is what gets exported.
/// </summary>
public interface IImageRenderer
{
    /// <param name="maxLongSide">Downscale so the longest side of the result is at most this value; null = full resolution.</param>
    /// <remarks>CPU-bound work runs on the thread pool; callers do not need to wrap it in Task.Run.</remarks>
    Task<RenderedImage> RenderAsync(string sourcePath, FormatFamily family, EditRecipe recipe, int? maxLongSide, EncodeOptions encode, CancellationToken cancellationToken);

    Task<RenderedImage> RenderAsync(RasterImage source, EditRecipe recipe, int? maxLongSide, EncodeOptions encode, CancellationToken cancellationToken);

    /// <summary>
    /// The same finished picture as <c>RenderAsync</c> with the same arguments, as pixels: to show it at once instead of
    /// encoding it and decoding it again.
    /// </summary>
    Task<RasterImage> RenderPixelsAsync(string sourcePath, FormatFamily family, EditRecipe recipe, int? maxLongSide, CancellationToken cancellationToken) =>
        Task.FromException<RasterImage>(new MediaDecodeException("This renderer only makes encoded pictures."));

    /// <inheritdoc cref="RenderPixelsAsync(string, FormatFamily, EditRecipe, int?, CancellationToken)"/>
    Task<RasterImage> RenderPixelsAsync(RasterImage source, EditRecipe recipe, int? maxLongSide, CancellationToken cancellationToken) =>
        Task.FromException<RasterImage>(new MediaDecodeException("This renderer only makes encoded pictures."));

    /// <summary>Encodes pixels as they are.</summary>
    Task<RenderedImage> EncodeAsync(RasterImage image, EncodeOptions encode, CancellationToken cancellationToken) =>
        RenderAsync(image, EditRecipe.Identity, null, encode, cancellationToken);

    /// <summary><see cref="DecodeOrientedAsync"/> of a picture that was just encoded and is still in memory.</summary>
    Task<RasterImage> DecodeOrientedAsync(byte[] encoded, int maxLongSide, CancellationToken cancellationToken) =>
        Task.FromException<RasterImage>(new MediaDecodeException("This renderer only reads files."));

    /// <summary>Decodes (orientation applied) and returns raw pixels, downscaled; used for previews and analysis such as perceptual hashing.</summary>
    Task<RasterImage> DecodeOrientedAsync(string sourcePath, FormatFamily family, int maxLongSide, CancellationToken cancellationToken);

    /// <summary>
    /// Part of the finished picture (<paramref name="region"/>, as fractions of it) with the detail the whole one would have
    /// at <paramref name="wholeLongSide"/> pixels, never more than the original has. Only the pixels of that part are kept in
    /// memory, so a 200 MP photo can be seen at 100 %.
    /// </summary>
    Task<RasterImage> RenderRegionAsync(string sourcePath, FormatFamily family, EditRecipe recipe, NormalizedRect region, int wholeLongSide, CancellationToken cancellationToken) =>
        Task.FromException<RasterImage>(new MediaDecodeException("This renderer only makes whole pictures."));

    bool CanDecode(FormatFamily family);

    /// <summary>Stored pixel dimensions read from the header only (no full decode); null when unknown.</summary>
    (int Width, int Height)? ProbeSize(string sourcePath, FormatFamily family);

    /// <summary>Encodes the file's embedded thumbnail (oriented), or null when there is none; never decodes the full image.</summary>
    Task<RenderedImage?> TryRenderEmbeddedThumbnailAsync(string sourcePath, FormatFamily family, int maxLongSide, EncodeOptions encode, CancellationToken cancellationToken) =>
        Task.FromResult<RenderedImage?>(null);
}

public interface IPerceptualHasher
{
    /// <summary>64-bit perceptual hash (dHash). Similar images have a small Hamming distance.</summary>
    ulong Compute(RasterImage image);
}
