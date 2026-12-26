using System.Data.Common;
using System.Net.Http;
using System.Net.Sockets;
using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Application.Common;

/// <summary>
/// What went wrong, for the person at the PC. The message of an exception is in English and is for the log; the app shows the
/// text of one of these ("UserError_…" in its resources), in the user's language.
/// </summary>
public enum UserError
{
    BackupInsideLibrary,
    BackupInvalid,
    BackupNotVerified,
    BackupOfAnotherLibrary,
    BackupUnfinished,
    BackupNameTaken,
    ExportInsideLibrary,
    PhotoGone,
    OriginalMissing,
    OutsideLibrary,
    ImportRunning,
    CacheInsideOriginals,
    ModelDamaged,
    ModelMissing,
    PictureNoDecoder,
    PictureNoHevcDecoder,
    PictureTooLarge,
    PictureDamaged,
    PictureNoMemory,

    // What the system says, whatever was being done.
    Cancelled,
    DiskFull,
    Disconnected,
    InUse,
    AccessDenied,
    NotFound,
    NoNetwork,
    Catalog,
}

public static class UserErrors
{
    private const string Key = "PhotosWindows.UserError";

    /// <summary>
    /// The disk of a path, or the PC that shares it, no longer answers: BAD_UNIT, NOT_READY, BAD_NETPATH, NETWORK_BUSY,
    /// DEV_NOT_EXIST, UNEXP_NET_ERR, NETNAME_DELETED, BAD_NET_NAME, NO_SUCH_DEVICE, IO_DEVICE, DEVICE_NOT_CONNECTED and
    /// NETWORK_UNREACHABLE.
    /// </summary>
    private static readonly HashSet<int> Gone = [.. new[] { 20, 21, 53, 54, 55, 59, 64, 67, 433, 1117, 1167, 1231 }.Select(code => unchecked((int)0x80070000) | code)];

    /// <summary>Says what this exception is for the user: <c>throw new IOException("…").Because(UserError.OriginalMissing)</c>.</summary>
    public static T Because<T>(this T exception, UserError error)
        where T : Exception
    {
        ArgumentNullException.ThrowIfNull(exception);
        exception.Data[Key] = error;
        return exception;
    }

    /// <summary>What was said about this exception, or about the ones that caused it; otherwise what the system says of them.</summary>
    public static UserError? Of(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e.Data[Key] is UserError error) return error;
        }

        if (DiskSpace.IsFull(exception)) return UserError.DiskFull;
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (OfSystem(e) is { } error) return error;
        }

        return exception is MediaDecodeException ? UserError.PictureDamaged : null;
    }

    private static UserError? OfSystem(Exception exception) => exception switch
    {
        _ when Gone.Contains(exception.HResult) => UserError.Disconnected,
        { HResult: unchecked((int)0x80070020) or unchecked((int)0x80070021) } => UserError.InUse, // sharing and lock violations
        UnauthorizedAccessException => UserError.AccessDenied,
        FileNotFoundException or DirectoryNotFoundException or DriveNotFoundException => UserError.NotFound,
        HttpRequestException or SocketException or TaskCanceledException { InnerException: TimeoutException } => UserError.NoNetwork,
        DbException => UserError.Catalog,
        OperationCanceledException => UserError.Cancelled,
        _ => null,
    };
}
