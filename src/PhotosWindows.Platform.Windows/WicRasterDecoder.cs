using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Domain;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PhotosWindows.Platform.Windows;

/// <summary>
/// Decodes images through Windows Imaging Component. Supports whatever codecs are installed: TIFF and BMP are built in;
/// HEIF/HEIC, AVIF and camera RAW require the free "HEIF Image Extensions", "AV1 Video Extension" and
/// "Raw Image Extension" from Microsoft Store. When a codec is missing, a <see cref="MediaDecodeException"/>
/// with an actionable message is thrown.
/// </summary>
public sealed class WicRasterDecoder : IRasterDecoder
{
    private const string OrientationProperty = "System.Photo.Orientation";
    private static readonly FormatFamily[] Families = [FormatFamily.Heif, FormatFamily.Avif, FormatFamily.Tiff, FormatFamily.Raw, FormatFamily.Bmp];
    private readonly ILogger<WicRasterDecoder> _logger;

    public WicRasterDecoder(ILogger<WicRasterDecoder> logger) => _logger = logger;

    public string Name => "Windows Imaging Component";

    public int Priority => 10;

    public bool CanDecode(FormatFamily family) => Families.Contains(family);

    public async Task<RasterImage> DecodeAsync(string path, FormatFamily family, int? minLongSide, CancellationToken cancellationToken)
    {
        try
        {
            // StorageFile rejects paths with mixed separators ("The specified path is invalid"): normalize first.
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(cancellationToken).ConfigureAwait(false);
            using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read).AsTask(cancellationToken).ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);

            var width = decoder.PixelWidth;
            var height = decoder.PixelHeight;
            if ((long)width * height > DecodeLimits.MaxPixels || width == 0 || height == 0)
            {
                throw new MediaDecodeException("The image dimensions exceed the safety limit.").Because(UserError.PictureTooLarge);
            }

            // Small targets (grid tiles, hashes): an embedded HEIF thumbnail avoids decoding the whole HEVC image.
            // Measured on Windows 11 with iPhone HEICs: 20–35 ms instead of 450–1000 ms, and no HEVC decoder instance.
            // Only when the file stores one: otherwise Windows "makes" a thumbnail by decoding the whole image, and the
            // image would then be decoded twice (see HeifThumbnailProbe).
            if (family == FormatFamily.Heif && minLongSide is { } small && small > 0 && small <= EmbeddedThumbnailMaxTarget
                && HeifThumbnailProbe.HasThumbnail(Path.GetFullPath(path)) != false)
            {
                var embedded = await TryEmbeddedThumbnailAsync(decoder, HeifThumbnailProbe.ReadColorProfile(Path.GetFullPath(path)), small, cancellationToken).ConfigureAwait(false);
                if (embedded is not null) return embedded;
            }

            var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
            if (minLongSide is { } target && target > 0 && Math.Max(width, height) > target)
            {
                var scale = target / (double)Math.Max(width, height);
                transform.ScaledWidth = (uint)Math.Max(1, Math.Round(width * scale));
                transform.ScaledHeight = (uint)Math.Max(1, Math.Round(height * scale));
            }

            // The decode is never abandoned: with AsTask(token) a cancel completed the task at once while WIC kept
            // decoding, so the caller's worker slot was released and new decodes piled up on top of the old ones
            // (20 GB private memory while browsing quickly through HEICs on Windows 11). The work runs to the end and
            // the cancellation is honoured afterwards; the slot stays taken exactly as long as WIC is working.
            // HEIF and AVIF go through a Media Foundation video decoder (~300–450 MB and 45–80 threads each): the number
            // running in the whole process is limited, with the viewer first (see HeavyDecodeGate).
            using var slot = family is FormatFamily.Heif or FormatFamily.Avif
                ? await HeavyDecodeGate.Shared.AcquireAsync(cancellationToken).ConfigureAwait(false)
                : null;
            cancellationToken.ThrowIfCancellationRequested();
            using var activity = slot is not null ? DecodeActivity.Begin(DecodeKind.HeifFull) : null;
            var pixels = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Straight,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = pixels.DetachPixelData();
            var outWidth = transform.ScaledWidth != 0 ? (int)transform.ScaledWidth : (int)width;
            var outHeight = transform.ScaledHeight != 0 ? (int)transform.ScaledHeight : (int)height;
            var orientation = await ReadOrientationAsync(decoder).ConfigureAwait(false);
            return new RasterImage(outWidth, outHeight, bytes, orientation);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or MediaDecodeException))
        {
            _logger.LogDebug(ex, "WIC could not decode {File}", Path.GetFileName(path));
            throw Failure(ex, family);
        }
    }

    public async Task<(int Width, int Height, int Orientation)?> ReadLayoutAsync(string path, FormatFamily family, CancellationToken cancellationToken)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(cancellationToken).ConfigureAwait(false);
            using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read).AsTask(cancellationToken).ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
            if ((long)decoder.PixelWidth * decoder.PixelHeight is <= 0 or > DecodeLimits.MaxPixels) return null;
            return ((int)decoder.PixelWidth, (int)decoder.PixelHeight, await ReadOrientationAsync(decoder).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or MediaDecodeException))
        {
            throw Failure(ex, family);
        }
    }

    public async Task<RasterImage?> TryDecodeAreaAsync(string path, FormatFamily family, PixelArea area, CancellationToken cancellationToken)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask(cancellationToken).ConfigureAwait(false);
            using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read).AsTask(cancellationToken).ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(cancellationToken).ConfigureAwait(false);
            var transform = new BitmapTransform { Bounds = new BitmapBounds { X = (uint)area.X, Y = (uint)area.Y, Width = (uint)area.Width, Height = (uint)area.Height } };
            // Same rules as a full decode: limited in the whole process, and never abandoned once started.
            using var slot = family is FormatFamily.Heif or FormatFamily.Avif
                ? await HeavyDecodeGate.Shared.AcquireAsync(cancellationToken).ConfigureAwait(false)
                : null;
            cancellationToken.ThrowIfCancellationRequested();
            using var activity = slot is not null ? DecodeActivity.Begin(DecodeKind.HeifFull) : null;
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return new RasterImage(area.Width, area.Height, pixels.DetachPixelData(), await ReadOrientationAsync(decoder).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or MediaDecodeException))
        {
            throw Failure(ex, family);
        }
    }

    public async Task<RasterImage?> TryDecodeEmbeddedThumbnailAsync(string path, FormatFamily family, int minLongSide, CancellationToken cancellationToken)
    {
        if (family is not (FormatFamily.Heif or FormatFamily.Avif or FormatFamily.Raw)) return null;
        // No stored thumbnail: asking Windows for one would cost a full decode (see HeifThumbnailProbe).
        if (family == FormatFamily.Heif && HeifThumbnailProbe.HasThumbnail(Path.GetFullPath(path)) == false) return null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var file = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(path)).AsTask().ConfigureAwait(false);
            using IRandomAccessStream stream = await file.OpenAsync(FileAccessMode.Read).AsTask().ConfigureAwait(false);
            var decoder = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
            var profile = family == FormatFamily.Heif ? HeifThumbnailProbe.ReadColorProfile(Path.GetFullPath(path)) : null;
            return await TryEmbeddedThumbnailCoreAsync(decoder, profile, minLongSide, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "No embedded thumbnail for {File}", Path.GetFileName(path));
            return null;
        }
    }

    /// <summary>Largest requested long side for which an embedded thumbnail may be used (grid tiles are 360 px).</summary>
    internal const int EmbeddedThumbnailMaxTarget = 512;

    /// <summary>
    /// An embedded thumbnail is used when its long side is at least this fraction of the target. iPhone HEICs carry
    /// 320–416 px thumbnails, and 252 px ones for some photos (≈5 % of the test library); grid tiles show ~180 logical px.
    /// </summary>
    internal const double EmbeddedThumbnailMinCoverage = 0.66;

    /// <summary>
    /// Returns the image's embedded thumbnail when it is big enough for <paramref name="target"/> and has the same
    /// proportions as the image (so it is not a crop); null otherwise (the caller decodes the full image).
    /// </summary>
    private async Task<RasterImage?> TryEmbeddedThumbnailAsync(BitmapDecoder decoder, ColorProfile? profile, int target, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return await TryEmbeddedThumbnailCoreAsync(decoder, profile, target, cancellationToken).ConfigureAwait(false);
    }

    private async Task<RasterImage?> TryEmbeddedThumbnailCoreAsync(BitmapDecoder decoder, ColorProfile? profile, int target, CancellationToken cancellationToken)
    {
        try
        {
            // The embedded tile of a HEIF is itself HEVC: limited process-wide, the viewer first (HeavyDecodeGate.Embedded).
            // Waiting for the slot honours the caller's token, so a tile scrolled away never starts a decoder; once the
            // decode has started it is never abandoned and the slot is held until Windows returns.
            using var slot = decoder.DecoderInformation?.CodecId == BitmapDecoder.HeifDecoderId
                ? await HeavyDecodeGate.Embedded.AcquireAsync(cancellationToken).ConfigureAwait(false)
                : null;
            cancellationToken.ThrowIfCancellationRequested();
            using var activity = slot is not null ? DecodeActivity.Begin(DecodeKind.HeifEmbedded) : null;
            using var stream = await decoder.GetThumbnailAsync().AsTask().ConfigureAwait(false);
            var thumb = await BitmapDecoder.CreateAsync(stream).AsTask().ConfigureAwait(false);
            double tw = thumb.PixelWidth, th = thumb.PixelHeight;
            if (tw <= 0 || th <= 0 || Math.Max(tw, th) < target * EmbeddedThumbnailMinCoverage) return null;
            if (Math.Abs(tw / th - decoder.PixelWidth / (double)decoder.PixelHeight) > 0.02 * (tw / th)) return null;
            var pixels = await thumb.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);
            var orientation = await ReadOrientationAsync(decoder).ConfigureAwait(false);
            return new RasterImage((int)tw, (int)th, pixels.DetachPixelData(), orientation) { Profile = profile };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // No usable embedded thumbnail: decode the image. Seen on Windows 11: ArgumentException (none stored),
            // NotImplementedException 0x80004001 (screenshots), COMException 0x88982F44 / 0xC00D3E8C.
            _logger.LogDebug(ex, "No embedded thumbnail");
            return null;
        }
    }

    private static async Task<int> ReadOrientationAsync(BitmapDecoder decoder)
    {
        try
        {
            var props = await decoder.BitmapProperties.GetPropertiesAsync([OrientationProperty]);
            if (props.TryGetValue(OrientationProperty, out var value) && value.Value is ushort o && o is >= 1 and <= 8)
            {
                return o;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Some codecs do not expose metadata queries (COMException, NotSupportedException, NotImplementedException):
            // the photo is shown as it is stored.
        }

        return 1;
    }

    /// <summary>
    /// The codecs of Windows fail with anything (COMException, NotImplementedException for some screenshots, IOException when a
    /// disk is unplugged): whatever it was is a photo that could not be decoded, with its reason.
    /// </summary>
    internal static MediaDecodeException Failure(Exception ex, FormatFamily family) => ex switch
    {
        // MF_E_TOPO_CODEC_NOT_FOUND: the HEIF container is readable but no HEVC decoder is installed (measured on a
        // Windows runner with HEIF Image Extension 1.2.65.0 and no HEVC Video Extensions).
        _ when family == FormatFamily.Heif && ex.HResult == unchecked((int)0xC00D5212) => new MediaDecodeException(HevcMissingMessage, ex).Because(UserError.PictureNoHevcDecoder),
        OutOfMemoryException => new MediaDecodeException("There is not enough memory for the picture.", ex).Because(UserError.PictureNoMemory),
        // The disk, not the picture: a missing decoder was blamed for a USB disk that had been unplugged.
        IOException or UnauthorizedAccessException => new MediaDecodeException("The file could not be read.", ex),
        _ when UserErrors.Of(ex) is { } known => new MediaDecodeException("The file could not be read.", ex).Because(known),
        _ => new MediaDecodeException(MissingCodecMessage(family), ex).Because(family is FormatFamily.Heif or FormatFamily.Avif or FormatFamily.Raw ? UserError.PictureNoDecoder : UserError.PictureDamaged),
    };

    internal const string HevcMissingMessage = "This HEIC photo uses HEVC compression and Windows has no HEVC decoder. Install \"HEVC Video Extensions\" (or \"HEVC Video Extensions from Device Manufacturer\") from Microsoft Store, together with \"HEIF Image Extensions\".";

    private static string MissingCodecMessage(FormatFamily family) => family switch
    {
        FormatFamily.Heif => "This HEIF/HEIC photo cannot be opened. Install \"HEIF Image Extensions\" from Microsoft Store.",
        FormatFamily.Avif => "This AVIF image cannot be opened. Install \"AV1 Video Extension\" from Microsoft Store.",
        FormatFamily.Raw => "This RAW file cannot be opened. Install \"Raw Image Extension\" from Microsoft Store (camera support varies).",
        _ => "Windows could not decode this image. The file may be damaged.",
    };
}
