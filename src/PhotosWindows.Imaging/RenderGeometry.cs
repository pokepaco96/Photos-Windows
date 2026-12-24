using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using SkiaSharp;

namespace PhotosWindows.Imaging;

/// <summary>
/// Where every pixel of a rendered photo comes from: EXIF orientation, quarter turns, flips, straighten (with cover zoom),
/// crop and size as one transform. With a region, the output is only that part of the finished picture, pixel for pixel the
/// same as in the whole one.
/// </summary>
internal sealed class RenderGeometry
{
    private readonly Affine _total;
    private readonly bool _exact;
    private readonly double _effectiveScale;
    private readonly int _sourceWidth;
    private readonly int _sourceHeight;

    public RenderGeometry(int sourceWidth, int sourceHeight, int exifOrientation, EditRecipe recipe, int? maxLongSide, NormalizedRect? region = null)
    {
        (_sourceWidth, _sourceHeight) = (sourceWidth, sourceHeight);
        var (exif, uw, uh) = Orientation.FromExif(exifOrientation, sourceWidth, sourceHeight);
        var (user, ow, oh) = Orientation.FromRecipe(recipe.QuarterTurns, recipe.FlipHorizontal, recipe.FlipVertical, uw, uh);
        var toOriented = user.After(exif);

        // Straighten around the centre and zoom so no empty corners appear.
        var cover = Orientation.StraightenCoverScale(recipe.StraightenDegrees, ow, oh);
        var straighten = Affine.Translate(ow / 2.0, oh / 2.0)
            .After(Affine.Scale(cover))
            .After(Affine.RotateDegrees(recipe.StraightenDegrees, 0, 0))
            .After(Affine.Translate(-ow / 2.0, -oh / 2.0));

        var crop = recipe.Crop.Clamp();
        var cropX = crop.X * ow;
        var cropY = crop.Y * oh;
        var cropW = Math.Max(1, crop.Width * ow);
        var cropH = Math.Max(1, crop.Height * oh);

        var scale = maxLongSide is { } max && max > 0 ? Math.Min(1.0, max / Math.Max(cropW, cropH)) : 1.0;
        var wholeWidth = Math.Max(1, (int)Math.Round(cropW * scale));
        var wholeHeight = Math.Max(1, (int)Math.Round(cropH * scale));

        // Same size and no straightening: every output pixel is one source pixel (moved, turned or mirrored). Resampling
        // it anyway softened every photo exported or edited at full size, and took half of the time of an editor preview.
        _exact = scale == 1.0 && recipe.StraightenDegrees == 0;
        if (_exact)
        {
            cropX = Math.Clamp(Math.Round(cropX), 0, Math.Max(0, ow - wholeWidth));
            cropY = Math.Clamp(Math.Round(cropY), 0, Math.Max(0, oh - wholeHeight));
        }

        var part = region ?? NormalizedRect.Full;
        var x = Math.Clamp((int)Math.Floor(part.X * wholeWidth + 1e-6), 0, wholeWidth - 1);
        var y = Math.Clamp((int)Math.Floor(part.Y * wholeHeight + 1e-6), 0, wholeHeight - 1);
        Width = Math.Clamp((int)Math.Ceiling((part.X + part.Width) * wholeWidth - 1e-6) - x, 1, wholeWidth - x);
        Height = Math.Clamp((int)Math.Ceiling((part.Y + part.Height) * wholeHeight - 1e-6) - y, 1, wholeHeight - y);
        Placement = new RenderPlacement(x, y, wholeWidth, wholeHeight);

        _effectiveScale = scale * cover;
        _total = Affine.Translate(-x, -y)
            .After(Affine.Scale(scale))
            .After(Affine.Translate(-cropX, -cropY))
            .After(straighten)
            .After(toOriented);
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>Where the output is inside the finished picture (for effects that depend on it, like the vignette).</summary>
    public RenderPlacement Placement { get; }

    /// <summary>The stored pixels the output is made from, with those around it that the resampling reads.</summary>
    public PixelArea SourceArea()
    {
        var inverse = _total.Invert();
        double left = double.MaxValue, top = double.MaxValue, right = double.MinValue, bottom = double.MinValue;
        foreach (var (cx, cy) in new[] { (0, 0), (Width, 0), (0, Height), (Width, Height) })
        {
            var (sx, sy) = inverse.Map(cx, cy);
            (left, top, right, bottom) = (Math.Min(left, sx), Math.Min(top, sy), Math.Max(right, sx), Math.Max(bottom, sy));
        }

        var margin = _exact ? 0 : (int)Math.Ceiling(4 / _effectiveScale);
        var x = Math.Clamp((int)Math.Floor(left + 1e-6) - margin, 0, _sourceWidth - 1);
        var y = Math.Clamp((int)Math.Floor(top + 1e-6) - margin, 0, _sourceHeight - 1);
        return new PixelArea(x, y,
            Math.Clamp((int)Math.Ceiling(right - 1e-6) + margin - x, 1, _sourceWidth - x),
            Math.Clamp((int)Math.Ceiling(bottom - 1e-6) + margin - y, 1, _sourceHeight - y));
    }

    /// <summary>Draws the output from the stored pixels of <paramref name="area"/>.</summary>
    public SKBitmap Draw(SKBitmap source, PixelArea area)
    {
        var total = _total.After(Affine.Translate(area.X, area.Y));
        var isOpaque = source.AlphaType == SKAlphaType.Opaque;
        var output = new SKBitmap(new SKImageInfo(Width, Height, SKColorType.Bgra8888, isOpaque ? SKAlphaType.Opaque : SKAlphaType.Premul));
        using var canvas = new SKCanvas(output);
        canvas.Clear(isOpaque ? SKColors.Black : SKColors.Transparent);
        canvas.SetMatrix(new SKMatrix((float)total.M11, (float)total.M12, (float)total.Dx, (float)total.M21, (float)total.M22, (float)total.Dy, 0, 0, 1));

        var sampling = _exact
            ? new SKSamplingOptions(SKFilterMode.Nearest)
            : _effectiveScale < 0.5
            ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
            : new SKSamplingOptions(SKCubicResampler.Mitchell);
        // FromPixels, not FromBitmap: that one first copies the whole decoded photo.
        using var pixels = source.PeekPixels();
        using var image = SKImage.FromPixels(pixels);
        using var paint = new SKPaint { IsAntialias = !_exact };
        canvas.DrawImage(image, new SKRect(0, 0, source.Width, source.Height), new SKRect(0, 0, source.Width, source.Height), sampling, paint);
        canvas.Flush();
        return output;
    }
}

/// <summary>Position of some rendered pixels inside the finished picture, and the size of that picture.</summary>
public readonly record struct RenderPlacement(int X, int Y, int WholeWidth, int WholeHeight);
