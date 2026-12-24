using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;

namespace PhotosWindows.App.Services;

/// <summary>What the user reads about an error, in their language. The services' own messages are in English, for the log.</summary>
internal static class ErrorText
{
    public static string For(Exception exception) => exception switch
    {
        InsufficientSpaceException { RequiredBytes: > 0 } space => Loc.Format("Error_NoSpace", SelectionActions.FormatBytes(space.RequiredBytes), SelectionActions.FormatBytes(space.AvailableBytes)),
        _ when DiskSpace.IsFull(exception) => Loc.Get("Error_DiskFull"),
        LibraryOpenException library => Loc.Get("LibraryError_" + library.Error),
        UnauthorizedAccessException => Loc.Get("Error_AccessDenied"),
        DirectoryNotFoundException or FileNotFoundException or DriveNotFoundException => Loc.Get("Error_NotFound"),
        IOException io => Loc.Format("Error_Io", io.Message),
        System.Data.Common.DbException => Loc.Get("Error_Catalog"),
        _ => exception.Message,
    };
}
