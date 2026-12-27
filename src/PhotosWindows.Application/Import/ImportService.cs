using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Import;

/// <summary>
/// Imports files into the open library. Guarantees:
/// originals are only ever read (never moved, modified or deleted);
/// managed copies are written to a temporary *.pwpartial file and renamed only after a complete, flushed copy;
/// every file has a persisted import item, so an interrupted job can be resumed;
/// a failure on one file never stops the job.
/// </summary>
public sealed class ImportService
{
    /// <summary>Paired motion clips longer than this are treated as normal videos.</summary>
    public static readonly TimeSpan MaxLiveClipDuration = TimeSpan.FromSeconds(4.5);

    private readonly ILibraryContext _context;
    private readonly IAssetRepository _assets;
    private readonly IImportJobRepository _jobs;
    private readonly IMetadataReader _metadata;
    private readonly IImageRenderer _renderer;
    private readonly IClock _clock;
    private readonly ISettingsStore _settings;
    private readonly ILogger<ImportService> _logger;
    private readonly Backup.IVolumeInspector _volumes;
    private readonly SemaphoreSlim _single = new(1, 1);

    public ImportService(ILibraryContext context, IAssetRepository assets, IImportJobRepository jobs, IMetadataReader metadata, IImageRenderer renderer, IClock clock, ISettingsStore settings, Backup.IVolumeInspector volumes, ILogger<ImportService> logger)
    {
        _volumes = volumes;
        _context = context;
        _assets = assets;
        _jobs = jobs;
        _metadata = metadata;
        _renderer = renderer;
        _clock = clock;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Raised (on a worker thread) after each asset is committed to the catalog.</summary>
    public event EventHandler<long>? AssetImported;

    /// <summary>Raised (on a worker thread) when an import ends, however it ends.</summary>
    public event EventHandler? Finished;

    public bool IsRunning => _single.CurrentCount == 0;

    /// <summary>Phase timings of the last (or running) job. Local only; contains no paths.</summary>
    public ImportDiagnostics Diagnostics { get; private set; } = new();

    /// <summary>Lists importable candidate files. Hidden/system folders, links and the library itself are skipped.</summary>
    public IReadOnlyList<string> Scan(IReadOnlyList<string> sources, bool recursive, CancellationToken cancellationToken) =>
        Scan(sources, recursive, null, cancellationToken);

    /// <summary>
    /// Lists importable candidate files, reporting (throttled) how many files were examined and found so far,
    /// so a long scan of a large or slow drive is visibly working.
    /// </summary>
    public IReadOnlyList<string> Scan(IReadOnlyList<string> sources, bool recursive, Action<int, int, string?>? onProgress, CancellationToken cancellationToken)
    {
        var examined = 0;
        var throttle = new ProgressThrottle(TimeSpan.FromMilliseconds(250));
        var library = _context.RequireCurrent();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = recursive,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
        };

        var result = new List<string>();
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var full = Path.GetFullPath(source);
            if (File.Exists(full))
            {
                if (MediaFormats.IsCandidate(full)) result.Add(full);
                continue;
            }

            if (!Directory.Exists(full)) continue;
            if (PathSafety.IsUnder(full, library.CachePath) || PathSafety.IsUnder(full, library.BackupsPath))
            {
                continue;
            }

            var found = new List<string>();
            foreach (var file in Directory.EnumerateFiles(full, "*", options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                examined++;
                if (onProgress is not null && throttle.ShouldReport())
                {
                    onProgress(examined, result.Count + found.Count, Path.GetFileName(Path.GetDirectoryName(file)));
                }

                if (!MediaFormats.IsCandidate(file)) continue;
                if (PathSafety.IsUnder(file, library.CachePath) || PathSafety.IsUnder(file, library.BackupsPath)) continue;
                if (file.EndsWith(PathSafety.PartialSuffix, StringComparison.OrdinalIgnoreCase)) continue;
                found.Add(file);
            }

            // By name inside each folder. NTFS gives them so, but not the FAT or exFAT of a card, nor every network folder: of two
            // identical photos the copy could be the one that was kept.
            result.AddRange(found.GroupBy(Path.GetDirectoryName).SelectMany(folder => folder.Order(StringComparer.OrdinalIgnoreCase)));
        }

        onProgress?.Invoke(examined, result.Count, null);
        return result.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
    }

    public async Task<ImportResult> ImportAsync(ImportRequest request, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Before anything is written down: refused later, it left a job waiting for files that a phone had only lent.
        using var running = new Running(this);
        using var pin = _context.Pin(_context.RequireCurrent());
        Diagnostics = new ImportDiagnostics();
        IReadOnlyList<string> files;
        using (Diagnostics.Measure(ImportPhase.Scanning))
        {
            var started = Stopwatch.StartNew();
            progress?.Report(new ImportProgress(0, 0, 0, 0, 0, 0, 0, null, TimeSpan.Zero, null) { Phase = ImportPhase.Scanning });
            files = await Task.Run(() => Scan(request.Sources, request.Recursive, (examined, found, folder) =>
                progress?.Report(new ImportProgress(0, found, 0, 0, 0, 0, 0, null, started.Elapsed, null)
                {
                    Phase = ImportPhase.Scanning,
                    Examined = examined,
                    CurrentFolder = folder,
                }), cancellationToken), cancellationToken).ConfigureAwait(false);
        }

        long jobId;
        using (Diagnostics.Measure(ImportPhase.Preparing))
        {
            if (request is { Mode: ImportMode.CopyToLibrary, AllowLowSpace: false })
            {
                var library = _context.RequireCurrent();
                var bytes = await Task.Run(() => DiskSpace.SizeOf(files.Where(f => !PathSafety.IsUnder(f, library.OriginalsPath))), cancellationToken).ConfigureAwait(false);
                DiskSpace.Ensure(_volumes, library.OriginalsPath, bytes);
            }

            progress?.Report(new ImportProgress(0, files.Count, 0, 0, 0, 0, 0, null, TimeSpan.Zero, null) { Phase = ImportPhase.Preparing });
            jobId = await _jobs.CreateJobAsync(request.Mode, request.ImportDuplicates, files, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        }

        return await RunJobAsync(jobId, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Continues an interrupted or cancelled job with its pending items.</summary>
    public async Task<ImportResult> ResumeAsync(long jobId, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        using var running = new Running(this);
        Diagnostics = new ImportDiagnostics();
        return await RunJobAsync(jobId, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The only import there can be at a time, from its first step until it is disposed.</summary>
    private sealed class Running : IDisposable
    {
        private readonly ImportService _import;

        public Running(ImportService import)
        {
            if (!import._single.Wait(0)) throw new InvalidOperationException("Another import is already running.").Because(UserError.ImportRunning);
            _import = import;
        }

        public void Dispose()
        {
            _import._single.Release();
            _import.Finished?.Invoke(_import, EventArgs.Empty);
        }
    }

    private async Task<ImportResult> RunJobAsync(long jobId, IProgress<ImportProgress>? progress, CancellationToken cancellationToken)
    {
        // Set before any work: the whole job reads and writes this library, whatever the user opens meanwhile.
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        try
        {
            // Cancelling is only looked at once the files start: before, it left a job that was neither running nor cancelled,
            // and that could not be resumed until the app was opened again.
            var job = await _jobs.GetJobAsync(jobId, CancellationToken.None).ConfigureAwait(false) ?? throw new InvalidOperationException("Import job not found.");
            if (job is { Status: ImportJobStatus.Interrupted, Mode: ImportMode.CopyToLibrary }) RemoveHalfCopies(library);
            await _jobs.SetJobStatusAsync(jobId, ImportJobStatus.Running, null, CancellationToken.None).ConfigureAwait(false);

            var all = await _jobs.GetItemsAsync(jobId, null, CancellationToken.None).ConfigureAwait(false);
            var pending = all.Where(i => i.Status == ImportItemStatus.Pending).ToList();
            var itemByPath = pending.ToDictionary(i => i.SourcePath, StringComparer.Ordinal);
            var diag = Diagnostics;
            IReadOnlyList<ImportUnit> units;
            using (diag.Measure(ImportPhase.Planning))
            {
                units = ImportPlanner.Plan(pending.Select(i => i.SourcePath));
            }

            var counters = new Counters(all);
            var stopwatch = Stopwatch.StartNew();
            var newIds = new ConcurrentBag<long>();
            var claims = new HashClaims();
            var settings = _settings.Load();

            // Files that ended up in no unit (e.g. a sidecar without its image).
            var planned = new HashSet<string>(units.SelectMany(u => u.AllFiles()), StringComparer.Ordinal);
            var orphans = pending.Where(p => !planned.Contains(p.SourcePath))
                .Select(o => new ImportItemUpdate(o.Id, ImportItemStatus.Skipped, null, ImportMessages.SidecarAlone, null)).ToList();
            await _jobs.UpdateItemsAsync(orphans, CancellationToken.None).ConfigureAwait(false);
            foreach (var _ in orphans) counters.Record(ImportItemStatus.Skipped);

            // Item states are written in batches (one transaction per 64 items, or per unit when the job ends): with
            // many small files one commit per item was a large share of the import time. If the app stops before a
            // batch is written, those items are pending again; resuming finds the asset already catalogued (same
            // stored path or same SHA-256) and records it as already in the library or a duplicate, never twice.
            var itemBatch = new ItemBatch(_jobs, 64);

            var throttle = new ProgressThrottle(TimeSpan.FromMilliseconds(200));
            void Report(string? current, bool force = false)
            {
                if (progress is null) return;
                // Coalesced: at most ~5 reports a second reach the UI, whatever the file rate.
                if (!force && !throttle.ShouldReport()) return;
                var processed = counters.Processed;
                var elapsed = stopwatch.Elapsed;
                var doneThisRun = processed - counters.ProcessedAtStart;
                TimeSpan? eta = doneThisRun > 3 ? TimeSpan.FromTicks(elapsed.Ticks / doneThisRun * Math.Max(0, counters.Total - processed)) : null;
                progress.Report(new ImportProgress(jobId, counters.Total, processed, counters.Imported, counters.Duplicates, counters.Skipped, counters.Failed, current, elapsed, eta)
                {
                    Phase = processed >= counters.Total ? ImportPhase.Finishing : ImportPhase.CopyAndHash,
                    BytesProcessed = diag.BytesHashed,
                });
            }

            Report(null, force: true);
            var status = ImportJobStatus.Completed;
            try
            {
                // Reading and copying files is limited to the workers; saving is not, so the photos ready to be saved gather
                // while the previous ones are being written and go together in the next transaction.
                var workers = Math.Clamp(settings.MaxBackgroundWorkers, 1, 8);
                using var slots = new SemaphoreSlim(workers, workers);
                var run = new ImportRun(library, job, claims, slots, path => Report(Path.GetFileName(path)));
                var parallel = new ParallelOptions { MaxDegreeOfParallelism = workers * 8, CancellationToken = cancellationToken };
                await Parallel.ForEachAsync(run.Order.InOrder(units), parallel, async (unit, ct) =>
                {
                    var outcome = await ImportUnitAsync(run, unit, ct).ConfigureAwait(false);
                    foreach (var (path, itemStatus, assetId, message, target) in outcome)
                    {
                        if (!itemByPath.TryGetValue(path, out var item)) continue;
                        itemBatch.Add(new ImportItemUpdate(item.Id, itemStatus, assetId, message, target));
                        counters.Record(itemStatus);
                    }

                    // Persist even if the job is being cancelled, so the item is not redone on resume.
                    using (diag.Measure(ImportPhase.ItemUpdate))
                    {
                        await itemBatch.FlushIfFullAsync().ConfigureAwait(false);
                    }

                    foreach (var imported in outcome.Where(o => o.Status == ImportItemStatus.Imported && o.AssetId is not null))
                    {
                        newIds.Add(imported.AssetId!.Value);
                        AssetImported?.Invoke(this, imported.AssetId.Value);
                    }

                    Report(null);
                }).ConfigureAwait(false);

                if (counters.Failed > 0) status = ImportJobStatus.CompletedWithErrors;
            }
            catch (OperationCanceledException)
            {
                // Cancelled when everything was already done: there is nothing left to resume, so it does not say so.
                status = counters.Processed < counters.Total ? ImportJobStatus.Cancelled
                    : counters.Failed > 0 ? ImportJobStatus.CompletedWithErrors : ImportJobStatus.Completed;
            }
            finally
            {
                // Also on an unexpected error: what was already done must not be redone on resume.
                await itemBatch.FlushAsync().ConfigureAwait(false);
            }

            using (diag.Measure(ImportPhase.ItemUpdate))
            {
                await itemBatch.FlushAsync().ConfigureAwait(false);
            }

            await _jobs.RefreshCountersAsync(jobId, CancellationToken.None).ConfigureAwait(false);
            await _jobs.SetJobStatusAsync(jobId, status, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            Report(null, force: true);
            _logger.LogInformation("Import {JobId} phases: {Phases}", jobId, diag);
            _logger.LogInformation("Import {JobId} finished: {Status}, {Imported} imported, {Dup} duplicates, {Skipped} skipped, {Failed} failed in {Elapsed}",
                jobId, status, counters.Imported, counters.Duplicates, counters.Skipped, counters.Failed, stopwatch.Elapsed);
            return new ImportResult(jobId, status, counters.Imported, counters.Duplicates, counters.Skipped, counters.Failed, newIds.ToList());
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Leave it resumable: a job that stayed "running" could only be continued after restarting the app.
            _logger.LogError(ex, "Import {JobId} stopped by an unexpected error", jobId);
            try
            {
                await _jobs.RefreshCountersAsync(jobId, CancellationToken.None).ConfigureAwait(false);
                await _jobs.SetJobStatusAsync(jobId, ImportJobStatus.Interrupted, null, CancellationToken.None).ConfigureAwait(false);
            }
            catch (System.Data.Common.DbException inner)
            {
                // A full disk can refuse this too: opening the library again marks the job as interrupted.
                _logger.LogWarning(inner, "Import {JobId} could not be marked as interrupted", jobId);
            }

            if (DiskSpace.IsFull(ex) && ex is not InsufficientSpaceException) throw new InsufficientSpaceException(0, _volumes.FreeBytes(library.RootPath) ?? 0, ex);
            throw;
        }
    }

    /// <summary>
    /// Contents being imported by this job. Of two identical files only the first is kept, but only once it is really in
    /// the catalog: if it fails, the second one takes its place instead of being dismissed as a duplicate.
    /// </summary>
    private sealed class HashClaims
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<bool>> _claims = new(StringComparer.Ordinal);

        /// <summary>True when the content now belongs to <paramref name="unit"/>; false when another file has it.</summary>
        public async Task<bool> TryClaimAsync(string sha, UnitClaims unit, CancellationToken ct)
        {
            while (true)
            {
                var mine = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var owner = _claims.GetOrAdd(sha, mine);
                if (ReferenceEquals(owner, mine))
                {
                    unit.Owned.Add(sha);
                    return true;
                }

                if (unit.Owned.Contains(sha)) return false;
                try
                {
                    if (await owner.Task.WaitAsync(TimeSpan.FromMinutes(5), ct).ConfigureAwait(false)) return false;
                }
                catch (TimeoutException)
                {
                    return false;
                }
            }
        }

        public void Finish(UnitClaims unit, bool imported)
        {
            foreach (var sha in unit.Owned)
            {
                if (!_claims.TryGetValue(sha, out var claim)) continue;
                if (!imported) _claims.TryRemove(sha, out _);
                claim.TrySetResult(imported);
            }

            unit.Owned.Clear();
        }
    }

    private sealed class UnitClaims
    {
        public HashSet<string> Owned { get; } = new(StringComparer.Ordinal);
    }

    private sealed record ItemOutcome(string Path, ImportItemStatus Status, long? AssetId, string? Message, string? Target);

    /// <summary>
    /// Of identical files, the first of the list is the one that is kept. They are read at the same time, and whoever ended
    /// first used to win: sometimes "IMG_1 - copy.jpg" was in the library and "IMG_1.jpg" was its duplicate. Identical files
    /// have the same size, so only those wait for each other.
    /// </summary>
    private sealed class DuplicateOrder
    {
        private readonly Dictionary<long, Task> _lastOfSize = [];
        private readonly ConcurrentDictionary<string, (Task Before, TaskCompletionSource Decided)> _places = new(StringComparer.Ordinal);

        /// <summary>Gives each file its place when its unit is taken from the list, which happens in order.</summary>
        public IEnumerable<ImportUnit> InOrder(IEnumerable<ImportUnit> units)
        {
            foreach (var unit in units)
            {
                foreach (var path in unit.AllFiles())
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;
                    var decided = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _places[path] = (_lastOfSize.GetValueOrDefault(info.Length, Task.CompletedTask), decided);
                    _lastOfSize[info.Length] = decided.Task;
                }

                yield return unit;
            }
        }

        /// <summary>Completed when no earlier file can turn out to be the same as this one.</summary>
        public Task Before(string path) => _places.TryGetValue(path, out var place) ? place.Before : Task.CompletedTask;

        /// <summary>The file is taken, a duplicate or out: the next one of its size can go on, after the ones before this.</summary>
        public void Decide(string path)
        {
            if (!_places.TryRemove(path, out var place)) return;
            if (place.Before.IsCompleted) place.Decided.TrySetResult();
            else place.Before.ContinueWith(_ => place.Decided.TrySetResult(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    /// <summary>What every unit of a running job shares.</summary>
    private sealed record ImportRun(LibraryInfo Library, ImportJob Job, HashClaims Claims, SemaphoreSlim Slots, Action<string> Started)
    {
        public DuplicateOrder Order { get; } = new();

        /// <summary>
        /// Names in the library's folder taken by this import, each by one photo and from before its copy is made: looking at
        /// the disk and then writing let two photos take the same one. Until they are in the catalog, these copies look like
        /// those that a crash left behind.
        /// </summary>
        public ConcurrentDictionary<string, bool> Copies { get; } = new(StringComparer.OrdinalIgnoreCase);

        public string NewName(string folder, string fileName) => PathSafety.UniquePath(folder, fileName, name => Copies.TryAdd(name, true));
    }

    /// <summary>A place among the units reading files. Given back before saving, and before importing another unit.</summary>
    private sealed class WorkSlot(SemaphoreSlim slots) : IDisposable
    {
        private int _held = 1;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _held, 0) == 1) slots.Release();
        }
    }

    private async Task<List<ItemOutcome>> ImportUnitAsync(ImportRun run, ImportUnit unit, CancellationToken ct)
    {
        var claimed = new UnitClaims();
        try
        {
            await run.Slots.WaitAsync(ct).ConfigureAwait(false);
            using var slot = new WorkSlot(run.Slots);
            run.Started(unit.Primary);
            return await ImportUnitCoreAsync(run, unit, claimed, slot, ct).ConfigureAwait(false);
        }
        finally
        {
            // Anything still held here was not imported (the core hands over what it committed).
            run.Claims.Finish(claimed, imported: false);
            foreach (var path in unit.AllFiles()) run.Order.Decide(path);
        }
    }

    private async Task<List<ItemOutcome>> ImportUnitCoreAsync(ImportRun run, ImportUnit unit, UnitClaims claimed, WorkSlot slot, CancellationToken ct)
    {
        var claims = run.Claims;
        var outcomes = new List<ItemOutcome>();
        var created = new List<string>(); // managed copies to roll back if the catalog insert fails
        try
        {
            var primary = await PrepareFileAsync(run, slot, unit.Primary, FileRole.Original, claimed, created, ct).ConfigureAwait(false);
            if (primary.Status is not null)
            {
                outcomes.Add(new ItemOutcome(unit.Primary, primary.Status.Value, primary.ExistingAssetId, primary.Message, null));
                // Companions of a skipped primary are imported on their own.
                slot.Dispose();
                foreach (var companion in new[] { unit.RawPair, unit.LiveVideoCandidate }.OfType<string>())
                {
                    outcomes.AddRange(await ImportUnitAsync(run, new ImportUnit(companion, null, null, null), ct).ConfigureAwait(false));
                }

                if (unit.Sidecar is not null)
                {
                    outcomes.Add(new ItemOutcome(unit.Sidecar, ImportItemStatus.Skipped, null, ImportMessages.PhotoNotImported, null));
                }

                return outcomes;
            }

            var meta = primary.Metadata!;
            var files = new List<AssetFile> { primary.File! };
            var folderHint = primary.Target is { } t ? Path.GetDirectoryName(t) : null;
            var companionsToImportSeparately = new List<string>();

            if (unit.RawPair is not null)
            {
                var raw = await PrepareFileAsync(run, slot, unit.RawPair, FileRole.RawPair, claimed, created, ct, folderHint: folderHint).ConfigureAwait(false);
                if (raw.File is not null)
                {
                    files.Add(raw.File);
                    outcomes.Add(new ItemOutcome(unit.RawPair, ImportItemStatus.Attached, null, "RAW file paired with " + Path.GetFileName(unit.Primary), raw.Target));
                }
                else
                {
                    outcomes.Add(new ItemOutcome(unit.RawPair, raw.Status ?? ImportItemStatus.Failed, raw.ExistingAssetId, raw.Message, null));
                }
            }

            var hasLive = false;
            if (unit.LiveVideoCandidate is not null)
            {
                var videoMeta = _metadata.Read(unit.LiveVideoCandidate, FormatFamily.Video);
                var idsMatch = meta.ContentIdentifier is not null && string.Equals(meta.ContentIdentifier, videoMeta.ContentIdentifier, StringComparison.Ordinal);
                var isShort = videoMeta.Duration is { } d && d <= MaxLiveClipDuration;
                if (idsMatch || isShort)
                {
                    var live = await PrepareFileAsync(run, slot, unit.LiveVideoCandidate, FileRole.LiveVideo, claimed, created, ct, folderHint: folderHint).ConfigureAwait(false);
                    if (live.File is not null)
                    {
                        files.Add(live.File);
                        hasLive = true;
                        outcomes.Add(new ItemOutcome(unit.LiveVideoCandidate, ImportItemStatus.Attached, null, "Motion clip paired with " + Path.GetFileName(unit.Primary), live.Target));
                    }
                    else
                    {
                        outcomes.Add(new ItemOutcome(unit.LiveVideoCandidate, live.Status ?? ImportItemStatus.Failed, live.ExistingAssetId, live.Message, null));
                    }
                }
                else
                {
                    companionsToImportSeparately.Add(unit.LiveVideoCandidate);
                }
            }

            var keywords = meta.Keywords.ToList();
            string? title = meta.Title, description = meta.Description;
            var rating = meta.Rating ?? 0;
            var capture = meta.CaptureDate;
            if (unit.Sidecar is not null)
            {
                var side = _metadata.ReadSidecar(unit.Sidecar);
                title = side.Title ?? title;
                description = side.Description ?? description;
                rating = side.Rating ?? rating;
                capture ??= side.CaptureDate;
                foreach (var k in side.Keywords.Where(k => !keywords.Contains(k, StringComparer.OrdinalIgnoreCase))) keywords.Add(k);
                var sidecar = await PrepareFileAsync(run, slot, unit.Sidecar, FileRole.Sidecar, claimed, created, ct, sidecar: true, folderHint: folderHint).ConfigureAwait(false);
                if (sidecar.File is not null)
                {
                    files.Add(sidecar.File);
                    outcomes.Add(new ItemOutcome(unit.Sidecar, ImportItemStatus.Attached, null, "XMP sidecar", sidecar.Target));
                }
                else
                {
                    outcomes.Add(new ItemOutcome(unit.Sidecar, sidecar.Status ?? ImportItemStatus.Failed, sidecar.ExistingAssetId, sidecar.Message, null));
                }
            }

            var info = new FileInfo(unit.Primary);
            var family = primary.Family;
            var mediaType = family == FormatFamily.Video ? MediaType.Video : MediaType.Photo;
            var (width, height) = (meta.Width ?? 0, meta.Height ?? 0);
            if ((width == 0 || height == 0) && mediaType == MediaType.Photo && _renderer.CanDecode(family))
            {
                (width, height) = ProbeDimensions(unit.Primary, family);
            }

            var asset = new Asset
            {
                MediaType = mediaType,
                CaptureDate = capture ?? DateParsing.Fallback(info.Name, info.LastWriteTimeUtc, _clock.LocalZone),
                ImportedUtc = _clock.UtcNow,
                FileModifiedUtc = info.LastWriteTimeUtc,
                PixelWidth = width,
                PixelHeight = height,
                Orientation = meta.Orientation,
                Duration = meta.Duration,
                FileName = info.Name,
                Format = MediaFormats.FromExtension(unit.Primary)?.Name ?? family.ToString(),
                FileSize = info.Length,
                Camera = meta.Camera,
                Location = meta.Location,
                Title = title,
                Description = description,
                Rating = Math.Clamp(rating, 0, 5),
                HasLiveVideo = hasLive,
                HasRawPair = files.Any(f => f.Role == FileRole.RawPair) || family == FormatFamily.Raw,
                ThumbnailState = ThumbnailState.Pending,
            };

            slot.Dispose();
            long id;
            using (Diagnostics.Measure(ImportPhase.CatalogInsert))
            id = await _assets.InsertAsync(new NewAssetRecord(asset, files, keywords), ct).ConfigureAwait(false);
            created.Clear(); // committed: copies now belong to the catalog
            claims.Finish(claimed, imported: true);
            outcomes.Insert(0, new ItemOutcome(unit.Primary, ImportItemStatus.Imported, id, meta.Warnings.Count > 0 ? string.Join("; ", meta.Warnings.Take(3)) : null, primary.Target));

            foreach (var separate in companionsToImportSeparately)
            {
                outcomes.AddRange(await ImportUnitAsync(run, new ImportUnit(separate, null, null, null), ct).ConfigureAwait(false));
            }

            return outcomes;
        }
        catch (OperationCanceledException)
        {
            RollBack(created);
            throw;
        }
        catch (Exception ex) when (DiskSpace.IsFull(ex))
        {
            // Every file after this one would fail as well: stop here, with the rest still pending.
            RollBack(created);
            throw;
        }
        catch (Exception ex)
        {
            // Any error, not a list of expected ones: codecs and metadata readers throw NotSupportedException, COMException,
            // IndexOutOfRangeException... on damaged files, and one of those ended the whole import.
            RollBack(created);
            _logger.LogWarning(ex, "Import failed for {File}", Path.GetFileName(unit.Primary));
            var failed = outcomes.Select(o => o.Path).ToHashSet(StringComparer.Ordinal);
            foreach (var path in unit.AllFiles().Where(p => !failed.Contains(p)))
            {
                outcomes.Add(new ItemOutcome(path, ImportItemStatus.Failed, null, ImportMessages.For(ex), null));
            }

            return outcomes.Select(o => o.Status == ImportItemStatus.Attached ? o with { Status = ImportItemStatus.Failed, Message = ImportMessages.For(ex) } : o).ToList();
        }
    }

    private sealed record PreparedFile(AssetFile? File, MediaMetadata? Metadata, FormatFamily Family, ImportItemStatus? Status, string? Message, long? ExistingAssetId, string? Target);

    /// <summary>Managed copies are organised as originals/yyyy/MM by capture date; companions follow their primary.</summary>
    private string ManagedFolder(LibraryInfo library, string path, MediaMetadata? metadata, FileInfo info)
    {
        var date = metadata?.CaptureDate?.LocalDateTime
            ?? (DateParsing.TryParseFromFileName(info.Name, out var fromName) ? fromName : info.LastWriteTime);
        return Path.Combine(library.OriginalsPath,
            date.ToString("yyyy", System.Globalization.CultureInfo.InvariantCulture),
            date.ToString("MM", System.Globalization.CultureInfo.InvariantCulture));
    }

    private async Task<PreparedFile> PrepareFileAsync(ImportRun run, WorkSlot slot, string path, FileRole role, UnitClaims claimed, List<string> created, CancellationToken ct, bool sidecar = false, string? folderHint = null)
    {
        try
        {
            return await PrepareFileCoreAsync(run, slot, path, role, claimed, created, ct, sidecar, folderHint).ConfigureAwait(false);
        }
        finally
        {
            // However it ends. A photo left out before being compared went on being waited for by its own RAW, when both had
            // the same size, and the import never ended.
            run.Order.Decide(path);
        }
    }

    private async Task<PreparedFile> PrepareFileCoreAsync(ImportRun run, WorkSlot slot, string path, FileRole role, UnitClaims claimed, List<string> created, CancellationToken ct, bool sidecar, string? folderHint)
    {
        var (library, job) = (run.Library, run.Job);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return new PreparedFile(null, null, FormatFamily.Unknown, ImportItemStatus.Failed, ImportMessages.NotAvailable, null, null);
        }

        // Signature check: never trust the extension alone.
        var diag = Diagnostics;
        var header = new byte[MediaFormats.SniffLength];
        var read = 0;
        using (diag.Measure(ImportPhase.Signature))
        using (var file = File.OpenHandle(path, options: FileOptions.Asynchronous))
        {
            for (int more; read < header.Length && (more = await RandomAccess.ReadAsync(file, header.AsMemory(read), read, ct).ConfigureAwait(false)) > 0;) read += more;
        }

        var family = MediaFormats.Sniff(header.AsSpan(0, read), Path.GetExtension(path).ToLowerInvariant());
        if (!MediaFormats.SignatureMatchesExtension(family, path))
        {
            return new PreparedFile(null, null, family, ImportItemStatus.Unsupported, info.Length == 0 ? ImportMessages.Empty : ImportMessages.Unsupported, null, null);
        }

        var insideOriginals = PathSafety.IsUnder(path, library.OriginalsPath);
        var managed = job.Mode == ImportMode.CopyToLibrary || insideOriginals;
        var storedPathIfInPlace = insideOriginals ? Path.GetRelativePath(library.RootPath, path) : path;

        // Already catalogued at this exact location?
        if (!managed || insideOriginals)
        {
            AssetFile? existing;
            using (diag.Measure(ImportPhase.LookupExisting))
            {
                existing = await _assets.FindFileByStoredPathAsync(storedPathIfInPlace, ct).ConfigureAwait(false);
            }

            if (existing is not null)
            {
                return new PreparedFile(null, null, family, ImportItemStatus.AlreadyInLibrary, ImportMessages.AlreadyHere, existing.AssetId, null);
            }
        }

        MediaMetadata? metadata = null;
        if (role == FileRole.Original)
        {
            using (diag.Measure(ImportPhase.Metadata)) metadata = _metadata.Read(path, family);
        }

        string sha;
        string storedPath;
        string? target = null;
        if (managed && !insideOriginals)
        {
            var folder = folderHint ?? ManagedFolder(library, path, metadata, info);
            Directory.CreateDirectory(folder);
            string final, partial;
            using (diag.Measure(ImportPhase.CopyAndHash))
            {
                for (var attempt = 0; ; attempt++)
                {
                    final = run.NewName(folder, info.Name);
                    partial = final + PathSafety.PartialSuffix;
                    try
                    {
                        sha = await FileHashing.CopyWithHashAsync(path, partial, ct).ConfigureAwait(false);
                        break;
                    }
                    catch (IOException) when (attempt < 1000 && (File.Exists(partial) || File.Exists(final)))
                    {
                        // Another program took the name between the check and the creation: nothing was copied yet, try the
                        // next free one.
                    }
                }
            }

            diag.AddBytes(info.Length);
            created.Add(partial);
            if (!sidecar && !job.ImportDuplicates && await CheckDuplicateAsync(run, slot, path, sha, claimed, ct).ConfigureAwait(false) is { IsDuplicate: true } dup)
            {
                RollBack([partial]);
                created.Remove(partial);
                run.Copies.TryRemove(final, out _); // once its file is gone: the next photo can have the name
                return new PreparedFile(null, null, family, ImportItemStatus.Duplicate, dup.InTrash ? ImportMessages.IdenticalInTrash : ImportMessages.Identical, dup.ExistingAssetId, null);
            }

            // A crash between the copy and its registration left this very photo in the library's folder without a catalog
            // entry: use that copy instead of storing it twice.
            if (!job.ImportDuplicates)
            {
                foreach (var earlier in PathSafety.NamesBefore(final, folder, info.Name))
                {
                    // Taken last and in one step: another photo may store or take that very copy while it is being looked at,
                    // and the catalog refuses a second photo with the same file.
                    if (run.Copies.ContainsKey(earlier) || !await IsUnregisteredCopyAsync(library, earlier, info.Length, sha, ct).ConfigureAwait(false) || !run.Copies.TryAdd(earlier, true)) continue;
                    RollBack([partial]);
                    created.Remove(partial);
                    run.Copies.TryRemove(final, out _);
                    return Prepared(Path.GetRelativePath(library.RootPath, earlier), earlier);
                }
            }

            // The name is ours; only another program can have taken it meanwhile.
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(partial, final, overwrite: false);
                    break;
                }
                catch (IOException) when (File.Exists(final) && attempt < 5)
                {
                    final = run.NewName(folder, info.Name);
                }
            }

            created.Remove(partial);
            created.Add(final);
            storedPath = Path.GetRelativePath(library.RootPath, final);
            target = final;
        }
        else
        {
            using (diag.Measure(ImportPhase.Hash))
            {
                sha = await FileHashing.Sha256Async(path, ct).ConfigureAwait(false);
            }

            diag.AddBytes(info.Length);
            if (!sidecar && !job.ImportDuplicates && await CheckDuplicateAsync(run, slot, path, sha, claimed, ct).ConfigureAwait(false) is { IsDuplicate: true } dup)
            {
                return new PreparedFile(null, null, family, ImportItemStatus.Duplicate, dup.InTrash ? ImportMessages.IdenticalInTrash : ImportMessages.Identical, dup.ExistingAssetId, null);
            }

            storedPath = storedPathIfInPlace;
        }

        return Prepared(storedPath, target);

        PreparedFile Prepared(string stored, string? copy) => new(new AssetFile
        {
            Role = role,
            StorageMode = managed ? StorageMode.Managed : StorageMode.Referenced,
            StoredPath = stored,
            SizeBytes = info.Length,
            Sha256 = sha,
            FileModifiedUtc = info.LastWriteTimeUtc,
            Format = MediaFormats.FromExtension(path)?.Name ?? family.ToString(),
            IsAvailable = true,
            LastVerifiedUtc = _clock.UtcNow,
        }, metadata, family, null, null, null, copy);
    }

    private async Task<bool> IsUnregisteredCopyAsync(LibraryInfo library, string path, long length, string sha, CancellationToken ct) =>
        new FileInfo(path) is { Exists: true } existing && existing.Length == length
        && await _assets.FindFileByStoredPathAsync(Path.GetRelativePath(library.RootPath, path), ct).ConfigureAwait(false) is null
        && await FileHashing.Sha256Async(path, ct).ConfigureAwait(false) == sha;

    /// <summary>Returns the id of an asset that already owns this content, or null. Also deduplicates within the running job.</summary>
    private async Task<(bool IsDuplicate, long? ExistingAssetId, bool InTrash)> CheckDuplicateAsync(ImportRun run, WorkSlot slot, string path, string sha, UnitClaims claimed, CancellationToken ct)
    {
        if (run.Order.Before(path) is { IsCompleted: false } before)
        {
            slot.Dispose(); // the one it waits for may need the place
            await before.WaitAsync(ct).ConfigureAwait(false);
        }

        // Two identical files in the same batch: only the first one wins. Its place is taken (or found taken) before the first
        // wait of this call, so the next one of its size can go on at once.
        var claim = run.Claims.TryClaimAsync(sha, claimed, ct);
        run.Order.Decide(path);
        if (!await claim.ConfigureAwait(false)) return (true, null, false);
        using (Diagnostics.Measure(ImportPhase.DuplicateLookup))
        {
            var existing = await _assets.FindFilesByHashAsync(sha, ct).ConfigureAwait(false);
            return existing.Count > 0 ? (true, existing[0].File.AssetId, existing[0].InTrash) : (false, null, false);
        }
    }

    private (int Width, int Height) ProbeDimensions(string path, FormatFamily family)
    {
        try
        {
            using var _ = Diagnostics.Measure(ImportPhase.Dimensions);
            return _renderer.ProbeSize(path, family) ?? (0, 0);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not probe dimensions of {File}", Path.GetFileName(path));
            return (0, 0);
        }
    }

    /// <summary>
    /// Half copies of the run that was cut short. They reserve their file name, so the photos were stored again as "(1)".
    /// Nobody else writes them: there is one import at a time and the library is locked to this app.
    /// </summary>
    private void RemoveHalfCopies(LibraryInfo library)
    {
        if (!Directory.Exists(library.OriginalsPath)) return;
        RollBack(Directory.EnumerateFiles(library.OriginalsPath, "*" + PathSafety.PartialSuffix, new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }));
    }

    private void RollBack(IEnumerable<string> created)
    {
        foreach (var path in created.ToList())
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch (IOException ex)
            {
                _logger.LogWarning(ex, "Could not remove an incomplete copy; library verification will report it");
            }
            catch (UnauthorizedAccessException ex)
            {
                _logger.LogWarning(ex, "Could not remove an incomplete copy; library verification will report it");
            }
        }
    }

    /// <summary>Collects item updates from parallel workers and writes them in one transaction per batch.</summary>
    private sealed class ItemBatch(IImportJobRepository jobs, int size)
    {
        private readonly Lock _lock = new();
        private readonly SemaphoreSlim _writer = new(1, 1);
        private List<ImportItemUpdate> _items = [];

        public void Add(ImportItemUpdate update)
        {
            lock (_lock) _items.Add(update);
        }

        public Task FlushIfFullAsync()
        {
            lock (_lock)
            {
                if (_items.Count < size) return Task.CompletedTask;
            }

            return FlushAsync();
        }

        public async Task FlushAsync()
        {
            await _writer.WaitAsync().ConfigureAwait(false);
            try
            {
                List<ImportItemUpdate> batch;
                lock (_lock)
                {
                    if (_items.Count == 0) return;
                    (batch, _items) = (_items, []);
                }

                await jobs.UpdateItemsAsync(batch, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                _writer.Release();
            }
        }
    }

    private sealed class Counters
    {
        private int _processed, _imported, _duplicates, _skipped, _failed;

        public Counters(IReadOnlyList<ImportItem> items)
        {
            Total = items.Count;
            foreach (var item in items.Where(i => i.Status != ImportItemStatus.Pending)) Record(item.Status);
            ProcessedAtStart = _processed;
        }

        public int Total { get; }
        public int ProcessedAtStart { get; }
        public int Processed => Volatile.Read(ref _processed);
        public int Imported => Volatile.Read(ref _imported);
        public int Duplicates => Volatile.Read(ref _duplicates);
        public int Skipped => Volatile.Read(ref _skipped);
        public int Failed => Volatile.Read(ref _failed);

        public void Record(ImportItemStatus status)
        {
            Interlocked.Increment(ref _processed);
            switch (status)
            {
                case ImportItemStatus.Imported or ImportItemStatus.Attached: Interlocked.Increment(ref _imported); break;
                case ImportItemStatus.Duplicate or ImportItemStatus.AlreadyInLibrary: Interlocked.Increment(ref _duplicates); break;
                case ImportItemStatus.Unsupported or ImportItemStatus.Skipped: Interlocked.Increment(ref _skipped); break;
                case ImportItemStatus.Failed: Interlocked.Increment(ref _failed); break;
            }
        }
    }
}
