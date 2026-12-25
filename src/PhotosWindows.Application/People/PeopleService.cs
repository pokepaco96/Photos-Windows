using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.People;

public sealed record FaceAnalysisProgress(int Done, int Total, int FacesFound, int Failed);

public sealed record FaceAnalysisResult(int Analyzed, int Failed, int FacesFound, bool Cancelled);

/// <summary>
/// People: opt-in, local face detection and grouping. Nothing runs until the user enables it for the library and
/// the models are installed. Photos are decoded at a reduced size, never modified; descriptors stay in the catalog.
/// Logs record counts and error types only: never faces, descriptors, boxes or file contents.
/// </summary>
public sealed class PeopleService
{
    public const string EnabledKey = "people.enabled";
    public const string ConsentKey = "people.consent_utc";

    /// <summary>Long side used to decode photos for analysis (enough for faces down to ~25 px in the photo).</summary>
    public const int AnalysisLongSide = 1600;

    private const int FaceThumbnailSize = 192;

    private readonly IPeopleRepository _people;
    private readonly IAssetRepository _assets;
    private readonly IImageRenderer _renderer;
    private readonly IFaceDetector? _detector;
    private readonly IFaceEmbedder? _embedder;
    private readonly ILibraryContext _context;
    private readonly IClock _clock;
    private readonly ISettingsStore _settings;
    private readonly ILogger<PeopleService> _logger;
    private readonly SemaphoreSlim _thumbnailGate = new(2);

    public PeopleService(IPeopleRepository people, IAssetRepository assets, IImageRenderer renderer, IEnumerable<IFaceDetector> detectors, IEnumerable<IFaceEmbedder> embedders,
        ILibraryContext context, IClock clock, ISettingsStore settings, ILogger<PeopleService> logger)
    {
        _people = people;
        _assets = assets;
        _renderer = renderer;
        _detector = detectors.FirstOrDefault();
        _embedder = embedders.FirstOrDefault();
        _context = context;
        _clock = clock;
        _settings = settings;
        _logger = logger;
    }

    /// <summary>Raised after groups, names or analysis results change.</summary>
    public event EventHandler? Changed;

    public ClusteringOptions Clustering { get; set; } = new();

    /// <summary>True when a detector and an embedder are installed and loadable.</summary>
    public bool ModelsReady => _detector?.IsReady == true && _embedder?.IsReady == true;

    /// <summary>Stored with every result: a different value means the photo must be analysed again.</summary>
    public string ModelVersion => _detector is null || _embedder is null ? "none" : $"{_detector.ModelId}+{_embedder.ModelId}";

    public async Task<bool> IsEnabledAsync(CancellationToken cancellationToken) =>
        _context.Current is not null && await _people.GetSettingAsync(EnabledKey, cancellationToken).ConfigureAwait(false) == "1";

    /// <summary>Enables People for the open library; the caller has shown the explanation and the user accepted it.</summary>
    public async Task EnableAsync(CancellationToken cancellationToken)
    {
        await _people.SetSettingAsync(EnabledKey, "1", cancellationToken).ConfigureAwait(false);
        await _people.SetSettingAsync(ConsentKey, _clock.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture), cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Stops using People for the library. Existing data is kept until the user deletes it.</summary>
    public async Task DisableAsync(CancellationToken cancellationToken)
    {
        await _people.SetSettingAsync(EnabledKey, null, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task<FaceAnalysisStats> GetStatsAsync(CancellationToken cancellationToken) => _people.GetStatsAsync(ModelVersion, cancellationToken);

    /// <summary>
    /// Analyses photos without a result for the current models (all, or <paramref name="onlyAssets"/>), then groups the
    /// faces. Resumable: each photo's result is stored as soon as it is known, so a later call continues where this one
    /// stopped. Cancelling keeps what was done and still groups it.
    /// </summary>
    public async Task<FaceAnalysisResult> AnalyzeAsync(IReadOnlyCollection<long>? onlyAssets, IProgress<FaceAnalysisProgress>? progress, CancellationToken cancellationToken)
    {
        if (!ModelsReady) throw new InvalidOperationException("The face models are not installed.").Because(UserError.ModelMissing);
        if (!await IsEnabledAsync(cancellationToken).ConfigureAwait(false)) throw new InvalidOperationException("People is not enabled for this library.");

        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library); // the whole job stays in this library, whatever is opened meanwhile
        var version = ModelVersion;
        var todo = await _people.GetAssetsToAnalyzeAsync(version, int.MaxValue, onlyAssets, cancellationToken).ConfigureAwait(false);
        var workers = Math.Clamp(_settings.Load().MaxBackgroundWorkers, 1, 2);
        int done = 0, failed = 0, faces = 0;
        var cancelled = false;
        progress?.Report(new FaceAnalysisProgress(0, todo.Count, 0, 0));
        _logger.LogInformation("Face analysis started: {Count} photo(s), {Workers} worker(s).", todo.Count, workers);

        try
        {
            await Parallel.ForEachAsync(todo, new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = cancellationToken }, async (assetId, ct) =>
            {
                var found = await AnalyzeOneAsync(library, assetId, version, ct).ConfigureAwait(false);
                if (found < 0) Interlocked.Increment(ref failed);
                else Interlocked.Add(ref faces, found);
                var d = Interlocked.Increment(ref done);
                progress?.Report(new FaceAnalysisProgress(d, todo.Count, Volatile.Read(ref faces), Volatile.Read(ref failed)));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            cancelled = true;
        }

        await RegroupAsync(CancellationToken.None).ConfigureAwait(false);
        await CleanCropsAsync(library).ConfigureAwait(false);
        _logger.LogInformation("Face analysis {Outcome}: {Done}/{Total} photo(s), {Faces} face(s), {Failed} failed.",
            cancelled ? "cancelled" : "finished", done, todo.Count, faces, failed);
        Changed?.Invoke(this, EventArgs.Empty);
        if (cancelled) cancellationToken.ThrowIfCancellationRequested();
        return new FaceAnalysisResult(done - failed, failed, faces, cancelled);
    }

    /// <summary>Returns the number of faces found, or -1 when the photo could not be analysed.</summary>
    private async Task<int> AnalyzeOneAsync(LibraryInfo library, long assetId, string version, CancellationToken cancellationToken)
    {
        var file = await _assets.GetOriginalFileAsync(assetId, cancellationToken).ConfigureAwait(false);
        if (file is null) return -1;
        var path = library.Resolve(file);
        if (!File.Exists(path))
        {
            // Not the fault of the photo: with its disk away, all of them were marked as failed and never looked at again.
            await _assets.UpdateFileAvailabilityAsync(file.Id, false, _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            return -1;
        }

        try
        {
            var family = MediaFormats.FromExtension(path)?.Family ?? FormatFamily.Unknown;
            var image = await DecodeAsync(path, family, cancellationToken).ConfigureAwait(false);
            var detections = await _detector!.DetectAsync(image, cancellationToken).ConfigureAwait(false);
            var stored = new List<NewFace>(detections.Count);
            foreach (var detection in detections)
            {
                var embedding = await _embedder!.EmbedAsync(image, detection, cancellationToken).ConfigureAwait(false);
                stored.Add(new NewFace(detection.Box.Clamp(), detection.Score, FaceClustering.Normalize(embedding)));
            }

            await _people.SaveAnalysisAsync(assetId, version, FaceAnalysisState.Analyzed, stored, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
            return stored.Count;
        }
        catch (Exception ex) when (ex is MediaDecodeException or IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException)
        {
            // The error type only: the message could contain a path.
            _logger.LogWarning("Face analysis failed for asset {AssetId}: {Error}.", assetId, ex.GetType().Name);
            await _people.SaveAnalysisAsync(assetId, version, FaceAnalysisState.Failed, [], _clock.UtcNow, CancellationToken.None).ConfigureAwait(false);
            return -1;
        }
    }

    private async Task<RasterImage> DecodeAsync(string path, FormatFamily family, CancellationToken cancellationToken)
    {
        try
        {
            Task<RasterImage> decoding;
            using (HeavyDecodeGate.Use(DecodePriority.Background)) decoding = _renderer.DecodeOrientedAsync(path, family, AnalysisLongSide, cancellationToken);
            return await decoding.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or MediaDecodeException))
        {
            // Whatever a codec throws is about this photo: the others go on.
            throw new MediaDecodeException("The photo could not be read.", ex);
        }
    }

    /// <summary>Groups faces that are not in a group yet. User decisions are never changed.</summary>
    public async Task RegroupAsync(CancellationToken cancellationToken)
    {
        var vectors = await _people.GetVectorsAsync(ModelVersion, cancellationToken).ConfigureAwait(false);
        var plan = FaceClustering.Plan(vectors, Clustering);
        await _people.ApplyAssignmentsAsync(plan, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<Person>> GetPeopleAsync(CancellationToken cancellationToken) => _people.GetPeopleAsync(cancellationToken);

    public Task<Person?> GetPersonAsync(long personId, CancellationToken cancellationToken) => _people.GetPersonAsync(personId, cancellationToken);

    public Task<IReadOnlyList<Face>> GetFacesOfPersonAsync(long personId, CancellationToken cancellationToken) => _people.GetFacesOfPersonAsync(personId, cancellationToken);

    public Task<IReadOnlyList<Face>> GetUngroupedFacesAsync(int limit, CancellationToken cancellationToken) => _people.GetUngroupedFacesAsync(limit, cancellationToken);

    public Task<IReadOnlyList<Face>> GetFacesOfAssetAsync(long assetId, CancellationToken cancellationToken) => _people.GetFacesOfAssetAsync(assetId, cancellationToken);

    public Task<bool> IsExcludedAsync(long assetId, CancellationToken cancellationToken) => _people.IsExcludedAsync(assetId, cancellationToken);

    public Task RenameAsync(long personId, string? name, CancellationToken cancellationToken) =>
        NotifyAsync(_people.RenameAsync(personId, name, _clock.UtcNow, cancellationToken));

    public Task MergeAsync(IReadOnlyCollection<long> sourcePersonIds, long targetPersonId, CancellationToken cancellationToken) =>
        NotifyAsync(_people.MergeAsync(sourcePersonIds, targetPersonId, _clock.UtcNow, cancellationToken));

    /// <summary>Splits faces out of their group into another group (or a new one when <paramref name="targetPersonId"/> is null).</summary>
    public async Task<long> MoveFacesAsync(IReadOnlyCollection<long> faceIds, long? targetPersonId, CancellationToken cancellationToken)
    {
        var id = await _people.MoveFacesAsync(faceIds, targetPersonId, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
        return id;
    }

    public Task IgnoreFacesAsync(IReadOnlyCollection<long> faceIds, CancellationToken cancellationToken) =>
        NotifyAsync(_people.IgnoreFacesAsync(faceIds, cancellationToken));

    public Task SetCoverAsync(long personId, long faceId, CancellationToken cancellationToken) =>
        NotifyAsync(_people.SetCoverAsync(personId, faceId, cancellationToken));

    /// <summary>Deletes the group with its faces and descriptors; photos are kept.</summary>
    public async Task DeletePersonAsync(long personId, CancellationToken cancellationToken)
    {
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        await _people.DeletePersonAsync(personId, cancellationToken).ConfigureAwait(false);
        await CleanCropsAsync(library).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Excludes photos from People: their faces and descriptors are deleted and they are not analysed again.</summary>
    public async Task ExcludeAsync(IReadOnlyCollection<long> assetIds, CancellationToken cancellationToken)
    {
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        await _people.ExcludeAssetsAsync(assetIds, _clock.UtcNow, cancellationToken).ConfigureAwait(false);
        await CleanCropsAsync(library).ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public Task IncludeAsync(IReadOnlyCollection<long> assetIds, CancellationToken cancellationToken) =>
        NotifyAsync(_people.IncludeAssetsAsync(assetIds, cancellationToken));

    /// <summary>Marks photos (all when null) to be analysed again; names and corrections are kept for the same faces.</summary>
    public Task ResetAnalysisAsync(IReadOnlyCollection<long>? assetIds, CancellationToken cancellationToken) =>
        NotifyAsync(_people.ResetAnalysisAsync(assetIds, cancellationToken));

    /// <summary>
    /// Deletes every face, descriptor, group, name and analysis result of the library, and the face thumbnails.
    /// Photos, albums and the rest of the catalog are not touched. People is disabled afterwards.
    /// </summary>
    public async Task DeleteAllDataAsync(CancellationToken cancellationToken)
    {
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        await _people.DeleteAllAsync(cancellationToken).ConfigureAwait(false);
        await _people.SetSettingAsync(EnabledKey, null, cancellationToken).ConfigureAwait(false);
        await CleanCropsAsync(library).ConfigureAwait(false);
        _logger.LogInformation("All face data of the library was deleted.");
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>A square crop around the face, cached in the library's (disposable) cache folder.</summary>
    public async Task<string?> GetFaceThumbnailAsync(long faceId, CancellationToken cancellationToken)
    {
        if (_context.Current is not { } library) return null;
        using var pin = _context.Pin(library);
        if (await _people.GetFaceAsync(faceId, cancellationToken).ConfigureAwait(false) is not { } face) return null;
        if (await _assets.GetAsync(face.AssetId, cancellationToken).ConfigureAwait(false) is not { } photo) return null;
        var path = CropPath(library, photo.Uid, face.Box);
        if (File.Exists(path)) return path;

        // Unique: the same face can be asked for from two places at once.
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        await _thumbnailGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (File.Exists(path)) return path;
            var file = await _assets.GetOriginalFileAsync(face.AssetId, cancellationToken).ConfigureAwait(false);
            if (file is null) return null;
            var family = MediaFormats.FromExtension(file.StoredPath)?.Family ?? FormatFamily.Unknown;
            var image = await _renderer.DecodeOrientedAsync(library.Resolve(file), family, 1024, cancellationToken).ConfigureAwait(false);
            var crop = CropSquare(image, face.Box, margin: 0.35f);
            var rendered = await _renderer.RenderAsync(crop, EditRecipe.Identity, FaceThumbnailSize, EncodeOptions.ThumbnailJpeg, cancellationToken).ConfigureAwait(false);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllBytesAsync(temp, rendered.Encoded, cancellationToken).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        catch (Exception ex) when (ex is MediaDecodeException or IOException or UnauthorizedAccessException)
        {
            DeleteFile(temp);
            if (File.Exists(path)) return path; // the other one was quicker, and somebody has it open already
            _logger.LogWarning("Face thumbnail failed for face {FaceId}: {Error}.", faceId, ex.GetType().Name);
            return null;
        }
        finally
        {
            _thumbnailGate.Release();
        }
    }

    /// <summary>Copies a square region around <paramref name="box"/> (plus a margin), clipped to the image.</summary>
    public static RasterImage CropSquare(RasterImage image, FaceBox box, float margin)
    {
        var cx = (box.X + box.Width / 2) * image.Width;
        var cy = (box.Y + box.Height / 2) * image.Height;
        var side = Math.Max(box.Width * image.Width, box.Height * image.Height) * (1 + 2 * margin);
        var most = Math.Min(image.Width, image.Height);
        side = Math.Clamp(side, Math.Min(8, most), most);
        var x = (int)Math.Clamp(Math.Round(cx - side / 2), 0, image.Width - side);
        var y = (int)Math.Clamp(Math.Round(cy - side / 2), 0, image.Height - side);
        var size = (int)side;
        var pixels = new byte[size * size * 4];
        for (var row = 0; row < size; row++)
        {
            Buffer.BlockCopy(image.Pixels, ((y + row) * image.Width + x) * 4, pixels, row * size * 4, size * 4);
        }

        return new RasterImage(size, size, pixels);
    }

    /// <summary>
    /// Named after the photo and the place in it, not after the number of the face: SQLite gives the numbers of deleted faces
    /// again, and a new face then showed the picture of an old one.
    /// </summary>
    private static string CropPath(LibraryInfo library, Guid photo, FaceBox box) => Path.Combine(library.FacesPath, photo.ToString("N"),
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{box.X * 10_000:0}_{box.Y * 10_000:0}_{box.Width * 10_000:0}_{box.Height * 10_000:0}.jpg"));

    /// <summary>
    /// Deletes the pictures of faces that are not in the catalogue any more, whatever took them out of it. One in use is tried
    /// again for a moment: they are the last thing left of a face the user asked to forget.
    /// </summary>
    private async Task CleanCropsAsync(LibraryInfo library)
    {
        if (!Directory.Exists(library.FacesPath)) return;
        var wanted = (await _people.GetFacePlacesAsync(CancellationToken.None).ConfigureAwait(false)).Select(f => CropPath(library, f.Photo, f.Box)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var attempt = 0; ; attempt++)
        {
            var left = Directory.EnumerateFiles(library.FacesPath, "*", SearchOption.AllDirectories).ToList().Count(f => !wanted.Contains(f) && !DeleteFile(f));
            if (left == 0) break;
            if (attempt == 10)
            {
                _logger.LogWarning("{Count} face picture(s) in use could not be deleted now.", left);
                break;
            }

            await Task.Delay(200).ConfigureAwait(false);
        }

        foreach (var folder in Directory.EnumerateDirectories(library.FacesPath).Append(library.FacesPath).ToList())
        {
            try
            {
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug("An empty folder of faces stays: {Error}.", ex.GetType().Name);
            }
        }
    }

    private static bool DeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private async Task NotifyAsync(Task work)
    {
        await work.ConfigureAwait(false);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
