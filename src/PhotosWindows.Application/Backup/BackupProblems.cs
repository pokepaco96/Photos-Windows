namespace PhotosWindows.Application.Backup;

/// <summary>
/// What is wrong with a backup, as its check writes it: in English, with the file at the end. The app shows it in the user's
/// language ("BackupProblem_…" in its resources).
/// </summary>
public static class BackupProblems
{
    public const string Missing = "Missing: ";
    public const string SizeDiffers = "Size differs: ";
    public const string ContentDiffers = "Content differs (SHA-256): ";
    public const string Unreadable = "Could not be read: ";
    public const string NotInManifest = "Not in the manifest: ";
    public const string UnsafePath = "Unsafe path in manifest: ";
    public const string ManifestMissing = "No backup manifest: ";
    public const string ManifestDamaged = "Backup manifest unreadable: ";
    public const string NotComplete = "The manifest says this backup is not complete.";
    public const string NoCatalog = "The catalog is not listed in the backup.";
    public const string NewerVersion = "The backup was made by a newer version of Photos Windows.";

    /// <summary>Every kind of problem with its name, the one of the resources.</summary>
    public static IReadOnlyList<(string Name, string Text)> All { get; } =
    [
        (nameof(Missing), Missing),
        (nameof(SizeDiffers), SizeDiffers),
        (nameof(ContentDiffers), ContentDiffers),
        (nameof(Unreadable), Unreadable),
        (nameof(NotInManifest), NotInManifest),
        (nameof(UnsafePath), UnsafePath),
        (nameof(ManifestMissing), ManifestMissing),
        (nameof(ManifestDamaged), ManifestDamaged),
        (nameof(NotComplete), NotComplete),
        (nameof(NoCatalog), NoCatalog),
        (nameof(NewerVersion), NewerVersion),
    ];

    /// <summary>The kind of a problem and the file it is about; null for something that is not from here.</summary>
    public static (string Name, string Detail)? Split(string problem)
    {
        ArgumentNullException.ThrowIfNull(problem);
        foreach (var (name, text) in All)
        {
            if (problem.StartsWith(text, StringComparison.Ordinal)) return (name, problem[text.Length..]);
        }

        return null;
    }
}
