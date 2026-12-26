using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Export;

public enum ExportKind
{
    /// <summary>Byte-for-byte copy of the original (plus RAW/motion companions when requested).</summary>
    Original = 0,

    /// <summary>Rendered with the current edits.</summary>
    Edited = 1,
}

public sealed record ExportOptions
{
    public ExportKind Kind { get; init; } = ExportKind.Edited;
    public OutputFormat Format { get; init; } = OutputFormat.Jpeg;
    public int Quality { get; init; } = 92;
    /// <summary>Null keeps the full resolution.</summary>
    public int? MaxLongSide { get; init; }
    /// <summary>Write capture date and camera data (JPEG only).</summary>
    public bool IncludeMetadata { get; init; } = true;
    /// <summary>Write GPS coordinates (JPEG only). Off by default for privacy.</summary>
    public bool IncludeLocation { get; init; }
    /// <summary>Write title, description, keywords and rating as XMP (JPEG only).</summary>
    public bool IncludeDescriptive { get; init; } = true;
    public bool IncludeCompanions { get; init; } = true;
    /// <summary>Start even if the estimated size does not fit.</summary>
    public bool AllowLowSpace { get; init; }
}

public sealed record ExportProgress(int Total, int Done, string? Current);

/// <param name="AssetId">The photo.</param>
/// <param name="OutputPaths">The files written.</param>
/// <param name="Cause">Why it could not be exported; null when it was.</param>
public sealed record ExportItemResult(long AssetId, IReadOnlyList<string> OutputPaths, Exception? Cause)
{
    public string? Error => Cause?.Message;
}

/// <summary>Exports originals or edited renders. Never overwrites an existing file and never modifies originals.</summary>
public sealed class ExportService
{
    private readonly ILibraryContext _context;
    private readonly IAssetRepository _assets;
    private readonly IKeywordRepository _keywords;
    private readonly IEditRepository _edits;
    private readonly IImageRenderer _renderer;
    private readonly ILogger<ExportService> _logger;
    private readonly Backup.IVolumeInspector _volumes;

    public ExportService(ILibraryContext context, IAssetRepository assets, IKeywordRepository keywords, IEditRepository edits, IImageRenderer renderer, Backup.IVolumeInspector volumes, ILogger<ExportService> logger)
    {
        _volumes = volumes;
        _context = context;
        _assets = assets;
        _keywords = keywords;
        _edits = edits;
        _renderer = renderer;
        _logger = logger;
    }

    public async Task<IReadOnlyList<ExportItemResult>> ExportAsync(IReadOnlyList<long> assetIds, string destinationFolder, ExportOptions options, IProgress<ExportProgress>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(options);
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library); // the whole job stays in this library, whatever is opened meanwhile
        var destination = Path.GetFullPath(destinationFolder);
        if (PathSafety.IsUnder(destination, library.RootPath))
        {
            throw new ArgumentException("Choose a folder outside the library to export to.", nameof(destinationFolder)).Because(UserError.ExportInsideLibrary);
        }

        if (!options.AllowLowSpace) DiskSpace.Ensure(_volumes, destination, await EstimateAsync(library, assetIds, options, ct).ConfigureAwait(false));
        Directory.CreateDirectory(destination);

        // Photos are prepared several at a time and get their names in the order they were asked for, so the result is the one
        // of doing them one by one: of two "IMG_1.jpg", the first in the list never ends up as "IMG_1 (2).jpg".
        var results = new ExportItemResult?[assetIds.Count];
        var prepared = new Prepared?[assetIds.Count];
        var memory = MemoryBudget.ForThisPc();
        var copying = new MemoryBudget(32L << 20); // photos several at a time; videos one after another, as disks like it
        var turn = new Lock();
        var next = 0;
        progress?.Report(new ExportProgress(assetIds.Count, 0, null));
        try
        {
            await Parallel.ForAsync(0, assetIds.Count, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = ct }, async (i, token) =>
            {
                var item = await PrepareAsync(library, assetIds[i], destination, options, memory, copying, token).ConfigureAwait(false);
                lock (turn)
                {
                    prepared[i] = item;
                    while (next < prepared.Length && prepared[next] is { } done)
                    {
                        results[next] = Finish(assetIds[next], done, destination);
                        prepared[next++] = null;
                        progress?.Report(new ExportProgress(assetIds.Count, next, done.Name));
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (DiskSpace.IsFull(ex))
        {
            throw new InsufficientSpaceException(0, _volumes.FreeBytes(destination) ?? 0, ex); // the rest would fail too
        }
        finally
        {
            // Cancelled, or the disk is full: what was waiting for its turn is not left half named.
            foreach (var file in prepared.Where(p => p is not null).SelectMany(p => p!.Files)) FileHashing.TryDelete(file.Partial);
        }

        progress?.Report(new ExportProgress(assetIds.Count, assetIds.Count, null));
        return results!;
    }

    /// <summary>How many photos are prepared at once; the memory they need can make it fewer.</summary>
    internal int Parallelism { get; set; } = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);

    /// <summary>What is already in the destination folder, waiting for its final name.</summary>
    private sealed record Prepared(string? Name, IReadOnlyList<(string Partial, string FileName)> Files, Exception? Failure);

    private async Task<Prepared> PrepareAsync(LibraryInfo library, long id, string destination, ExportOptions options, MemoryBudget memory, MemoryBudget copying, CancellationToken ct)
    {
        string? name = null;
        try
        {
            var asset = await _assets.GetAsync(id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The item no longer exists.").Because(UserError.PhotoGone);
            name = asset.FileName;
            if (options.Kind == ExportKind.Original || asset.MediaType == MediaType.Video)
            {
                using var place = await copying.EnterAsync(asset.FileSize, ct).ConfigureAwait(false);
                return new Prepared(name, await CopyOriginalAsync(library, asset, destination, options.IncludeCompanions, ct).ConfigureAwait(false), null);
            }

            // The photo as it is, turned and retouched, and its new file: about three times its pixels.
            using var room = await memory.EnterAsync((long)asset.PixelWidth * asset.PixelHeight * 4 * 3, ct).ConfigureAwait(false);
            return new Prepared(name, [await RenderEditedAsync(library, asset, destination, options, ct).ConfigureAwait(false)], null);
        }
        catch (Exception ex) when (!DiskSpace.IsFull(ex) && ex is IOException or UnauthorizedAccessException or MediaDecodeException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(ex, "Export failed for asset {Id}", id);
            return new Prepared(name, [], ex);
        }
    }

    private ExportItemResult Finish(long id, Prepared item, string destination)
    {
        if (item.Failure is { } failure) return new ExportItemResult(id, [], failure);
        var outputs = new List<string>();
        try
        {
            foreach (var (partial, fileName) in item.Files)
            {
                var target = PathSafety.UniquePath(destination, fileName);
                File.Move(partial, target, overwrite: false);
                outputs.Add(target);
            }

            return new ExportItemResult(id, outputs, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (partial, _) in item.Files) FileHashing.TryDelete(partial);
            _logger.LogWarning(ex, "Export failed for asset {Id}", id);
            return new ExportItemResult(id, outputs, ex);
        }
    }

    private static string PartialPath(string destination) => Path.Combine(destination, $"{Guid.NewGuid():N}{PathSafety.PartialSuffix}");

    /// <summary>Bytes the export will take: exact for copies, a typical size per pixel for new files.</summary>
    private async Task<long> EstimateAsync(LibraryInfo library, IReadOnlyList<long> assetIds, ExportOptions options, CancellationToken ct)
    {
        var assets = await _assets.GetManyAsync(assetIds, ct).ConfigureAwait(false);
        var copied = assets.Where(a => options.Kind == ExportKind.Original || a.MediaType == MediaType.Video).Select(a => a.Id).ToHashSet();
        long total = 0;
        if (copied.Count > 0)
        {
            var files = await _assets.GetFilesOfAsync(copied, ct).ConfigureAwait(false);
            total = files.Where(f => f.Role == FileRole.Original || options.IncludeCompanions).Sum(f => f.SizeBytes);
        }

        var bytesPerPixel = options.Format switch { OutputFormat.Png => 2.0, OutputFormat.WebP => 0.25, _ => 0.4 };
        foreach (var a in assets.Where(a => !copied.Contains(a.Id)))
        {
            double w = a.PixelWidth, h = a.PixelHeight;
            var scale = options.MaxLongSide is { } max && Math.Max(w, h) > max ? max / Math.Max(w, h) : 1;
            total += (long)(w * h * scale * scale * bytesPerPixel);
        }

        return total;
    }

    private async Task<IReadOnlyList<(string Partial, string FileName)>> CopyOriginalAsync(LibraryInfo library, Asset asset, string destination, bool companions, CancellationToken ct)
    {
        var files = await _assets.GetFilesAsync(asset.Id, ct).ConfigureAwait(false);
        var selected = files.Where(f => f.Role == FileRole.Original || (companions && f.Role != FileRole.Original)).ToList();
        var copies = new List<(string, string)>();
        try
        {
            foreach (var file in selected)
            {
                var source = library.Resolve(file);
                if (!File.Exists(source))
                {
                    if (file.Role == FileRole.Original) throw new IOException("The original file is not available (moved, deleted or on a disconnected drive).").Because(UserError.OriginalMissing);
                    continue;
                }

                var partial = PartialPath(destination);
                await FileHashing.CopyWithHashAsync(source, partial, ct).ConfigureAwait(false);
                copies.Add((partial, Path.GetFileName(source)));
            }

            return copies;
        }
        catch
        {
            foreach (var (partial, _) in copies) FileHashing.TryDelete(partial);
            throw;
        }
    }

    private async Task<(string Partial, string FileName)> RenderEditedAsync(LibraryInfo library, Asset asset, string destination, ExportOptions options, CancellationToken ct)
    {
        var file = await _assets.GetOriginalFileAsync(asset.Id, ct).ConfigureAwait(false) ?? throw new InvalidOperationException("The item has no original file.").Because(UserError.OriginalMissing);
        var source = library.Resolve(file);
        if (!File.Exists(source)) throw new IOException("The original file is not available (moved, deleted or on a disconnected drive).").Because(UserError.OriginalMissing);
        var recipe = (await _edits.GetAsync(asset.Id, ct).ConfigureAwait(false))?.Recipe ?? EditRecipe.Identity;
        var family = MediaFormats.FromExtension(source)?.Family ?? FormatFamily.Unknown;
        var encode = new EncodeOptions(options.Format, options.Quality);
        var rendered = await _renderer.RenderAsync(source, family, recipe, options.MaxLongSide, encode, ct).ConfigureAwait(false);

        var bytes = rendered.Encoded;
        if (options.Format == OutputFormat.Jpeg)
        {
            if (options.IncludeMetadata || options.IncludeDescriptive)
            {
                var keywords = options.IncludeDescriptive ? await _keywords.GetForAssetAsync(asset.Id, ct).ConfigureAwait(false) : [];
                var metadata = new ExportMetadata(
                    options.IncludeMetadata ? asset.CaptureDate : null,
                    options.IncludeMetadata ? asset.Camera : CameraInfo.Empty,
                    options.IncludeLocation ? asset.Location : null,
                    rendered.Width,
                    rendered.Height,
                    options.IncludeDescriptive ? asset.Title : null,
                    options.IncludeDescriptive ? asset.Description : null,
                    keywords,
                    options.IncludeDescriptive ? asset.Rating : 0);
                bytes = JpegMetadataWriter.Inject(bytes, metadata, options.IncludeLocation, options.IncludeDescriptive);
            }
            else
            {
                bytes = JpegMetadataWriter.StripMetadata(bytes);
            }
        }

        var partial = PartialPath(destination);
        try
        {
            await File.WriteAllBytesAsync(partial, bytes, ct).ConfigureAwait(false);
        }
        catch
        {
            FileHashing.TryDelete(partial);
            throw;
        }

        return (partial, Path.GetFileNameWithoutExtension(asset.FileName) + encode.FileExtension);
    }
}
