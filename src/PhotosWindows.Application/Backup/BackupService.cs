using System.Globalization;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;

namespace PhotosWindows.Application.Backup;

public sealed record BackupFileEntry(string Path, long Size, string Sha256);

public sealed record BackupManifest
{
    public const string FileName = "backup.json";
    public const string FormatName = "photos-windows-backup";

    public string Format { get; init; } = FormatName;
    public int FormatVersion { get; init; } = 1;
    public DateTime CreatedUtc { get; init; }
    public string AppVersion { get; init; } = string.Empty;
    public int SchemaVersion { get; init; }
    public Guid LibraryId { get; init; }
    public string LibraryName { get; init; } = string.Empty;
    public bool IncludesManagedOriginals { get; init; }

    /// <summary>
    /// True when the copied catalog keeps People data (faces, descriptors, groups and names). Older backups have no
    /// such data and read as false.
    /// </summary>
    public bool IncludesFaceData { get; init; }
    public int AssetCount { get; init; }
    public IReadOnlyList<BackupFileEntry> Files { get; init; } = [];
}

public sealed record BackupProgress(string Stage, int Done, int Total);

public sealed record BackupVerification(bool IsValid, BackupManifest? Manifest, IReadOnlyList<string> Problems);

/// <summary>
/// Backups are folders "PhotosWindows-Backup-&lt;name&gt;-&lt;timestamp&gt;" containing catalog.db (consistent SQLite
/// snapshot), library.json, optionally originals/, and backup.json with SHA-256 checksums of every file.
/// A backup is written under a ".partial" name and renamed only after it has been verified, so an interrupted backup
/// can never look complete; the next backup to the same folder continues it. Finished backups are never deleted or overwritten.
/// </summary>
public sealed class BackupService
{
    private const string PartialSuffix = ".partial";
    /// <summary>In an unfinished backup: which library it belongs to. Removed when it is finished.</summary>
    private const string PartialMark = "unfinished.json";
    private const string FolderPrefix = "PhotosWindows-Backup-";
    /// <summary>The catalog being replaced while restoring; put back by <see cref="LibraryManager"/> if the app dies there.</summary>
    internal const string ReplacedSuffix = ".replaced";
    private readonly ILibraryContext _context;
    private readonly ICatalogStore _catalog;
    private readonly IAssetRepository _assets;
    private readonly LibraryManager _libraries;
    private readonly IClock _clock;
    private readonly ILogger<BackupService> _logger;
    private readonly IVolumeInspector _volumes;

    public BackupService(ILibraryContext context, ICatalogStore catalog, IAssetRepository assets, LibraryManager libraries, IVolumeInspector volumes, IClock clock, ILogger<BackupService> logger)
    {
        _volumes = volumes;
        _context = context;
        _catalog = catalog;
        _assets = assets;
        _libraries = libraries;
        _clock = clock;
        _logger = logger;
    }

    public static string AppVersion => typeof(BackupService).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <param name="includeFaceData">
    /// Keep People data (biometric descriptors, groups, names) in the copy. Off by default: the copy is scrubbed and
    /// the restored library asks for consent again.
    /// </param>
    public async Task<string> CreateBackupAsync(string destinationFolder, bool includeManagedOriginals, IProgress<BackupProgress>? progress, CancellationToken ct, bool includeFaceData = false)
    {
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        var destination = Path.GetFullPath(destinationFolder);
        if (includeManagedOriginals && PathSafety.IsUnder(destination, library.OriginalsPath))
        {
            throw new ArgumentException("A backup cannot be stored inside the originals folder.", nameof(destinationFolder)).Because(UserError.BackupInsideLibrary);
        }

        Task<List<string>> ListOriginalsAsync() => includeManagedOriginals && Directory.Exists(library.OriginalsPath)
            ? Task.Run(() => Directory.EnumerateFiles(library.OriginalsPath, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false })
                .Where(f => !f.EndsWith(PathSafety.PartialSuffix, StringComparison.OrdinalIgnoreCase)).ToList(), ct)
            : Task.FromResult(new List<string>());
        var originals = await ListOriginalsAsync().ConfigureAwait(false);
        Directory.CreateDirectory(destination);
        var stamp = _clock.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
        var name = Path.Combine(destination, $"{FolderPrefix}{PathSafety.SanitizeFileName(library.Name)}-{stamp}");
        var finalDir = name;
        for (var n = 2; Directory.Exists(finalDir) || Directory.Exists(finalDir + PartialSuffix) && FindUnfinished(destination, library.Id) != finalDir + PartialSuffix; n++) finalDir = $"{name}-{n}";
        var unfinished = FindUnfinished(destination, library.Id);
        var workDir = unfinished ?? finalDir + PartialSuffix;

        // Checked before writing anything. What an earlier attempt already copied is there and does not count twice.
        var needed = await Task.Run(() =>
        {
            var there = unfinished is null ? 0 : DiskSpace.SizeOf(Directory.EnumerateFiles(unfinished, "*", SearchOption.AllDirectories));
            return DiskSpace.SizeOf(originals.Append(library.DatabasePath).Append(library.DatabasePath)) - there;
        }, ct).ConfigureAwait(false);
        DiskSpace.Ensure(_volumes, destination, needed);
        Directory.CreateDirectory(workDir);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(workDir, PartialMark), JsonSerializer.Serialize(new { LibraryId = library.Id }), ct).ConfigureAwait(false);
            // The catalog is always taken again: only the originals of an earlier attempt are reused.
            progress?.Report(new BackupProgress("catalog", 0, 1));
            var catalog = Path.Combine(workDir, LibraryManager.DatabaseFileName);
            foreach (var old in new[] { catalog, catalog + "-wal", catalog + "-shm", catalog + "-journal", Path.Combine(workDir, BackupManifest.FileName) }) File.Delete(old);
            await _catalog.BackupToAsync(catalog, ct).ConfigureAwait(false);
            if (!includeFaceData)
            {
                await _catalog.RemoveFaceDataAsync(catalog, ct).ConfigureAwait(false);
            }

            File.Copy(Path.Combine(library.RootPath, LibraryManifest.FileName), Path.Combine(workDir, LibraryManifest.FileName), overwrite: true);

            // Listed again now that the catalog is copied: a phone may be adding photos meanwhile, and those already in the
            // catalog of the backup have to come with it. The verification only knows what is in the manifest.
            originals = await ListOriginalsAsync().ConfigureAwait(false);

            // Checksums of the originals as they were read from the library. They used to be computed from the copies, so a
            // copy damaged on its way to the backup drive got a matching checksum and passed the verification; and every
            // original was read once more than needed.
            var copied = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < originals.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new BackupProgress("originals", i, originals.Count));
                var target = Path.Combine(workDir, Path.GetRelativePath(library.RootPath, originals[i]));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                copied[target] = await CopyOrKeepAsync(originals[i], target, ct).ConfigureAwait(false);
            }

            RemoveStrays(workDir, copied);
            progress?.Report(new BackupProgress("checksums", 0, 1));
            var entries = new List<BackupFileEntry>();
            foreach (var file in Directory.EnumerateFiles(workDir, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != PartialMark).Order(StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                var sha = copied.TryGetValue(file, out var read) ? read : await FileHashing.Sha256Async(file, ct).ConfigureAwait(false);
                entries.Add(new BackupFileEntry(Path.GetRelativePath(workDir, file).Replace('\\', '/'), new FileInfo(file).Length, sha));
            }

            var stats = await _assets.GetStatisticsAsync(ct).ConfigureAwait(false);
            var manifest = new BackupManifest
            {
                CreatedUtc = _clock.UtcNow,
                AppVersion = AppVersion,
                SchemaVersion = await _catalog.GetSchemaVersionAsync(catalog, ct).ConfigureAwait(false),
                LibraryId = library.Id,
                LibraryName = library.Name,
                IncludesManagedOriginals = includeManagedOriginals,
                IncludesFaceData = includeFaceData,
                AssetCount = stats.PhotoCount + stats.VideoCount,
                Files = entries,
            };
            await File.WriteAllTextAsync(Path.Combine(workDir, BackupManifest.FileName), JsonSerializer.Serialize(manifest, LibraryManager.JsonOptions), ct).ConfigureAwait(false);

            var verification = await VerifyAsync(workDir, progress, ct).ConfigureAwait(false);
            if (!verification.IsValid)
            {
                throw new IOException("The backup could not be verified: " + string.Join("; ", verification.Problems.Take(3))).Because(UserError.BackupNotVerified);
            }

            // The name first: without its mark, a folder that could not be renamed would never be continued.
            Directory.Move(workDir, finalDir);
            DeleteQuietly(Path.Combine(finalDir, PartialMark));
            _logger.LogInformation("Backup created ({Files} files)", entries.Count);
            return finalDir;
        }
        catch (Exception ex)
        {
            // The ".partial" name says it is not a backup. Originals already copied are kept for the next attempt.
            _logger.LogWarning(ex, "The backup stopped before it was finished; the next one continues it");
            if (DiskSpace.IsFull(ex) && ex is not InsufficientSpaceException) throw new InsufficientSpaceException(0, _volumes.FreeBytes(destination) ?? 0, ex);
            throw;
        }
    }

    /// <summary>
    /// Copies an original, or keeps the copy of an earlier attempt when its content is identical. Both files are read again
    /// for that: the size or the date alone prove nothing. Returns the SHA-256 of the original.
    /// </summary>
    private static async Task<string> CopyOrKeepAsync(string source, string target, CancellationToken ct)
    {
        if (File.Exists(target))
        {
            if (new FileInfo(target).Length == new FileInfo(source).Length)
            {
                var hashes = await Task.WhenAll(FileHashing.Sha256Async(source, ct), FileHashing.Sha256Async(target, ct)).ConfigureAwait(false);
                if (hashes[0] == hashes[1]) return hashes[0];
            }

            File.Delete(target);
        }

        return await FileHashing.CopyWithHashAsync(source, target, ct).ConfigureAwait(false);
    }

    /// <summary>What is left over once the work is done must not turn it into a failure.</summary>
    private void DeleteQuietly(string file)
    {
        try
        {
            File.Delete(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation(ex, "A file that is no longer needed could not be deleted");
        }
    }

    /// <summary>Files of an earlier attempt that are no longer in the library. Only inside our own unfinished folder.</summary>
    private static void RemoveStrays(string workDir, Dictionary<string, string> copied)
    {
        var folder = Path.Combine(workDir, LibraryManager.OriginalsFolder);
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Where(f => !copied.ContainsKey(f)).ToList()) File.Delete(file);
    }

    /// <summary>The most recent unfinished backup of this library in <paramref name="destination"/>, if there is one.</summary>
    private static string? FindUnfinished(string destination, Guid libraryId)
    {
        foreach (var folder in Directory.EnumerateDirectories(destination, FolderPrefix + "*" + PartialSuffix).OrderDescending(StringComparer.Ordinal))
        {
            try
            {
                var mark = Path.Combine(folder, PartialMark);
                if (!File.Exists(mark)) continue;
                using var json = JsonDocument.Parse(File.ReadAllText(mark));
                if (json.RootElement.TryGetProperty("LibraryId", out var id) && id.TryGetGuid(out var found) && found == libraryId) return folder;
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                // Not one of ours, or unreadable: it is left alone and a new one is started.
            }
        }

        return null;
    }

    public Task<BackupVerification> VerifyAsync(string backupFolder, CancellationToken ct) => VerifyAsync(backupFolder, null, ct);

    /// <summary>Re-reads every file of a backup and compares it with its checksum.</summary>
    public async Task<BackupVerification> VerifyAsync(string backupFolder, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        var problems = new List<string>();
        var manifestPath = Path.Combine(backupFolder, BackupManifest.FileName);
        if (!File.Exists(manifestPath))
        {
            return new BackupVerification(false, null, [BackupProblems.ManifestMissing + BackupManifest.FileName]);
        }

        BackupManifest? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<BackupManifest>(await File.ReadAllTextAsync(manifestPath, ct).ConfigureAwait(false), LibraryManager.JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "The manifest of a backup could not be read");
            return new BackupVerification(false, null, [BackupProblems.ManifestDamaged + BackupManifest.FileName]);
        }

        if (manifest is null || manifest.Format != BackupManifest.FormatName)
        {
            return new BackupVerification(false, null, [BackupProblems.ManifestDamaged + BackupManifest.FileName]);
        }

        if (manifest.Files.All(f => f.Path != LibraryManager.DatabaseFileName)) problems.Add(BackupProblems.NoCatalog);
        var done = 0;
        foreach (var entry in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new BackupProgress("verify", done++, manifest.Files.Count));
            var full = Path.GetFullPath(Path.Combine(backupFolder, entry.Path));
            if (!PathSafety.IsUnder(full, backupFolder))
            {
                problems.Add(BackupProblems.UnsafePath + entry.Path);
                continue;
            }

            if (!File.Exists(full))
            {
                problems.Add(BackupProblems.Missing + entry.Path);
                continue;
            }

            try
            {
                if (new FileInfo(full).Length != entry.Size) problems.Add(BackupProblems.SizeDiffers + entry.Path);
                else if (!string.Equals(await FileHashing.Sha256Async(full, ct).ConfigureAwait(false), entry.Sha256, StringComparison.OrdinalIgnoreCase)) problems.Add(BackupProblems.ContentDiffers + entry.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "A file of the backup could not be read");
                problems.Add(BackupProblems.Unreadable + entry.Path);
            }
        }

        progress?.Report(new BackupProgress("verify", done, manifest.Files.Count));
        if (manifest.SchemaVersion > _catalog.CurrentSchemaVersion)
        {
            problems.Add(BackupProblems.NewerVersion);
        }

        return new BackupVerification(problems.Count == 0, manifest, problems);
    }

    /// <summary>
    /// Restores a verified backup as a NEW library in <paramref name="targetParentFolder"/> and opens it.
    /// The current library is not modified. Referenced originals keep their recorded paths.
    /// </summary>
    public Task<LibraryInfo> RestoreAsNewLibraryAsync(string backupFolder, string targetParentFolder, CancellationToken ct) =>
        RestoreAsNewLibraryAsync(backupFolder, targetParentFolder, null, ct);

    /// <inheritdoc cref="RestoreAsNewLibraryAsync(string, string, CancellationToken)"/>
    public async Task<LibraryInfo> RestoreAsNewLibraryAsync(string backupFolder, string targetParentFolder, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        var verification = await VerifyAsync(backupFolder, progress, ct).ConfigureAwait(false);
        if (!verification.IsValid) throw new InvalidOperationException("The backup is not valid: " + string.Join("; ", verification.Problems.Take(3))).Because(UserError.BackupInvalid);
        var manifest = verification.Manifest!;

        var name = PathSafety.SanitizeFileName(manifest.LibraryName + " (restored)");
        var root = Path.Combine(targetParentFolder, name + LibraryManager.LibraryExtension);
        for (var i = 2; Directory.Exists(root) || !IsFree(root + PartialSuffix); i++) root = Path.Combine(targetParentFolder, $"{name} {i}{LibraryManager.LibraryExtension}");
        var work = root + PartialSuffix;
        DiskSpace.Ensure(_volumes, targetParentFolder, manifest.Files.Sum(f => f.Size));
        Directory.CreateDirectory(work);
        // Says that the folder is of a restore, and that it goes on: Windows closes it if the app ends.
        var mark = new FileStream(Path.Combine(work, RestoreMark), FileMode.Create, FileAccess.Write, FileShare.None);
        try
        {
            var done = 0;
            foreach (var entry in manifest.Files)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(new BackupProgress("restore", done++, manifest.Files.Count));
                var target = Path.GetFullPath(Path.Combine(work, entry.Path));
                if (!PathSafety.IsUnder(target, work)) throw new InvalidOperationException("Invalid path in backup manifest.").Because(UserError.BackupInvalid);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var hash = await FileHashing.CopyWithHashAsync(Path.Combine(backupFolder, entry.Path), target, ct).ConfigureAwait(false);
                if (!string.Equals(hash, entry.Sha256, StringComparison.OrdinalIgnoreCase)) throw new IOException($"Checksum mismatch while restoring {entry.Path}.").Because(UserError.BackupInvalid);
            }

            var libraryManifest = await LibraryManager.ReadManifestAsync(work, ct).ConfigureAwait(false);
            await LibraryManager.WriteManifestAsync(work, libraryManifest with { Name = libraryManifest.Name + " (restored)", Id = Guid.NewGuid(), CachePath = null }, ct).ConfigureAwait(false);
            await mark.DisposeAsync().ConfigureAwait(false);
            File.Delete(mark.Name);
            Directory.Move(work, root);
        }
        catch
        {
            await mark.DisposeAsync().ConfigureAwait(false);
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            throw;
        }

        return await _libraries.OpenAsync(root, ct).ConfigureAwait(false);
    }

    private const string RestoreMark = "restoring.tmp";

    /// <summary>
    /// Whether a restore can work in this folder. What an interrupted one left (the power went off) is deleted: those are only
    /// copies of the backup, and they take as much as the library. Anything else is left alone.
    /// </summary>
    private bool IsFree(string work)
    {
        if (!Directory.Exists(work)) return true;
        var mark = Path.Combine(work, RestoreMark);
        if (!File.Exists(mark)) return false;
        try
        {
            File.Delete(mark); // fails while another restore is working there
            Directory.Delete(work, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation(ex, "The folder of another restore is in use");
            return false;
        }
    }

    /// <summary>
    /// Replaces the catalog of the open library with the backup's catalog. The current catalog is first saved to
    /// backups/replaced-&lt;timestamp&gt;.db so the operation can be undone. Originals are not touched.
    /// </summary>
    public Task<LibraryInfo> RestoreCatalogInPlaceAsync(string backupFolder, CancellationToken ct) => RestoreCatalogInPlaceAsync(backupFolder, null, ct);

    /// <inheritdoc cref="RestoreCatalogInPlaceAsync(string, CancellationToken)"/>
    public async Task<LibraryInfo> RestoreCatalogInPlaceAsync(string backupFolder, IProgress<BackupProgress>? progress, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var verification = await VerifyAsync(backupFolder, progress, ct).ConfigureAwait(false);
        if (!verification.IsValid) throw new InvalidOperationException("The backup is not valid: " + string.Join("; ", verification.Problems.Take(3))).Because(UserError.BackupInvalid);
        if (verification.Manifest!.LibraryId != library.Id)
        {
            throw new InvalidOperationException("This backup belongs to a different library. Restore it as a new library instead.").Because(UserError.BackupOfAnotherLibrary);
        }

        // Unique: restoring twice within the same second failed because the name was taken.
        var safety = PathSafety.UniquePath(library.BackupsPath, $"replaced-{_clock.UtcNow:yyyyMMdd-HHmmss}.db");
        await _catalog.BackupToAsync(safety, ct).ConfigureAwait(false);
        var root = library.RootPath;
        var db = Path.Combine(root, LibraryManager.DatabaseFileName);
        var incoming = db + ".restore";
        // Copied while the library is still open, so a full or disconnected disk is noticed before anything changes.
        File.Delete(incoming); // left by an attempt that was interrupted
        await FileHashing.CopyWithHashAsync(Path.Combine(backupFolder, LibraryManager.DatabaseFileName), incoming, ct).ConfigureAwait(false);

        _libraries.CloseToReplaceCatalog();
        try
        {
            await ReplaceCatalogAsync(incoming, db).ConfigureAwait(false);
        }
        catch
        {
            // Whatever happened, the user gets the library back as it was.
            await _libraries.OpenAsync(root, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        // It is already restored: cancelling now would only leave the window without a library.
        return await _libraries.OpenAsync(root, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// The background thumbnail pass may still be finishing a query when the library closes: Windows does not replace a
    /// file that is open, so wait for it for a few seconds. The write-ahead log goes only once the catalog is replaced:
    /// deleting it first would lose the latest changes if the replacement then failed.
    /// </summary>
    private async Task ReplaceCatalogAsync(string incoming, string db)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                _catalog.ReleaseConnections();
                var old = db + ReplacedSuffix;
                File.Delete(old);
                File.Move(db, old);
                try
                {
                    foreach (var sidecar in new[] { "-wal", "-shm" }.Where(s => File.Exists(db + s))) File.Move(db + sidecar, old + sidecar, overwrite: true);
                    File.Move(incoming, db);
                }
                catch
                {
                    File.Move(old, db, overwrite: true);
                    foreach (var sidecar in new[] { "-wal", "-shm" }.Where(s => File.Exists(old + s))) File.Move(old + sidecar, db + sidecar, overwrite: true);
                    throw;
                }

                // Out of the attempts: with the new catalog in place, one of these in use is not a restore that failed.
                foreach (var leftover in new[] { old, old + "-wal", old + "-shm" }) DeleteQuietly(leftover);
                return;
            }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Catalog still in use; attempt {Attempt}", attempt);
                await Task.Delay(150).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Lists complete backups found in a folder (newest first).</summary>
    public static IReadOnlyList<string> FindBackups(string folder) =>
        Directory.Exists(folder)
            ? Directory.EnumerateDirectories(folder, FolderPrefix + "*")
                .Where(d => !d.EndsWith(PartialSuffix, StringComparison.Ordinal) && File.Exists(Path.Combine(d, BackupManifest.FileName)))
                .OrderByDescending(d => d, StringComparer.Ordinal)
                .ToList()
            : [];
}
