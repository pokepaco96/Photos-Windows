using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Domain;
using SkiaSharp;

namespace PhotosWindows.Imaging;

/// <summary>
/// Rendering pipeline built on SkiaSharp (MIT). Formats Skia decodes natively are handled here
/// (JPEG, PNG, GIF first frame, BMP, WebP); other families are delegated to registered
/// <see cref="IRasterDecoder"/>s (e.g. Windows Imaging Component for HEIF/AVIF/TIFF/RAW).
/// </summary>
public sealed class SkiaImageRenderer : IImageRenderer
{
    private static readonly FormatFamily[] SkiaFamilies = [FormatFamily.Jpeg, FormatFamily.Png, FormatFamily.Gif, FormatFamily.Bmp, FormatFamily.WebP];
    private readonly IReadOnlyList<IRasterDecoder> _decoders;
    private readonly ILogger<SkiaImageRenderer> _logger;

    public SkiaImageRenderer(IEnumerable<IRasterDecoder> decoders, ILogger<SkiaImageRenderer>? logger = null)
    {
        _decoders = decoders.OrderBy(d => d.Priority).ToList();
        _logger = logger ?? NullLogger<SkiaImageRenderer>.Instance;
    }

    /// <summary>
    /// On the thread pool. Work nobody is waiting for gives way to everything else on the PC, which it may be using whole.
    /// </summary>
    private static Task<T> RunAsync<T>(Func<T> work, CancellationToken cancellationToken) => HeavyDecodeGate.CurrentPriority != DecodePriority.Background
        ? Task.Run(work, cancellationToken)
        : Task.Run(() =>
        {
            var usual = Thread.CurrentThread.Priority;
            Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
            try
            {
                return work();
            }
            finally
            {
                Thread.CurrentThread.Priority = usual;
            }
        }, cancellationToken);

    public bool CanDecode(FormatFamily family) => SkiaFamilies.Contains(family) || _decoders.Any(d => d.CanDecode(family));

    public async Task<RenderedImage> RenderAsync(string sourcePath, FormatFamily family, EditRecipe recipe, int? maxLongSide, EncodeOptions encode, CancellationToken cancellationToken)
    {
        using var decoded = await DecodeAsync(sourcePath, family, recipe, maxLongSide, cancellationToken).ConfigureAwait(false);
        return await RunAsync(() => RenderDecoded(decoded.Bitmap, decoded.Orientation, recipe, maxLongSide, encode, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public Task<RenderedImage> RenderAsync(RasterImage source, EditRecipe recipe, int? maxLongSide, EncodeOptions encode, CancellationToken cancellationToken) =>
        RunAsync(() =>
        {
            using var bitmap = ToBitmap(source);
            return RenderDecoded(bitmap, source.Orientation, recipe, maxLongSide, encode, cancellationToken);
        }, cancellationToken);

    public async Task<RasterImage> DecodeOrientedAsync(string sourcePath, FormatFamily family, int maxLongSide, CancellationToken cancellationToken)
    {
        using var decoded = await DecodeAsync(sourcePath, family, EditRecipe.Identity, maxLongSide, cancellationToken).ConfigureAwait(false);
        return await RunAsync(() => PixelsOf(decoded.Bitmap, decoded.Orientation, EditRecipe.Identity, maxLongSide), cancellationToken).ConfigureAwait(false);
    }

    public Task<RasterImage> DecodeOrientedAsync(byte[] encoded, int maxLongSide, CancellationToken cancellationToken) => RunAsync(() =>
    {
        using var stream = new MemoryStream(encoded, false);
        using var decoded = DecodeWithSkia(stream, EditRecipe.Identity, maxLongSide);
        return PixelsOf(decoded.Bitmap, decoded.Orientation, EditRecipe.Identity, maxLongSide);
    }, cancellationToken);

    public async Task<RasterImage> RenderPixelsAsync(string sourcePath, FormatFamily family, EditRecipe recipe, int? maxLongSide, CancellationToken cancellationToken)
    {
        using var decoded = await DecodeAsync(sourcePath, family, recipe, maxLongSide, cancellationToken).ConfigureAwait(false);
        return await RunAsync(() => PixelsOf(decoded.Bitmap, decoded.Orientation, recipe, maxLongSide, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    public Task<RasterImage> RenderPixelsAsync(RasterImage source, EditRecipe recipe, int? maxLongSide, CancellationToken cancellationToken) => RunAsync(() =>
    {
        using var bitmap = ToBitmap(source);
        return PixelsOf(bitmap, source.Orientation, recipe, maxLongSide, cancellationToken);
    }, cancellationToken);

    /// <summary>The finished picture, drawn straight into the array that is given back when nothing is transparent.</summary>
    private static RasterImage PixelsOf(SKBitmap source, int orientation, EditRecipe recipe, int? maxLongSide, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = recipe.Normalize();
        var geometry = new RenderGeometry(source.Width, source.Height, orientation, normalized, maxLongSide);
        return PixelsOf(source, new PixelArea(0, 0, source.Width, source.Height), geometry, normalized, cancellationToken);
    }

    private static RasterImage PixelsOf(SKBitmap source, PixelArea area, RenderGeometry geometry, EditRecipe recipe, CancellationToken cancellationToken)
    {
        var info = geometry.OutputInfo(source);
        if (info.AlphaType != SKAlphaType.Opaque)
        {
            using var output = geometry.Draw(source, area);
            if (!recipe.IsIdentity) ToneProcessor.Apply(GetPixelSpan(output), output.Width, output.Height, recipe, geometry.Placement);
            return ToRaster(output);
        }

        var pixels = GC.AllocateUninitializedArray<byte>(info.BytesSize);
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            if (source.ColorType == SKColorType.Bgra8888 && geometry.PlainPiece(area) is var (left, top))
            {
                // Most changes in the editor: straight from the photo to the picture.
                unsafe
                {
                    var first = (byte*)source.GetPixels() + (long)top * source.RowBytes + left * 4L;
                    ToneProcessor.Apply(first, source.RowBytes, (byte*)pinned.AddrOfPinnedObject(), info.Width, info.Height, recipe, geometry.Placement);
                }

                return new RasterImage(info.Width, info.Height, pixels) { IsOpaque = true };
            }

            using var view = new SKBitmap();
            if (!view.InstallPixels(info, pinned.AddrOfPinnedObject(), info.RowBytes)) throw new MediaDecodeException("There is not enough memory for the picture.").Because(UserError.PictureNoMemory);
            geometry.Draw(source, area, view);
            cancellationToken.ThrowIfCancellationRequested();
            if (!recipe.IsIdentity) ToneProcessor.Apply(pixels, info.Width, info.Height, recipe, geometry.Placement);
            return new RasterImage(info.Width, info.Height, pixels) { IsOpaque = true };
        }
        finally
        {
            pinned.Free();
        }
    }

    public async Task<RasterImage> RenderRegionAsync(string sourcePath, FormatFamily family, EditRecipe recipe, NormalizedRect region, int wholeLongSide, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (new FileInfo(sourcePath).Length > DecodeLimits.MaxStillFileBytes) throw new MediaDecodeException("The file is too large to decode safely.").Because(UserError.PictureTooLarge);
        var normalized = recipe.Normalize();
        if (SkiaFamilies.Contains(family)) return await RunAsync(() => RegionWithSkia(sourcePath, normalized, region, wholeLongSide, cancellationToken), cancellationToken).ConfigureAwait(false);
        MediaDecodeException? failure = null;
        foreach (var decoder in _decoders.Where(d => d.CanDecode(family)))
        {
            try
            {
                if (await decoder.ReadLayoutAsync(sourcePath, family, cancellationToken).ConfigureAwait(false) is not { } layout) continue;
                var geometry = new RenderGeometry(layout.Width, layout.Height, layout.Orientation, normalized, wholeLongSide, region);
                var area = geometry.SourceArea();
                var raster = await decoder.TryDecodeAreaAsync(sourcePath, family, area, cancellationToken).ConfigureAwait(false);
                if (raster is null) continue;
                return await RunAsync(() =>
                {
                    using var bitmap = ToBitmap(raster);
                    return FinishRegion(bitmap, area, geometry, normalized);
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (MediaDecodeException ex)
            {
                failure ??= ex;
                _logger.LogDebug(ex, "Decoder {Decoder} could not decode part of {File}", decoder.Name, Path.GetFileName(sourcePath));
            }
        }

        throw failure is null ? new MediaDecodeException($"No installed decoder can open this {family} file.").Because(UserError.PictureNoDecoder) : new MediaDecodeException($"No installed decoder could open this {family} file.", failure);
    }

    private static RasterImage RegionWithSkia(string path, EditRecipe recipe, NormalizedRect region, int wholeLongSide, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var codec = OpenCodec(stream);
        var geometry = new RenderGeometry(codec.Info.Width, codec.Info.Height, OriginToExif(codec.EncodedOrigin), recipe, wholeLongSide, region);
        // JPEG colour is stored at half size and smoothed with its neighbours: the first pixels of a part read on its own come out
        // up to 2 levels different. 16 more on each side (one block) are read and left out.
        var area = geometry.SourceArea().Grow(16, codec.Info.Width, codec.Info.Height);
        using var part = TryDecodeRows(codec, area);
        if (part is not null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return FinishRegion(part, area, geometry, recipe);
        }

        // Interlaced PNG, GIF, WebP…: these cannot be read by rows. They are decoded whole, for a moment.
        using var whole = DecodeWithSkia(path, EditRecipe.Identity, null);
        using var view = new SKBitmap();
        if (!whole.Bitmap.ExtractSubset(view, SKRectI.Create(area.X, area.Y, area.Width, area.Height))) throw new MediaDecodeException("The area is outside the image.");
        return FinishRegion(view, area, geometry, recipe);
    }

    /// <summary>
    /// Reads only some rows, and of them only the columns needed: the memory is that of the area, not of the photo. Null when
    /// this file cannot be read that way.
    /// </summary>
    private static SKBitmap? TryDecodeRows(SKCodec codec, PixelArea area)
    {
        var (info, decode, space) = DecodeInfoFor(codec, codec.Info.Size);
        var options = new SKCodecOptions(SKRectI.Create(area.X, 0, area.Width, info.Height));
        var left = 0;
        if (codec.StartScanlineDecode(decode.WithColorSpace(space), options) != SKCodecResult.Success)
        {
            // Not every format can skip columns.
            options = new SKCodecOptions(SKZeroInitialized.No);
            left = area.X;
            if (codec.StartScanlineDecode(decode.WithColorSpace(space), options) != SKCodecResult.Success) return null;
        }

        if (codec.ScanlineOrder != SKCodecScanlineOrder.TopDown || (area.Y > 0 && !codec.SkipScanlines(area.Y))) return null;
        var part = new SKBitmap(decode.WithSize(area.Width, area.Height));
        part.Erase(SKColors.Black); // what a truncated file does not have
        if (left == 0)
        {
            codec.GetScanlines(part.GetPixels(), area.Height, part.RowBytes);
            return part;
        }

        using var row = new SKBitmap(decode.WithSize(info.Width, 1));
        var target = GetPixelSpan(part);
        for (var y = 0; y < area.Height && codec.GetScanlines(row.GetPixels(), 1, row.RowBytes) == 1; y++)
        {
            GetPixelSpan(row).Slice(left * 4, area.Width * 4).CopyTo(target[(y * part.RowBytes)..]);
        }

        return part;
    }

    private static RasterImage FinishRegion(SKBitmap part, PixelArea area, RenderGeometry geometry, EditRecipe recipe) => PixelsOf(part, area, geometry, recipe, CancellationToken.None);

    public async Task<RenderedImage?> TryRenderEmbeddedThumbnailAsync(string sourcePath, FormatFamily family, int maxLongSide, EncodeOptions encode, CancellationToken cancellationToken)
    {
        if (SkiaFamilies.Contains(family)) return null; // Skia decodes these at a reduced scale cheaply anyway
        foreach (var decoder in _decoders.Where(d => d.CanDecode(family)))
        {
            var raster = await decoder.TryDecodeEmbeddedThumbnailAsync(sourcePath, family, maxLongSide, cancellationToken).ConfigureAwait(false);
            if (raster is not null) return await RenderAsync(raster, EditRecipe.Identity, maxLongSide, encode, cancellationToken).ConfigureAwait(false);
        }

        return null;
    }

    /// <summary>Reads only the header to obtain stored dimensions; null when the format is not handled by Skia.</summary>
    public (int Width, int Height)? ProbeSize(string sourcePath, FormatFamily family)
    {
        if (!SkiaFamilies.Contains(family)) return null;
        using var stream = File.OpenRead(sourcePath);
        using var codec = SKCodec.Create(stream);
        return codec is null ? null : (codec.Info.Width, codec.Info.Height);
    }

    private RenderedImage RenderDecoded(SKBitmap source, int orientation, EditRecipe recipe, int? maxLongSide, EncodeOptions encode, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var normalized = recipe.Normalize();
        using var output = Transform(source, orientation, normalized, maxLongSide);
        cancellationToken.ThrowIfCancellationRequested();

        if (!normalized.IsIdentity)
        {
            var span = GetPixelSpan(output);
            ToneProcessor.Apply(span, output.Width, output.Height, normalized);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Encode(output, encode);
    }

    /// <summary>
    /// Applies EXIF orientation, quarter turns, flips, straighten (with cover zoom) and crop in a single
    /// resampling pass, scaling so the longest output side is at most <paramref name="maxLongSide"/>.
    /// </summary>
    internal static SKBitmap Transform(SKBitmap source, int exifOrientation, EditRecipe recipe, int? maxLongSide) =>
        new RenderGeometry(source.Width, source.Height, exifOrientation, recipe, maxLongSide).Draw(source, new PixelArea(0, 0, source.Width, source.Height));

    /// <summary>
    /// Smallest long side the decoder must deliver so the final output keeps full quality,
    /// taking the crop into account (a tight crop needs more source pixels).
    /// </summary>
    internal static int? RequiredDecodeSize(EditRecipe recipe, int? maxLongSide)
    {
        if (maxLongSide is not { } max) return null;
        var crop = recipe.Crop.Clamp();
        var fraction = Math.Min(crop.Width, crop.Height);
        var cover = Orientation.StraightenCoverScale(recipe.StraightenDegrees, 1, 1);
        return (int)Math.Ceiling(max / Math.Max(0.01, fraction) * cover);
    }

    /// <summary>
    /// The same, exact, when the size of the photo is known. The other one has to assume the worst shape: for a wide strip
    /// (all the width, a fifth of the height) it asked for five times the pixels needed.
    /// </summary>
    internal static int? RequiredDecodeSize(EditRecipe recipe, int? maxLongSide, int exifOrientation, int width, int height)
    {
        if (maxLongSide is not { } max) return null;
        var turned = exifOrientation >= 5 ^ (recipe.QuarterTurns & 1) == 1;
        var (w, h) = turned ? (height, width) : (width, height);
        var crop = recipe.Crop.Clamp();
        var visible = Math.Max(Math.Max(1, crop.Width * w), Math.Max(1, crop.Height * h));
        return (int)Math.Ceiling(max / visible * Math.Max(w, h) * Orientation.StraightenCoverScale(recipe.StraightenDegrees, w, h));
    }

    private sealed class DecodedImage(SKBitmap bitmap, int orientation) : IDisposable
    {
        public SKBitmap Bitmap { get; } = bitmap;
        public int Orientation { get; } = orientation;
        public void Dispose() => Bitmap.Dispose();
    }

    private async Task<DecodedImage> DecodeAsync(string path, FormatFamily family, EditRecipe recipe, int? maxLongSide, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var length = new FileInfo(path).Length;
        if (length > DecodeLimits.MaxStillFileBytes)
        {
            throw new MediaDecodeException("The file is too large to decode safely.").Because(UserError.PictureTooLarge);
        }

        if (SkiaFamilies.Contains(family))
        {
            return await RunAsync(() => DecodeWithSkia(path, recipe, maxLongSide), cancellationToken).ConfigureAwait(false);
        }

        var minLongSide = RequiredDecodeSize(recipe, maxLongSide);
        MediaDecodeException? failure = null;
        foreach (var decoder in _decoders.Where(d => d.CanDecode(family)))
        {
            try
            {
                var raster = await decoder.DecodeAsync(path, family, minLongSide, cancellationToken).ConfigureAwait(false);
                return new DecodedImage(ToBitmap(raster), raster.Orientation);
            }
            catch (MediaDecodeException ex)
            {
                failure ??= ex;
                _logger.LogDebug(ex, "Decoder {Decoder} could not decode {File}", decoder.Name, Path.GetFileName(path));
            }
        }

        throw failure is null ? new MediaDecodeException($"No installed decoder can open this {family} file.").Because(UserError.PictureNoDecoder) : new MediaDecodeException($"No installed decoder could open this {family} file.", failure);
    }

    /// <summary>
    /// Smallest size the codec can decode to directly (JPEG: 1/8, 2/8 … 8/8) whose long side still covers
    /// <paramref name="target"/>. Asking for the exact ratio rounds down to a step that may be too small; the old code
    /// then fell back to a full-size decode, so a 360 px grid thumbnail of a 12 MP photo decoded all 12 MP.
    /// </summary>
    internal static SKSizeI ScaledDecodeSize(SKCodec codec, SKSizeI full, int target)
    {
        var longSide = Math.Max(full.Width, full.Height);
        if (target >= longSide) return full;
        for (var eighths = 1; eighths < 8; eighths++)
        {
            var factor = eighths / 8f;
            if (factor * longSide < target) continue;
            var size = codec.GetScaledDimensions(factor);
            if (Math.Max(size.Width, size.Height) >= target) return size;
        }

        return full;
    }

    private static SKCodec OpenCodec(Stream stream)
    {
        var codec = SKCodec.Create(stream, out var result) ?? throw new MediaDecodeException($"The image could not be read ({result}).");
        var info = codec.Info;
        if ((long)info.Width * info.Height <= DecodeLimits.MaxPixels && info.Width > 0 && info.Height > 0) return codec;
        codec.Dispose();
        throw new MediaDecodeException("The image dimensions exceed the safety limit.").Because(UserError.PictureTooLarge);
    }

    /// <summary>How to decode at <paramref name="size"/>, and the colour space to convert to while decoding (null: none).</summary>
    private static (SKImageInfo Stored, SKImageInfo Decode, SKColorSpace? Space) DecodeInfoFor(SKCodec codec, SKSizeI size)
    {
        var info = codec.Info;
        var alpha = info.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Premul;
        return (info, new SKImageInfo(size.Width, size.Height, SKColorType.Bgra8888, alpha), NeedsConversion(info.ColorSpace) ? Srgb : null);
    }

    private static DecodedImage DecodeWithSkia(string path, EditRecipe recipe, int? maxLongSide)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return DecodeWithSkia(stream, recipe, maxLongSide);
    }

    private static DecodedImage DecodeWithSkia(Stream stream, EditRecipe recipe, int? maxLongSide)
    {
        using var codec = OpenCodec(stream);
        var size = codec.Info.Size;
        var orientation = OriginToExif(codec.EncodedOrigin);
        if (RequiredDecodeSize(recipe, maxLongSide, orientation, size.Width, size.Height) is { } target && target > 0)
        {
            size = ScaledDecodeSize(codec, codec.Info.Size, target);
        }

        var (info, decodeInfo, space) = DecodeInfoFor(codec, size);
        var bitmap = new SKBitmap(decodeInfo);
        var status = codec.GetPixels(decodeInfo.WithColorSpace(space), bitmap.GetPixels());
        if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput) && size != info.Size)
        {
            // Retry at full size if scaled decoding is not supported for this codec.
            bitmap.Dispose();
            decodeInfo = decodeInfo.WithSize(info.Width, info.Height);
            bitmap = new SKBitmap(decodeInfo);
            status = codec.GetPixels(decodeInfo.WithColorSpace(space), bitmap.GetPixels());
        }

        if (status is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            bitmap.Dispose();
            throw new MediaDecodeException($"The image could not be decoded ({status}).");
        }

        // Truncated files still render the part that was read; that is preferable to failing.
        return new DecodedImage(bitmap, orientation);
    }

    private static readonly SKColorSpace Srgb = SKColorSpace.CreateSrgb();

    /// <summary>
    /// True when the file says that its numbers are not sRGB (Display P3 in most phones, Adobe RGB in cameras). Profiles that
    /// only differ from sRGB in rounding, like the one of most cameras, are taken as sRGB: converting them would change
    /// pixels by one level and cost time for nothing.
    /// </summary>
    internal static bool NeedsConversion(SKColorSpace? space)
    {
        if (space is null || space.IsSrgb) return false;
        if (!space.GetNumericalTransferFunction(out var curve)) return true;
        var (colours, srgb) = (space.ToColorSpaceXyz().Values, SKColorSpaceXyz.Srgb.Values);
        for (var i = 0; i < srgb.Length; i++) if (Math.Abs(colours[i] - srgb[i]) > 0.003f) return true;
        for (var i = 1; i < 16; i++) if (Math.Abs(curve.Transform(i / 16f) - SKColorSpaceTransferFn.Srgb.Transform(i / 16f)) > 0.003f) return true;
        return false;
    }

    private static int OriginToExif(SKEncodedOrigin origin) => origin switch
    {
        SKEncodedOrigin.TopRight => 2,
        SKEncodedOrigin.BottomRight => 3,
        SKEncodedOrigin.BottomLeft => 4,
        SKEncodedOrigin.LeftTop => 5,
        SKEncodedOrigin.RightTop => 6,
        SKEncodedOrigin.RightBottom => 7,
        SKEncodedOrigin.LeftBottom => 8,
        _ => 1,
    };

    internal static SKBitmap ToBitmap(RasterImage raster)
    {
        if ((long)raster.Width * raster.Height > DecodeLimits.MaxPixels)
        {
            throw new MediaDecodeException("The image dimensions exceed the safety limit.").Because(UserError.PictureTooLarge);
        }

        var pixels = raster.Pixels;
        if (raster.Profile is { } profile && SpaceOf(profile) is { } space && NeedsConversion(space)) pixels = ToSrgb(pixels, raster.Width, raster.Height, space);
        if (raster.IsOpaque || IsOpaque(pixels))
        {
            // Skia reads the decoded pixels where they are: copying them doubled the memory of every decoded photo.
            var info = new SKImageInfo(raster.Width, raster.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
            if (pixels.Length < info.BytesSize) throw new MediaDecodeException("The decoded image is incomplete.");
            var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
            var view = new SKBitmap();
            // From here on Skia lets the pixels go, also when it does not accept them.
            if (view.InstallPixels(info, pinned.AddrOfPinnedObject(), info.RowBytes, static (_, context) => ((GCHandle)context).Free(), pinned)) return view;
            view.Dispose();
            throw new MediaDecodeException("There is not enough memory for the picture.").Because(UserError.PictureNoMemory);
        }

        var bitmap = new SKBitmap(new SKImageInfo(raster.Width, raster.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var dest = GetPixelSpan(bitmap);
        for (var i = 0; i < pixels.Length; i += 4)
        {
            var a = pixels[i + 3];
            dest[i] = (byte)(pixels[i] * a / 255);
            dest[i + 1] = (byte)(pixels[i + 1] * a / 255);
            dest[i + 2] = (byte)(pixels[i + 2] * a / 255);
            dest[i + 3] = a;
        }

        return bitmap;
    }

    private static SKColorSpace? SpaceOf(ColorProfile profile) =>
        profile.Icc is { } icc ? SKColorSpace.CreateIcc(icc) : profile.DisplayP3 ? SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3) : null;

    private static byte[] ToSrgb(byte[] pixels, int width, int height, SKColorSpace space)
    {
        var result = new byte[pixels.Length];
        var from = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul, space);
        var source = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        var target = GCHandle.Alloc(result, GCHandleType.Pinned);
        try
        {
            using var view = new SKPixmap(from, source.AddrOfPinnedObject());
            return view.ReadPixels(from.WithColorSpace(Srgb), target.AddrOfPinnedObject(), from.RowBytes) ? result : pixels;
        }
        finally
        {
            source.Free();
            target.Free();
        }
    }

    /// <summary>True when every pixel of a BGRA buffer has alpha 255 (checked several pixels at a time).</summary>
    internal static bool IsOpaque(ReadOnlySpan<byte> bgra)
    {
        const uint Alpha = 0xFF000000;
        var pixels = MemoryMarshal.Cast<byte, uint>(bgra);
        var i = 0;
        for (; i <= pixels.Length - Vector<uint>.Count; i += Vector<uint>.Count)
        {
            if (!Vector.GreaterThanOrEqualAll(new Vector<uint>(pixels[i..]), new Vector<uint>(Alpha))) return false;
        }

        for (; i < pixels.Length; i++)
        {
            if (pixels[i] < Alpha) return false;
        }

        return true;
    }

    /// <summary>
    /// The pixels with their colours whole. SKBitmap.CopyTo gave them already multiplied by the transparency, whatever was asked:
    /// multiplied again when shown or saved, soft edges and shadows came out darker.
    /// </summary>
    internal static RasterImage ToRaster(SKBitmap bitmap)
    {
        var info = new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Unpremul, bitmap.ColorSpace);
        var pixels = GC.AllocateUninitializedArray<byte>(info.BytesSize);
        var pinned = GCHandle.Alloc(pixels, GCHandleType.Pinned);
        try
        {
            using var view = bitmap.PeekPixels();
            if (view is null || !view.ReadPixels(info, pinned.AddrOfPinnedObject(), info.RowBytes)) throw new MediaDecodeException("The pixels of the picture could not be read.");
        }
        finally
        {
            pinned.Free();
        }

        return new RasterImage(bitmap.Width, bitmap.Height, pixels);
    }

    internal static unsafe Span<byte> GetPixelSpan(SKBitmap bitmap) =>
        new((void*)bitmap.GetPixels(), bitmap.RowBytes * bitmap.Height);

    private static RenderedImage Encode(SKBitmap bitmap, EncodeOptions options)
    {
        var format = options.Format switch
        {
            OutputFormat.Png => SKEncodedImageFormat.Png,
            OutputFormat.WebP => SKEncodedImageFormat.Webp,
            _ => SKEncodedImageFormat.Jpeg,
        };

        SKBitmap toEncode = bitmap;
        SKBitmap? flattened = null;
        if (format == SKEncodedImageFormat.Jpeg && bitmap.AlphaType != SKAlphaType.Opaque)
        {
            // JPEG has no alpha: composite on white instead of letting transparent areas turn black.
            flattened = new SKBitmap(new SKImageInfo(bitmap.Width, bitmap.Height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            using var canvas = new SKCanvas(flattened);
            canvas.Clear(SKColors.White);
            canvas.DrawBitmap(bitmap, 0, 0, SKSamplingOptions.Default, null);
            toEncode = flattened;
        }

        try
        {
            using var pixels = toEncode.PeekPixels();
            using var image = SKImage.FromPixels(pixels);
            using var data = image.Encode(format, Math.Clamp(options.Quality, 1, 100))
                ?? throw new MediaDecodeException($"Encoding to {options.Format} failed.");
            return new RenderedImage(data.ToArray(), bitmap.Width, bitmap.Height, options.Format);
        }
        finally
        {
            flattened?.Dispose();
        }
    }
}
