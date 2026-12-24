using System.Data.Common;
using PhotosWindows.Application.Backup;

namespace PhotosWindows.Application.Common;

/// <summary>The operation does not fit on the destination disk, or the disk filled up while it was running.</summary>
public sealed class InsufficientSpaceException : IOException
{
    public InsufficientSpaceException(long requiredBytes, long availableBytes, Exception? inner = null)
        : base("There is not enough free space on the destination disk.", inner)
    {
        RequiredBytes = requiredBytes;
        AvailableBytes = availableBytes;
    }

    public InsufficientSpaceException() { }
    public InsufficientSpaceException(string message) : base(message) { }
    public InsufficientSpaceException(string message, Exception inner) : base(message, inner) { }

    /// <summary>Estimated bytes needed; 0 when the disk filled up during the work.</summary>
    public long RequiredBytes { get; }
    public long AvailableBytes { get; }
}

public static class DiskSpace
{
    /// <summary>Kept free for the catalog, its journal and the file system.</summary>
    public const long Margin = 64L * 1024 * 1024;

    /// <summary>Throws when <paramref name="bytes"/> do not fit at <paramref name="path"/>. Unknown free space never blocks.</summary>
    public static void Ensure(IVolumeInspector volumes, string path, long bytes)
    {
        ArgumentNullException.ThrowIfNull(volumes);
        if (bytes <= 0) return;
        if (volumes.FreeBytes(path) is { } free && free < bytes + Margin) throw new InsufficientSpaceException(bytes + Margin, free);
    }

    /// <summary>True for the errors Windows, Linux and SQLite raise when a disk is full, whatever they are wrapped in.</summary>
    public static bool IsFull(Exception? ex)
    {
        for (; ex is not null; ex = ex.InnerException)
        {
            if (ex is InsufficientSpaceException) return true;
            if (ex is IOException && (ex.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027) || !OperatingSystem.IsWindows() && ex.HResult == 28)) return true;
            if (ex is DbException && ex.Message.Contains("SQLite Error 13:", StringComparison.Ordinal)) return true; // SQLITE_FULL
        }

        return false;
    }

    public static long SizeOf(IEnumerable<string> files)
    {
        long total = 0;
        foreach (var file in files)
        {
            try
            {
                total += new FileInfo(file).Length;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // It will be reported when it is its turn.
            }
        }

        return total;
    }
}
