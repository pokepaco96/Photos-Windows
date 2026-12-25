using Microsoft.Extensions.Logging;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Thumbnails;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Organization;

public sealed record PlannedFileDeletion(long AssetId, string AbsolutePath, StorageMode StorageMode, FileRole Role, long SizeBytes, bool WillDelete);

/// <summary>What a permanent deletion will do, shown to the user before confirming.</summary>
public sealed record DeletionPlan(IReadOnlyList<long> AssetIds, IReadOnlyList<PlannedFileDeletion> Files, bool IncludeReferencedFiles, bool FilesAreRecoverable)
{
    public int PhysicalFileCount => Files.Count(f => f.WillDelete);
    public long PhysicalBytes => Files.Where(f => f.WillDelete).Sum(f => f.SizeBytes);
    public int KeptReferencedFiles => Files.Count(f => !f.WillDelete);
}

/// <summary>A file that stays on the disk although its photo is no longer in the library.</summary>
public sealed record DeletionError(string Path, Exception Cause);

public sealed record DeletionResult(int AssetsRemoved, int FilesDeleted, IReadOnlyList<DeletionError> Errors);

/// <summary>
/// Albums, keywords, favourites, hidden items and the deletion lifecycle:
/// Hide → only hidden from normal views; Move to Recently Deleted → logical trash, recoverable;
/// Delete permanently → explicit, previewed: managed copies are deleted, referenced originals are kept
/// unless the user explicitly opts in for that batch.
/// </summary>
public sealed class OrganizationService
{
    private readonly ILibraryContext _context;
    private readonly IAssetRepository _assets;
    private readonly IAlbumRepository _albums;
    private readonly IKeywordRepository _keywords;
    private readonly IFileDeleter _deleter;
    private readonly ThumbnailService _thumbnails;
    private readonly IClock _clock;
    private readonly UndoHistory _undo;
    private readonly ILogger<OrganizationService> _logger;

    public OrganizationService(ILibraryContext context, IAssetRepository assets, IAlbumRepository albums, IKeywordRepository keywords, IFileDeleter deleter, ThumbnailService thumbnails, IClock clock, UndoHistory undo, ILogger<OrganizationService> logger)
    {
        _undo = undo;
        _context = context;
        _assets = assets;
        _albums = albums;
        _keywords = keywords;
        _deleter = deleter;
        _thumbnails = thumbnails;
        _clock = clock;
        _logger = logger;
    }

    /// <summary>Raised after any change that affects what grids show.</summary>
    public event EventHandler? LibraryContentChanged;

    private void Changed() => LibraryContentChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>For what changes the catalogue elsewhere: the grids, the memories and the counts are made again.</summary>
    public void NotifyChanged() => Changed();

    /// <summary>Tells everybody about a change already made and remembers how to take it back.</summary>
    private void Done(LibraryInfo library, UndoableKind kind, IReadOnlyList<long> changed, Func<CancellationToken, Task<int>> revert)
    {
        Changed();
        _undo.Add(new UndoableChange(kind, changed), library, async ct =>
        {
            var count = await revert(ct).ConfigureAwait(false);
            if (count > 0) Changed();
            return count;
        });
    }

    // ---- Flags ----
    public async Task SetFavoriteAsync(IReadOnlyCollection<long> ids, bool favorite, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var changed = await _assets.SetFavoriteAsync(ids, favorite, ct).ConfigureAwait(false);
        Done(library, favorite ? UndoableKind.Favorite : UndoableKind.Unfavorite, changed,
            async c => (await _assets.SetFavoriteAsync(changed, !favorite, c).ConfigureAwait(false)).Count);
    }

    public async Task SetHiddenAsync(IReadOnlyCollection<long> ids, bool hidden, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var changed = await _assets.SetHiddenAsync(ids, hidden, ct).ConfigureAwait(false);
        Done(library, hidden ? UndoableKind.Hide : UndoableKind.Unhide, changed,
            async c => (await _assets.SetHiddenAsync(changed, !hidden, c).ConfigureAwait(false)).Count);
    }

    public async Task MoveToTrashAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var changed = await _assets.MoveToTrashAsync(ids, _clock.UtcNow, ct).ConfigureAwait(false);
        Done(library, UndoableKind.Trash, changed, async c => (await _assets.RestoreFromTrashAsync(changed, c).ConfigureAwait(false)).Count);
    }

    public async Task RestoreAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var changed = await _assets.RestoreFromTrashAsync(ids, ct).ConfigureAwait(false);
        Done(library, UndoableKind.Restore, changed.Select(a => a.Id).ToList(), c => _assets.ReturnToTrashAsync(changed, c));
    }

    public async Task<DeletionPlan> PlanPermanentDeletionAsync(IReadOnlyCollection<long> ids, bool includeReferencedFiles, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var files = new List<PlannedFileDeletion>();
        foreach (var f in await _assets.GetFilesOfAsync(ids, ct).ConfigureAwait(false))
        {
            var willDelete = f.StorageMode == StorageMode.Managed || includeReferencedFiles;
            files.Add(new PlannedFileDeletion(f.AssetId, library.Resolve(f), f.StorageMode, f.Role, f.SizeBytes, willDelete));
        }

        return new DeletionPlan(ids.ToList(), files, includeReferencedFiles, _deleter.IsRecoverable);
    }

    /// <summary>Executes a plan produced by <see cref="PlanPermanentDeletionAsync"/>. Only trashed assets are deleted.</summary>
    public async Task<DeletionResult> DeletePermanentlyAsync(DeletionPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var library = _context.RequireCurrent();
        using var pin = _context.Pin(library);
        var assets = await _assets.GetManyAsync(plan.AssetIds, ct).ConfigureAwait(false);
        var trashed = assets.Where(a => a.IsInTrash).ToList();
        if (trashed.Count != assets.Count)
        {
            throw new InvalidOperationException("Only items in Recently Deleted can be deleted permanently.");
        }

        var removedFiles = await _assets.RemoveFromCatalogAsync(trashed.Select(a => a.Id).ToList(), ct).ConfigureAwait(false);
        var errors = new List<DeletionError>();
        var deleted = 0;
        // Looked up by asset: searching the whole plan for every file was quadratic when emptying a big trash.
        var plannedByAsset = plan.Files.Where(p => p.WillDelete).ToLookup(p => p.AssetId);
        foreach (var file in removedFiles)
        {
            var path = library.Resolve(file);
            if (!plannedByAsset[file.AssetId].Any(p => string.Equals(p.AbsolutePath, path, StringComparison.OrdinalIgnoreCase))) continue;
            // Defence in depth: managed deletions must stay inside the library's originals folder.
            if (file.StorageMode == StorageMode.Managed && !Common.PathSafety.IsUnder(path, library.OriginalsPath))
            {
                errors.Add(new DeletionError(path, new InvalidOperationException("Outside the library.").Because(UserError.OutsideLibrary)));
                continue;
            }

            try
            {
                if (File.Exists(path))
                {
                    _deleter.Delete(path);
                    deleted++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException)
            {
                errors.Add(new DeletionError(path, ex));
                _logger.LogWarning(ex, "Could not delete a file during permanent deletion");
            }
        }

        await _thumbnails.DeleteForAsync(trashed.Select(a => a.Uid).ToList()).ConfigureAwait(false);
        Changed();
        return new DeletionResult(trashed.Count, deleted, errors);
    }

    // ---- Details ----
    public async Task UpdateDetailsAsync(long id, AssetDetailsUpdate update, CancellationToken ct)
    {
        await _assets.UpdateDetailsAsync(id, update, ct).ConfigureAwait(false);
        Changed();
    }

    /// <summary>When the first and the last of some photos were taken.</summary>
    public Task<CaptureSpan?> GetCaptureSpanAsync(IReadOnlyCollection<long> ids, CancellationToken ct) => _assets.GetCaptureSpanAsync(ids, ct);

    /// <summary>
    /// Corrects when some photos were taken: all of them move the same, so they keep their order and distance. Only the
    /// catalog changes, never the files.
    /// </summary>
    public async Task ShiftCaptureDatesAsync(IReadOnlyCollection<long> ids, TimeSpan by, CancellationToken ct)
    {
        if (by == TimeSpan.Zero) return;
        var library = _context.RequireCurrent();
        var before = await _assets.ShiftCaptureDatesAsync(ids, by, ct).ConfigureAwait(false);
        Done(library, UndoableKind.CaptureDate, before.Select(d => d.Id).ToList(), c => _assets.SetCaptureDatesAsync(before, c));
    }

    // ---- Keywords ----
    public Task<IReadOnlyList<Keyword>> GetKeywordsAsync(CancellationToken ct) => _keywords.GetAllAsync(ct);

    public Task<IReadOnlyList<string>> GetKeywordsForAsync(long assetId, CancellationToken ct) => _keywords.GetForAssetAsync(assetId, ct);

    public async Task AddKeywordsAsync(IReadOnlyCollection<long> ids, IReadOnlyCollection<string> keywords, CancellationToken ct)
    {
        await _keywords.AddAsync(ids, keywords, ct).ConfigureAwait(false);
        Changed();
    }

    public async Task RemoveKeywordAsync(IReadOnlyCollection<long> ids, string keyword, CancellationToken ct)
    {
        await _keywords.RemoveAsync(ids, keyword, ct).ConfigureAwait(false);
        Changed();
    }

    /// <summary>Renames a keyword, or merges several into one with that name (which may be another that exists).</summary>
    public async Task RenameKeywordsAsync(IReadOnlyCollection<long> ids, string name, CancellationToken ct)
    {
        await _keywords.RenameAsync(ids, name, ct).ConfigureAwait(false);
        Changed();
    }

    /// <summary>Takes some keywords off every photo; the photos stay.</summary>
    public async Task DeleteKeywordsAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        await _keywords.DeleteAsync(ids, ct).ConfigureAwait(false);
        Changed();
    }

    // ---- Albums ----
    public Task<IReadOnlyList<Album>> GetAlbumsAsync(CancellationToken ct) => _albums.GetAlbumsAsync(ct);

    public Task<IReadOnlyList<AlbumFolder>> GetFoldersAsync(CancellationToken ct) => _albums.GetFoldersAsync(ct);

    public Task<Album?> GetAlbumAsync(long id, CancellationToken ct) => _albums.GetAlbumAsync(id, ct);

    /// <summary>What a smart album holds right now: how many photos, and the one its grid shows first.</summary>
    public async Task<(int Count, long? Cover)> GetSmartContentAsync(Album album, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(album);
        if (album.SmartDefinition is not { } rules) return (0, null);
        var query = new AssetQuery { Smart = rules };
        var count = await _assets.CountAsync(query, ct).ConfigureAwait(false);
        return (count, count == 0 ? null : (await _assets.QueryAsync(query with { Limit = 1 }, ct).ConfigureAwait(false)).FirstOrDefault()?.Id);
    }

    public Task<IReadOnlyList<Album>> GetAlbumsContainingAsync(long assetId, CancellationToken ct) => _albums.GetAlbumsContainingAsync(assetId, ct);

    public async Task<long> CreateAlbumAsync(string name, long? folderId, IReadOnlyCollection<long>? initialAssets, CancellationToken ct)
    {
        var id = await _albums.CreateAlbumAsync(name, AlbumKind.Manual, folderId, null, ct).ConfigureAwait(false);
        if (initialAssets is { Count: > 0 }) await _albums.AddAssetsAsync(id, initialAssets, ct).ConfigureAwait(false);
        Changed();
        return id;
    }

    public async Task<long> CreateSmartAlbumAsync(string name, long? folderId, SmartAlbumDefinition definition, CancellationToken ct)
    {
        ValidateSmart(definition);
        var id = await _albums.CreateAlbumAsync(name, AlbumKind.Smart, folderId, definition, ct).ConfigureAwait(false);
        Changed();
        return id;
    }

    public async Task UpdateSmartAlbumAsync(long id, SmartAlbumDefinition definition, CancellationToken ct)
    {
        ValidateSmart(definition);
        await _albums.UpdateSmartDefinitionAsync(id, definition, ct).ConfigureAwait(false);
        Changed();
    }

    public async Task RenameAlbumAsync(long id, string name, CancellationToken ct)
    {
        await _albums.RenameAlbumAsync(id, name, ct).ConfigureAwait(false);
        Changed();
    }

    /// <summary>Deletes the album only; its photos stay in the library.</summary>
    public async Task DeleteAlbumAsync(long id, CancellationToken ct)
    {
        await _albums.DeleteAlbumAsync(id, ct).ConfigureAwait(false);
        Changed();
    }

    public async Task MoveAlbumAsync(long id, long? folderId, CancellationToken ct)
    {
        await _albums.MoveAlbumAsync(id, folderId, ct).ConfigureAwait(false);
        Changed();
    }

    public async Task<long> CreateFolderAsync(string name, long? parentId, CancellationToken ct)
    {
        var id = await _albums.CreateFolderAsync(name, parentId, ct).ConfigureAwait(false);
        Changed();
        return id;
    }

    public async Task RenameFolderAsync(long id, string name, CancellationToken ct)
    {
        await _albums.RenameFolderAsync(id, name, ct).ConfigureAwait(false);
        Changed();
    }

    public async Task DeleteFolderAsync(long id, CancellationToken ct)
    {
        await _albums.DeleteFolderAsync(id, ct).ConfigureAwait(false);
        Changed();
    }

    public async Task MoveFolderAsync(long id, long? parentId, CancellationToken ct)
    {
        await _albums.MoveFolderAsync(id, parentId, ct).ConfigureAwait(false);
        Changed();
    }

    public async Task<int> AddToAlbumAsync(long albumId, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var added = await _albums.AddAssetsAsync(albumId, ids, ct).ConfigureAwait(false);
        Done(library, UndoableKind.AddToAlbum, added, async c => (await _albums.RemoveAssetsAsync(albumId, added, c).ConfigureAwait(false)).Count);
        return added.Count;
    }

    public async Task RemoveFromAlbumAsync(long albumId, IReadOnlyCollection<long> ids, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        var removed = await _albums.RemoveAssetsAsync(albumId, ids, ct).ConfigureAwait(false);
        Done(library, UndoableKind.RemoveFromAlbum, removed.Select(e => e.AssetId).ToList(), c => _albums.PutBackAsync(albumId, removed, c));
    }

    /// <summary>Saves the order shown on screen, which may be only part of the album (see <see cref="IAlbumRepository.SetOrderAsync"/>).</summary>
    public async Task SetAlbumOrderAsync(long albumId, IReadOnlyList<long> assetIds, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        Reordered(library, albumId, await _albums.SetOrderAsync(albumId, assetIds, ct).ConfigureAwait(false));
    }

    public async Task MoveInAlbumAsync(long albumId, long assetId, int newIndex, CancellationToken ct)
    {
        var library = _context.RequireCurrent();
        Reordered(library, albumId, await _albums.MoveAssetAsync(albumId, assetId, newIndex, ct).ConfigureAwait(false));
    }

    private void Reordered(LibraryInfo library, long albumId, IReadOnlyList<AlbumEntry> before) =>
        Done(library, UndoableKind.ReorderAlbum, before.Select(e => e.AssetId).ToList(), c => _albums.PutBackAsync(albumId, before, c));

    private static void ValidateSmart(SmartAlbumDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (definition.Rules.Count == 0)
        {
            throw new ArgumentException("A smart album needs at least one rule.", nameof(definition));
        }

        if (definition.Rules.Count > 30)
        {
            throw new ArgumentException("A smart album can have at most 30 rules.", nameof(definition));
        }

        foreach (var rule in definition.Rules)
        {
            if (SmartRuleValidator.Validate(rule) is { } error)
            {
                throw new ArgumentException(error, nameof(definition));
            }
        }
    }
}
