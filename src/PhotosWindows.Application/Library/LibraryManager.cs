using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Library;

public enum LibraryOpenError
{
    NotFound,
    NotALibrary,
    CatalogMissing,
    NewerVersion,
    Damaged,
    AccessDenied,

    /// <summary>Another copy of the app has it open.</summary>
    InUse,
}

public sealed class LibraryOpenException : Exception
{
    public LibraryOpenException(LibraryOpenError error, string message, Exception? inner = null) : base(message, inner) => Error = error;
    public LibraryOpenException() { }
    public LibraryOpenException(string message) : base(message) { }
    public LibraryOpenException(string message, Exception inner) : base(message, inner) { }

    public LibraryOpenError Error { get; }
}

public sealed record LibraryManifest
{
    public const string FormatName = "photos-windows-library";
    public const string FileName = "library.json";

    public string Format { get; init; } = FormatName;
    public int FormatVersion { get; init; } = 1;
    public Guid Id { get; init; } = Guid.NewGuid();
    public string Name { get; init; } = "Photos";
    public DateTime CreatedUtc { get; init; }
    /// <summary>Absolute cache location; null means "&lt;library&gt;/cache".</summary>
    public string? CachePath { get; init; }
}

public sealed record LibraryStorageReport(LibraryStatistics Catalog, long DatabaseBytes, long CacheBytes, string RootPath, string CachePath);

/// <summary>Creates, opens, switches and describes libraries.</summary>
public sealed class LibraryManager : IDisposable
{
    public const string LibraryExtension = ".pwlibrary";
    public const string DatabaseFileName = "catalog.db";
    public const string OriginalsFolder = "originals";
    public const string CacheFolder = "cache";
    public const string BackupsFolder = "backups";
    public const string LockFileName = "library.lock";

    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };

    private readonly LibraryContext _context;
    private readonly ICatalogStore _catalog;
    private readonly IAssetRepository _assets;
    private readonly IImportJobRepository _imports;
    private readonly IThumbnailStore _thumbnails;
    private readonly ISettingsStore _settings;
    private readonly IClock _clock;
    private readonly ILogger<LibraryManager> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private LibraryLock? _lock;

    public LibraryManager(LibraryContext context, ICatalogStore catalog, IAssetRepository assets, IImportJobRepository imports, IThumbnailStore thumbnails, ISettingsStore settings, IClock clock, ILogger<LibraryManager> logger)
    {
        _context = context;
        _catalog = catalog;
        _assets = assets;
        _imports = imports;
        _thumbnails = thumbnails;
        _settings = settings;
        _clock = clock;
        _logger = logger;
    }

    public LibraryInfo? Current => _context.Current;

    /// <summary>Creates "&lt;parent&gt;/&lt;name&gt;.pwlibrary" and opens it.</summary>
    public async Task<LibraryInfo> CreateAsync(string parentFolder, string name, CancellationToken cancellationToken)
    {
        var normalizedName = LibraryRules.NormalizeName(name, nameof(name));
        if (!Directory.Exists(parentFolder))
        {
            throw new DirectoryNotFoundException($"The folder '{parentFolder}' does not exist.");
        }

        var root = Path.Combine(parentFolder, PathSafety.SanitizeFileName(normalizedName) + LibraryExtension);
        for (var i = 2; Directory.Exists(root) || File.Exists(root); i++)
        {
            root = Path.Combine(parentFolder, $"{PathSafety.SanitizeFileName(normalizedName)} {i}{LibraryExtension}");
        }

        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, OriginalsFolder));
        Directory.CreateDirectory(Path.Combine(root, CacheFolder));
        Directory.CreateDirectory(Path.Combine(root, BackupsFolder));
        var manifest = new LibraryManifest { Name = normalizedName, CreatedUtc = _clock.UtcNow };
        await WriteManifestAsync(root, manifest, cancellationToken).ConfigureAwait(false);
        await _catalog.InitializeAsync(Path.Combine(root, DatabaseFileName), cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Created library {Name}", normalizedName);
        return await OpenAsync(root, cancellationToken).ConfigureAwait(false);
    }

    public Task<LibraryInfo> OpenAsync(string rootPath, CancellationToken cancellationToken) =>
        // Migrations, their backup and the integrity of a cold disk take time: never on the UI thread.
        SynchronizationContext.Current is null ? OpenCoreAsync(rootPath, cancellationToken) : Task.Run(() => OpenCoreAsync(rootPath, cancellationToken), cancellationToken);

    private async Task<LibraryInfo> OpenCoreAsync(string rootPath, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        LibraryLock? taken = null;
        try
        {
            var root = Path.GetFullPath(rootPath);
            if (!Directory.Exists(root))
            {
                throw new LibraryOpenException(LibraryOpenError.NotFound, $"The library folder was not found: {root}. If it is on an external drive, connect the drive and try again.");
            }

            var manifest = await ReadManifestAsync(root, cancellationToken).ConfigureAwait(false);
            var dbPath = Path.Combine(root, DatabaseFileName);
            // Before touching the catalog. Reopening the library we already have keeps its lock.
            var held = _lock is { } mine && string.Equals(mine.Root, root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
            if (!held)
            {
                taken = await TakeLockAsync(root, cancellationToken).ConfigureAwait(false) ?? throw new LibraryOpenException(LibraryOpenError.InUse, "This library is already open in another window of Photos Windows.");
            }

            RecoverReplacedCatalog(root, dbPath);
            if (!File.Exists(dbPath))
            {
                throw new LibraryOpenException(LibraryOpenError.CatalogMissing, "The library catalog (catalog.db) is missing. Restore it from a backup in Settings › Backup.");
            }

            await MigrateWithBackupAsync(root, dbPath, cancellationToken).ConfigureAwait(false);

            var cache = CacheFor(root, manifest);
            Directory.CreateDirectory(Path.Combine(root, OriginalsFolder));
            Directory.CreateDirectory(Path.Combine(root, BackupsFolder));

            var info = new LibraryInfo(manifest.Id, manifest.Name, root, dbPath, Path.Combine(root, OriginalsFolder), cache, Path.Combine(root, BackupsFolder));
            var wasClosed = _context.Current is null;
            if (!wasClosed) _catalog.ReleaseConnections();

            _context.Set(info);
            if (taken is not null)
            {
                _lock?.Dispose();
                (_lock, taken) = (taken, null);
            }

            using var pin = _context.Pin(info);
            // With this library already open, a running import is really running, in this same app.
            var interrupted = held && !wasClosed ? [] : await _imports.MarkRunningAsInterruptedAsync(cancellationToken).ConfigureAwait(false);
            if (interrupted.Count > 0)
            {
                _logger.LogWarning("{Count} import(s) were interrupted and can be resumed.", interrupted.Count);
            }

            RememberRecent(root);
            _logger.LogInformation("Opened library {Name}", manifest.Name);
            return info;
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new LibraryOpenException(LibraryOpenError.AccessDenied, "Windows denied access to the library folder.", ex);
        }
        finally
        {
            taken?.Dispose(); // it could not be opened
            _gate.Release();
        }
    }

    /// <summary>
    /// The folder of the cache. When the chosen one is not there (the external disk is not connected) the library opens all the
    /// same with the one inside it: everything in the cache can be made again.
    /// </summary>
    private string CacheFor(string root, LibraryManifest manifest)
    {
        var own = Path.Combine(root, CacheFolder);
        if (manifest.CachePath is { } chosen)
        {
            try
            {
                Directory.CreateDirectory(chosen);
                return chosen;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                _logger.LogWarning(ex, "The folder chosen for the cache is not available; the one of the library is used");
            }
        }

        Directory.CreateDirectory(own);
        return own;
    }

    /// <summary>How long to wait for a copy of the app that is still closing (it was closed and opened again at once).</summary>
    internal TimeSpan LockPatience { get; set; } = TimeSpan.FromSeconds(2);

    private async Task<LibraryLock?> TakeLockAsync(string root, CancellationToken cancellationToken)
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            if (LibraryLock.TryTake(root) is { } taken) return taken;
            if (waited.Elapsed >= LockPatience) return null;
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Closes the catalog so that it can be replaced, but keeps the library for this copy of the app: another one that opened
    /// it half way would put back the catalog that was set aside.
    /// </summary>
    internal void CloseToReplaceCatalog()
    {
        if (_context.Current is null) return;
        _context.Set(null);
        _catalog.ReleaseConnections();
    }

    public void Close()
    {
        CloseToReplaceCatalog();
        _lock?.Dispose();
        _lock = null;
    }

    public void Dispose()
    {
        _lock?.Dispose();
        _lock = null;
        _gate.Dispose();
    }

    public IReadOnlyList<string> GetRecentLibraries() => _settings.Load().RecentLibraries;

    public void ForgetRecent(string path) =>
        _settings.Update(s => s with
        {
            RecentLibraries = s.RecentLibraries.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase)).ToList(),
            LastLibraryPath = string.Equals(s.LastLibraryPath, path, StringComparison.OrdinalIgnoreCase) ? null : s.LastLibraryPath,
        });

    public async Task<LibraryStorageReport> GetStorageReportAsync(CancellationToken cancellationToken)
    {
        var library = _context.RequireCurrent();
        var stats = await _assets.GetStatisticsAsync(cancellationToken).ConfigureAwait(false);
        var dbBytes = new[] { library.DatabasePath, library.DatabasePath + "-wal" }.Where(File.Exists).Sum(f => new FileInfo(f).Length);
        var cacheBytes = await Task.Run(() => DirectorySize(library.CachePath, cancellationToken), cancellationToken).ConfigureAwait(false);
        return new LibraryStorageReport(stats, dbBytes, cacheBytes, library.RootPath, library.CachePath);
    }

    /// <summary>Moves the regenerable cache to another folder (the old cache is deleted when it belongs to this library).</summary>
    public async Task<LibraryInfo> SetCacheLocationAsync(string? newCachePath, CancellationToken cancellationToken)
    {
        var library = _context.RequireCurrent();
        var manifest = await ReadManifestAsync(library.RootPath, cancellationToken).ConfigureAwait(false);
        string? target = string.IsNullOrWhiteSpace(newCachePath) ? null : Path.Combine(Path.GetFullPath(newCachePath), $"PhotosWindowsCache-{manifest.Id:N}");
        if (target is not null && PathSafety.IsUnder(target, library.OriginalsPath))
        {
            throw new ArgumentException("The cache cannot be placed inside the originals folder.", nameof(newCachePath)).Because(UserError.CacheInsideOriginals);
        }

        // First of all: a folder that cannot be created must not be left written down as the one of the cache.
        if (target is not null) Directory.CreateDirectory(target);
        await WriteManifestAsync(library.RootPath, manifest with { CachePath = target }, cancellationToken).ConfigureAwait(false);
        var oldCache = library.CachePath;
        var reopened = await OpenAsync(library.RootPath, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(oldCache, reopened.CachePath, StringComparison.OrdinalIgnoreCase))
        {
            // The new folder starts empty: queue every thumbnail, or it would only refill as each photo is looked at.
            await _assets.ResetThumbnailStatesAsync(cancellationToken).ConfigureAwait(false);
            DeleteCacheFolder(oldCache, library);
        }

        return reopened;
    }

    /// <summary>Deletes generated thumbnails; they are rebuilt on demand.</summary>
    public async Task ClearCacheAsync(CancellationToken cancellationToken)
    {
        var library = _context.RequireCurrent();
        var thumbs = library.ThumbnailsPath;
        await _thumbnails.ClearAsync(library).ConfigureAwait(false);
        if (Directory.Exists(thumbs))
        {
            await Task.Run(() => DeleteThumbnails(thumbs), cancellationToken).ConfigureAwait(false);
        }

        await _assets.ResetThumbnailStatesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The background pass may be writing a thumbnail at this moment: a file in use is left (it is a valid thumbnail)
    /// instead of failing half way with the catalog still saying that everything is cached.
    /// </summary>
    private void DeleteThumbnails(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation(ex, "Some cached thumbnails were in use; deleting the rest one by one");
            foreach (var file in Directory.EnumerateFiles(folder, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
            {
                try
                {
                    File.Delete(file);
                }
                catch (Exception inUse) when (inUse is IOException or UnauthorizedAccessException)
                {
                    // Kept: it is being written or shown.
                }
            }
        }
    }

    public static bool LooksLikeLibrary(string folder) => File.Exists(Path.Combine(folder, LibraryManifest.FileName));

    /// <summary>
    /// Restoring a catalog moves the current one aside for an instant. If the app died right there, the library had no
    /// catalog: put it back. If the new one was already in place, what was set aside is no longer needed.
    /// </summary>
    private void RecoverReplacedCatalog(string root, string dbPath)
    {
        var aside = dbPath + Backup.BackupService.ReplacedSuffix;
        if (!File.Exists(aside)) return;
        if (_lock is { } mine && string.Equals(mine.Root, root, StringComparison.OrdinalIgnoreCase) && File.Exists(dbPath)) return;
        var back = !File.Exists(dbPath);
        foreach (var suffix in new[] { "-wal", "-shm", string.Empty }) // the catalog itself last: until then this is repeated
        {
            if (!File.Exists(aside + suffix)) continue;
            if (back) File.Move(aside + suffix, dbPath + suffix, overwrite: true);
            else File.Delete(aside + suffix);
        }

        _logger.LogWarning("A catalog restore had been interrupted; {Outcome}", back ? "the previous catalog was put back" : "the restored catalog is in use");
    }

    private async Task MigrateWithBackupAsync(string root, string dbPath, CancellationToken cancellationToken)
    {
        int version;
        try
        {
            version = await _catalog.GetSchemaVersionAsync(dbPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not LibraryOpenException)
        {
            throw new LibraryOpenException(LibraryOpenError.Damaged, "The library catalog could not be read. It may be damaged; restore it from a backup.", ex);
        }

        if (version > _catalog.CurrentSchemaVersion)
        {
            throw new LibraryOpenException(LibraryOpenError.NewerVersion, "This library was last used with a newer version of Photos Windows. Update the app to open it.");
        }

        if (version > 0 && version < _catalog.CurrentSchemaVersion)
        {
            var backups = Path.Combine(root, BackupsFolder);
            Directory.CreateDirectory(backups);
            var backup = Path.Combine(backups, $"pre-migration-v{version}-{_clock.UtcNow:yyyyMMddHHmmss}.db");
            await _catalog.BackupDatabaseAsync(dbPath, backup, cancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Catalog backed up before migrating from schema {Version}", version);
        }

        await _catalog.InitializeAsync(dbPath, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<LibraryManifest> ReadManifestAsync(string root, CancellationToken cancellationToken)
    {
        var path = Path.Combine(root, LibraryManifest.FileName);
        if (!File.Exists(path))
        {
            throw new LibraryOpenException(LibraryOpenError.NotALibrary, "This folder is not a Photos Windows library (library.json not found).");
        }

        try
        {
            await using var stream = File.OpenRead(path);
            var manifest = await JsonSerializer.DeserializeAsync<LibraryManifest>(stream, JsonOptions, cancellationToken).ConfigureAwait(false);
            if (manifest is null || manifest.Format != LibraryManifest.FormatName)
            {
                throw new LibraryOpenException(LibraryOpenError.NotALibrary, "library.json does not describe a Photos Windows library.");
            }

            return manifest;
        }
        catch (JsonException ex)
        {
            throw new LibraryOpenException(LibraryOpenError.Damaged, "library.json is damaged.", ex);
        }
    }

    internal static async Task WriteManifestAsync(string root, LibraryManifest manifest, CancellationToken cancellationToken)
    {
        var path = Path.Combine(root, LibraryManifest.FileName);
        var temp = path + ".tmp";
        await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await JsonSerializer.SerializeAsync(stream, manifest, JsonOptions, cancellationToken).ConfigureAwait(false);
        }

        File.Move(temp, path, overwrite: true);
    }

    private void RememberRecent(string root) =>
        _settings.Update(s => s with
        {
            LastLibraryPath = root,
            RecentLibraries = [root, .. s.RecentLibraries.Where(p => !string.Equals(p, root, StringComparison.OrdinalIgnoreCase)).Take(9)],
        });

    private void DeleteCacheFolder(string cache, LibraryInfo library)
    {
        // Only delete folders we created: the default cache inside the library or a PhotosWindowsCache-* folder.
        var isOurs = PathSafety.IsUnder(cache, library.RootPath) || Path.GetFileName(cache).StartsWith("PhotosWindowsCache-", StringComparison.Ordinal);
        if (!isOurs || !Directory.Exists(cache)) return;
        try
        {
            Directory.Delete(cache, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "The previous cache folder could not be removed");
        }
    }

    private static long DirectorySize(string path, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(path)) return 0;
        long total = 0;
        // The size comes with the listing: asking for each file was slower, and failed with one deleted in between.
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            cancellationToken.ThrowIfCancellationRequested();
            total += file.Length;
        }

        return total;
    }
}
