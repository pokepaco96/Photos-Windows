namespace PhotosWindows.Application.Import;

/// <summary>
/// What the report of an import says about a file. The catalogue keeps these sentences; the app shows them in the language of
/// the user, also those of the imports of earlier versions.
/// </summary>
public static class ImportMessages
{
    public const string SidecarAlone = "Sidecar without a matching photo or video.";
    public const string PhotoNotImported = "Its photo was not imported.";
    public const string NotAvailable = "The file is no longer available (moved, deleted or the drive was disconnected).";
    public const string Empty = "The file is empty.";
    public const string Unsupported = "The file content does not match its extension or the format is not supported.";
    public const string AlreadyHere = "This file is already in the library.";
    public const string Identical = "An identical file is already in the library.";
    public const string IdenticalInTrash = "An identical file is in Recently deleted.";
    public const string AccessDenied = "Windows does not allow reading this file.";
    public const string InUse = "Another program is using this file.";

    /// <summary>The name of one of these sentences, to look up its translation; null for one that is not from here.</summary>
    public static string? NameOf(string message) => message switch
    {
        SidecarAlone => nameof(SidecarAlone),
        PhotoNotImported => nameof(PhotoNotImported),
        NotAvailable => nameof(NotAvailable),
        Empty => nameof(Empty),
        Unsupported => nameof(Unsupported),
        AlreadyHere => nameof(AlreadyHere),
        Identical => nameof(Identical),
        IdenticalInTrash => nameof(IdenticalInTrash),
        AccessDenied => nameof(AccessDenied),
        InUse => nameof(InUse),
        _ => null,
    };

    private const int SharingViolation = unchecked((int)0x80070020), LockViolation = unchecked((int)0x80070021);

    /// <summary>What is known to happen in words; the rest, as the system says it.</summary>
    public static string For(Exception error) => error switch
    {
        UnauthorizedAccessException => AccessDenied,
        FileNotFoundException or DirectoryNotFoundException => NotAvailable,
        IOException { HResult: SharingViolation or LockViolation } => InUse,
        _ => error.Message,
    };
}
