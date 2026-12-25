using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Backup;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;

namespace PhotosWindows.App.Services;

/// <summary>What the user reads about an error, in their language. The services' own messages are in English, for the log.</summary>
internal static class ErrorText
{
    public static string For(Exception exception) => exception switch
    {
        InsufficientSpaceException { RequiredBytes: > 0 } space => Loc.Format("Error_NoSpace", SelectionActions.FormatBytes(space.RequiredBytes), SelectionActions.FormatBytes(space.AvailableBytes)),
        LibraryOpenException library => Loc.Get("LibraryError_" + library.Error),
        _ when UserErrors.Of(exception) is { } known => Loc.Get("UserError_" + known),
        _ => Unknown(exception),
    };

    /// <summary>A problem found by the check of a backup, in the user's language.</summary>
    public static string ForBackup(string problem) => BackupProblems.Split(problem) is var (name, detail) ? Loc.Format("BackupProblem_" + name, detail) : problem;

    /// <summary>The text sends the user to the log: it is written there whoever asks for the text.</summary>
    private static string Unknown(Exception exception)
    {
        App.Services.GetRequiredService<ILoggerFactory>().CreateLogger(nameof(ErrorText)).LogWarning(exception, "An error without a text of its own was shown");
        return Loc.Format("Error_Other", $"{exception.GetType().Name} 0x{exception.HResult:X8}");
    }
}
