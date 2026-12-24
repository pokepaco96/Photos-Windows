using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Thumbnails;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace PhotosWindows.App.Services;

/// <summary>Creates bitmaps for the UI. File reads happen off the UI thread; BitmapImage creation happens on it.</summary>
public sealed class ImageLoader(UiThread ui)
{
    public Task<BitmapImage?> FromFileAsync(string path, int decodePixelWidth, CancellationToken ct) => FromCacheAsync(new CachedPicture { Path = path }, decodePixelWidth, ct);

    /// <summary>Null when the picture is no longer there.</summary>
    public async Task<BitmapImage?> FromCacheAsync(CachedPicture picture, int decodePixelWidth, CancellationToken ct)
    {
        var bytes = await picture.ReadAsync(ct).ConfigureAwait(false);
        if (bytes is null || ct.IsCancellationRequested) return null;
        BitmapImage? result = null;
        await ui.RunAsync(async () => result = await FromBytesAsync(bytes, decodePixelWidth));
        return result;
    }

    /// <summary>Must be called on the UI thread.</summary>
    public static async Task<BitmapImage> FromBytesAsync(byte[] bytes, int decodePixelWidth)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        return await DecodeAsync(stream, decodePixelWidth);
    }

    /// <summary>
    /// Finds and reads a thumbnail on the thread pool, ready for <see cref="DecodeAsync"/>. It is found there too: on a slow
    /// or sleeping disk even asking whether it exists stops the UI. The stream is null when there is none.
    /// </summary>
    public static Task<(CachedPicture? Picture, IRandomAccessStream? Stream)> ReadAsync(Func<CachedPicture?> find, CancellationToken ct) => Task.Run<(CachedPicture?, IRandomAccessStream?)>(async () =>
    {
        var picture = find();
        if (picture is null || await picture.ReadAsync(ct).ConfigureAwait(false) is not { } bytes) return (picture, null);
        ct.ThrowIfCancellationRequested();
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer()).AsTask().ConfigureAwait(false);
        stream.Seek(0);
        return (picture, stream);
    }, ct);

    /// <summary>Must be called on the UI thread. The decode itself runs on XAML's own threads.</summary>
    public static async Task<BitmapImage> DecodeAsync(IRandomAccessStream stream, int decodePixelWidth)
    {
        var bitmap = new BitmapImage();
        if (decodePixelWidth > 0) bitmap.DecodePixelWidth = decodePixelWidth;
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    /// <summary>
    /// Shows decoded pixels as they are, without encoding and decoding them again. Call it on the UI thread; the copy is
    /// made on the thread pool. The source keeps its own copy of the pixels until it is disposed.
    /// </summary>
    public static async Task<SoftwareBitmapSource> FromPixelsAsync(RasterImage image)
    {
        using var bitmap = await Task.Run(() =>
        {
            // Without transparency both ways of storing it are the same bytes.
            if (image.IsOpaque) return SoftwareBitmap.CreateCopyFromBuffer(image.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8, image.Width, image.Height, BitmapAlphaMode.Premultiplied);
            var straight = SoftwareBitmap.CreateCopyFromBuffer(image.Pixels.AsBuffer(), BitmapPixelFormat.Bgra8, image.Width, image.Height, BitmapAlphaMode.Straight);
            try
            {
                return SoftwareBitmap.Convert(straight, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            }
            finally
            {
                straight.Dispose();
            }
        });
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        return source;
    }

    /// <summary>
    /// The same for a picture that changes many times a second (the editor): the pixels go into the bitmap that is already on
    /// screen when it has the same size, so nothing is created for each change. Call it on the UI thread.
    /// </summary>
    public static async Task<ImageSource> UpdateAsync(ImageSource? shown, RasterImage image)
    {
        if (!image.IsOpaque) return await FromPixelsAsync(image);
        var bitmap = shown is WriteableBitmap same && (same.PixelWidth, same.PixelHeight) == (image.Width, image.Height) ? same : new WriteableBitmap(image.Width, image.Height);
        image.Pixels.CopyTo(bitmap.PixelBuffer);
        bitmap.Invalidate();
        return bitmap;
    }
}
