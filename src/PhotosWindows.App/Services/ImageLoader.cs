using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace PhotosWindows.App.Services;

/// <summary>Creates bitmaps for the UI. File reads happen off the UI thread; BitmapImage creation happens on it.</summary>
public sealed class ImageLoader(UiThread ui)
{
    public async Task<BitmapImage?> FromFileAsync(string path, int decodePixelWidth, CancellationToken ct)
    {
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        if (ct.IsCancellationRequested) return null;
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
    /// Finds and reads a file on the thread pool, ready for <see cref="DecodeAsync"/>. The path is found there too: on a
    /// slow or sleeping disk even asking whether the file exists stops the UI. The stream is null when there is no file.
    /// </summary>
    public static Task<(string? Path, IRandomAccessStream? Stream)> ReadAsync(Func<string?> find, CancellationToken ct) => Task.Run<(string?, IRandomAccessStream?)>(async () =>
    {
        var path = find();
        if (path is null) return (null, null);
        ct.ThrowIfCancellationRequested();
        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (path, null);
        }

        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer()).AsTask().ConfigureAwait(false);
        stream.Seek(0);
        return (path, stream);
    }, ct);

    /// <summary>Must be called on the UI thread. The decode itself runs on XAML's own threads.</summary>
    public static async Task<BitmapImage> DecodeAsync(IRandomAccessStream stream, int decodePixelWidth)
    {
        var bitmap = new BitmapImage();
        if (decodePixelWidth > 0) bitmap.DecodePixelWidth = decodePixelWidth;
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Made again another time.
        }
    }
}
