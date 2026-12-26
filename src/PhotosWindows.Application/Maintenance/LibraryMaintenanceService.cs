using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Import;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Maintenance;

public sealed record VerificationReport(
    IReadOnlyList<string> CatalogProblems,
    IReadOnlyList<AssetFile> MissingFiles,
    IReadOnlyList<AssetFile> ReappearedFiles,
    IReadOnlyList<AssetFile> ChangedFiles,
    IReadOnlyList<string> OrphanManagedFiles,
    IReadOnlyList<string> PartialFiles,
    int CheckedFiles,
    TimeSpan Duration)
{
    /// <summary>Their content could not be compared: another program has them open, or Windows does not allow reading them.</summary>
    public IReadOnlyList<AssetFile> UnreadableFiles { get; init; } = [];

    public bool IsHealthy => UnreadableFiles.Count == 0 && CatalogProblems.Count == 0 && MissingFiles.Count == 0 && ChangedFiles.Count == 0 && OrphanManagedFiles.Count == 0 && PartialFiles.Count == 0;
}

public sealed record VerificationProgress(int Done, int Total);

/// <summary>While looking for moved files: files looked at, missing files checked, how many there are and how many were found.</summary>
public sealed record RelinkProgress(int Examined, int Checked, int Total, int Relinked);

/// <summary>
/// Verification, reconciliation and repair. File-system watchers can miss events (sleep, network drives,
/// offline edits), so this pass is the source of truth and can be run on demand or periodically.
/// </summary>
public sealed class LibraryMaintenanceService
{
    private readonly ILibraryContext _context;
    private readonly ICatalogStore _catalog;
    private readonly IAssetRepository _assets;
    private readonly ImportService _import;
    private readonly IClock _clock;
    private readonly ILogger<LibraryMaintenanceService> _logger;
    private readonly IMetadataReader _metadata;
    private readonly IImageRenderer _renderer;
    private readonly ThumbnailService _thumbnails;

    public LibraryMaintenanceService(ILibraryContext context, ICatalogStore catalog, IAssetRepository assets, ImportService import, IMetadataReader metadata, IImageRenderer renderer,
        ThumbnailService thumbnails, IClock clock, ILogger<LibraryMaintenanceService> logger)
    {
        _metadata = metadata;
        _renderer = renderer;
        _thumbnails = thumbnails;
        _context = context;
        _catalog = catalog;
        _assets = assets;
        _import = import;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>
    /// Checks catalog integrity and every file. Availability flags are updated (missing/reappeared) so the UI can show
    /// "file not available"; nothing is deleted. Content hashing is optional because it reads every byte.
    /// </summary>
    public async Task<VerificationReport> VerifyAsync(bool verifyContentHashes, IProgress<VerificationProgress>? progress, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        var problems = await _catalog.CheckIntegrityAsync(ct).ConfigureAwait(false);
        var files = await _assets.GetAllFilesAsync(ct).ConfigureAwait(false);
        var missing = new List<AssetFile>();
        var reappeared = new List<AssetFile>();
        var changed = new List<AssetFile>();
        var unreadable = new List<AssetFile>();
        var managedKnown = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // Written together at the end: with a drive disconnected there are thousands, and one transaction each took half a
        // minute for 50,000 photos.
        var nowMissing = new List<long>();
        for (var i = 0; i < files.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (i % 50 == 0) progress?.Report(new VerificationProgress(i, files.Count));
            var file = files[i];
            var path = library.Resolve(file);
            if (file.StorageMode == StorageMode.Managed) managedKnown.Add(Path.GetFullPath(path));
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                missing.Add(file);
                if (file.IsAvailable) nowMissing.Add(file.Id);
                continue;
            }

            if (!file.IsAvailable)
            {
                reappeared.Add(file);
            }

            try
            {
                if (info.Length != file.SizeBytes
                    || verifyContentHashes && !string.Equals(await FileHashing.Sha256Async(path, ct).ConfigureAwait(false), file.Sha256, StringComparison.OrdinalIgnoreCase)) changed.Add(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // One file in use ended the whole check, after an hour of reading.
                _logger.LogWarning(ex, "An original could not be read to compare it");
                unreadable.Add(file);
            }
        }

        await _assets.UpdateFileAvailabilityAsync(nowMissing, false, _clock.UtcNow, ct).ConfigureAwait(false);
        await _assets.UpdateFileAvailabilityAsync(reappeared.Select(f => f.Id).ToList(), true, _clock.UtcNow, ct).ConfigureAwait(false);
        progress?.Report(new VerificationProgress(files.Count, files.Count));

        var orphans = new List<string>();
        var partials = new List<string>();
        if (Directory.Exists(library.OriginalsPath))
        {
            foreach (var f in Directory.EnumerateFiles(library.OriginalsPath, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                ct.ThrowIfCancellationRequested();
                if (f.EndsWith(PathSafety.PartialSuffix, StringComparison.OrdinalIgnoreCase)) partials.Add(f);
                else if (!managedKnown.Contains(Path.GetFullPath(f)) && MediaFormats.IsCandidate(f)) orphans.Add(f);
            }
        }

        var report = new VerificationReport(problems, missing, reappeared, changed, orphans, partials, files.Count, DateTime.UtcNow - started) { UnreadableFiles = unreadable };
        _logger.LogInformation("Verification: {Checked} files, {Missing} missing, {Changed} changed, {Orphans} orphan copies, {Partials} partial copies, {Problems} catalog problems",
            files.Count, missing.Count, changed.Count, orphans.Count, partials.Count, problems.Count);
        return report;
    }

    /// <summary>Deletes leftover *.pwpartial files (incomplete copies from interrupted imports) inside originals.</summary>
    public int CleanPartialFiles(VerificationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var library = _context.RequireCurrent();
        var removed = 0;
        foreach (var f in report.PartialFiles.Where(f => PathSafety.IsUnder(f, library.OriginalsPath) && f.EndsWith(PathSafety.PartialSuffix, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                File.Delete(f);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogInformation(ex, "An unfinished copy stays: it is in use");
            }
        }

        return removed;
    }

    /// <summary>Re-catalogues managed copies that exist on disk but not in the catalog (e.g. a crash between copy and commit).</summary>
    public Task<ImportResult> AdoptOrphansAsync(VerificationReport report, IProgress<ImportProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(report);
        return _import.ImportAsync(new ImportRequest(report.OrphanManagedFiles, ImportMode.AddInPlace, ImportDuplicates: false, Recursive: false), progress, ct);
    }

    /// <summary>
    /// Looks for missing referenced files inside <paramref name="searchFolder"/> (e.g. after the user moved a folder
    /// or the drive letter changed). A candidate must have the same name and size, and the same SHA-256, to be relinked.
    /// </summary>
    public Task<int> RelinkMissingAsync(IReadOnlyList<AssetFile> missing, string searchFolder, CancellationToken ct) => RelinkMissingAsync(missing, searchFolder, null, ct);

    /// <inheritdoc cref="RelinkMissingAsync(IReadOnlyList{AssetFile}, string, CancellationToken)"/>
    /// <remarks>Reading a whole drive takes minutes: never on the caller's thread (the window froze), and it can be cancelled.</remarks>
    public Task<int> RelinkMissingAsync(IReadOnlyList<AssetFile> missing, string searchFolder, IProgress<RelinkProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(missing);
        return Task.Run(() => RelinkCoreAsync(missing, searchFolder, progress, ct), ct);
    }

    private async Task<int> RelinkCoreAsync(IReadOnlyList<AssetFile> missing, string searchFolder, IProgress<RelinkProgress>? progress, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        var wanted = missing.Where(f => f.StorageMode == StorageMode.Referenced).ToList();
        var byName = wanted.Select(f => Path.GetFileName(f.StoredPath)).Distinct(StringComparer.OrdinalIgnoreCase).ToDictionary(n => n, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        var examined = 0;
        var throttle = new ProgressThrottle(TimeSpan.FromMilliseconds(200));
        foreach (var path in Directory.EnumerateFiles(searchFolder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System }))
        {
            ct.ThrowIfCancellationRequested();
            examined++;
            if (progress is not null && throttle.ShouldReport()) progress.Report(new RelinkProgress(examined, 0, wanted.Count, 0));
            // Those of the library belong to photos that are already in it: a photo left where it was cannot share their file.
            if (PathSafety.IsUnder(path, library.OriginalsPath)) continue;
            if (byName.TryGetValue(Path.GetFileName(path), out var same)) same.Add(path);
        }

        var relinked = 0;
        var done = 0;
        foreach (var file in wanted)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new RelinkProgress(examined, done++, wanted.Count, relinked));
            if (!byName.TryGetValue(Path.GetFileName(file.StoredPath), out var candidates)) continue;
            foreach (var candidate in candidates.Where(c => new FileInfo(c).Length == file.SizeBytes))
            {
                if (!string.Equals(await FileHashing.Sha256Async(candidate, ct).ConfigureAwait(false), file.Sha256, StringComparison.OrdinalIgnoreCase)) continue;
                if (await _assets.FindFileByStoredPathAsync(candidate, ct).ConfigureAwait(false) is not null) continue;
                var info = new FileInfo(candidate);
                await _assets.UpdateFileLocationAsync(file.Id, candidate, info.Length, info.LastWriteTimeUtc, ct).ConfigureAwait(false);
                relinked++;
                break;
            }
        }

        progress?.Report(new RelinkProgress(examined, wanted.Count, wanted.Count, relinked));
        return relinked;
    }

    /// <summary>
    /// Reads again the originals that changed outside the app (another program saved over them): size, content hash and what
    /// the camera wrote; the thumbnail is made again. The files are only read. Returns how many were brought up to date.
    /// </summary>
    public async Task<int> RefreshChangedAsync(IReadOnlyList<AssetFile> changed, IProgress<VerificationProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(changed);
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        var refreshed = 0;
        for (var i = 0; i < changed.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new VerificationProgress(i, changed.Count));
            var file = changed[i];
            var path = library.Resolve(file);
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || await _assets.GetAsync(file.AssetId, ct).ConfigureAwait(false) is not { } asset) continue;
                file.SizeBytes = info.Length;
                file.FileModifiedUtc = info.LastWriteTimeUtc;
                file.Sha256 = await FileHashing.Sha256Async(path, ct).ConfigureAwait(false);
                if (file.Role == FileRole.Original)
                {
                    var family = MediaFormats.FromExtension(path)?.Family ?? FormatFamily.Unknown;
                    var metadata = _metadata.Read(path, family);
                    var (width, height) = metadata is { Width: { } w, Height: { } h } ? (w, h) : _renderer.ProbeSize(path, family) ?? (asset.PixelWidth, asset.PixelHeight);
                    asset.PixelWidth = width;
                    asset.PixelHeight = height;
                    asset.Orientation = metadata.Orientation;
                    asset.Duration = metadata.Duration ?? asset.Duration;
                    asset.Camera = metadata.Camera;
                    asset.Location = metadata.Location;
                    asset.CaptureDate = metadata.CaptureDate ?? DateParsing.Fallback(info.Name, info.LastWriteTimeUtc, _clock.LocalZone);
                }

                await _assets.RefreshOriginalAsync(file, asset, ct).ConfigureAwait(false);
                if (file.Role == FileRole.Original) await _thumbnails.DeleteForAsync([asset.Uid]).ConfigureAwait(false);
                refreshed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MediaDecodeException)
            {
                _logger.LogWarning(ex, "An original that changed could not be read again");
            }
        }

        progress?.Report(new VerificationProgress(changed.Count, changed.Count));
        return refreshed;
    }

    public Task RebuildSearchIndexAsync(CancellationToken ct) => _assets.RefreshSearchIndexAsync(null, ct);
}
