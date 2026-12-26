using PhotosWindows.Domain;

namespace PhotosWindows.Application.Abstractions;

/// <summary>Lightweight row used by grids. Keeps the whole timeline cheap to hold in memory (~100 bytes/item).</summary>
public sealed record AssetSummary(
    long Id,
    Guid Uid,
    MediaType MediaType,
    DateTime CaptureLocal,
    int DisplayWidth,
    int DisplayHeight,
    TimeSpan? Duration,
    bool IsFavorite,
    bool HasEdits,
    int EditVersion,
    bool HasLiveVideo,
    bool HasRawPair,
    bool IsAvailable,
    ThumbnailState ThumbnailState,
    string FileName,
    DateTime? DeletedUtc);

/// <summary>Everything needed to insert a newly imported asset atomically.</summary>
public sealed record NewAssetRecord(Asset Asset, IReadOnlyList<AssetFile> Files, IReadOnlyList<string> Keywords);

public sealed record LibraryStatistics(
    int PhotoCount,
    int VideoCount,
    int HiddenCount,
    int TrashCount,
    int AlbumCount,
    long ReferencedBytes,
    long ManagedBytes,
    int UnavailableFiles,
    int PendingThumbnails);

public sealed record AssetDetailsUpdate(
    string? Title,
    string? Description,
    int Rating,
    GeoLocation? Location,
    bool ClearLocation = false);

/// <summary>The user's decisions about memories, and the catalog facts the memory rules read.</summary>
public interface IMemoryRepository
{
    /// <summary>Visible, available, thumbnail-able assets only: hidden, deleted, disconnected and undecodable ones are left out.</summary>
    Task<IReadOnlyList<MemoryItem>> GetItemsAsync(CancellationToken cancellationToken);

    /// <summary>People the user named, with their visible assets. Call only when People is enabled for the library.</summary>
    Task<IReadOnlyList<MemoryPerson>> GetNamedPeopleAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<HiddenMemory>> GetHiddenAsync(CancellationToken cancellationToken);
    Task HideAsync(HiddenMemory memory, CancellationToken cancellationToken);
    Task UnhideAsync(string key, CancellationToken cancellationToken);

    Task<IReadOnlyList<MemoryExclusion>> GetExclusionsAsync(CancellationToken cancellationToken);
    Task<long> ExcludeKindAsync(MemoryKind kind, DateTime createdUtc, CancellationToken cancellationToken);
    Task<long> ExcludeRangeAsync(DateTime from, DateTime to, DateTime createdUtc, CancellationToken cancellationToken);
    Task RemoveExclusionAsync(long id, CancellationToken cancellationToken);
}

/// <summary>One physical file of the catalog with what the originals backup needs from its asset (one query, no N+1).</summary>
public sealed record OriginalFileRow(AssetFile File, Guid AssetUid, MediaType MediaType, DateTime CaptureLocal, DateSource DateSource, string AssetFileName);

public interface IAssetRepository
{
    /// <summary>
    /// Every registered file of every asset still in the catalog, hidden and recently deleted ones included,
    /// ordered by asset and role. Used by the originals backup.
    /// </summary>
    Task<IReadOnlyList<OriginalFileRow>> GetAllOriginalFilesAsync(CancellationToken cancellationToken);

    Task<long> InsertAsync(NewAssetRecord record, CancellationToken cancellationToken);
    Task<Asset?> GetAsync(long id, CancellationToken cancellationToken);
    Task<IReadOnlyList<Asset>> GetManyAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken);
    Task<IReadOnlyList<AssetFile>> GetFilesAsync(long assetId, CancellationToken cancellationToken);

    /// <summary>Files of several assets in one query, ordered by asset and role.</summary>
    Task<IReadOnlyList<AssetFile>> GetFilesOfAsync(IReadOnlyCollection<long> assetIds, CancellationToken cancellationToken);
    Task<AssetFile?> GetOriginalFileAsync(long assetId, CancellationToken cancellationToken);
    Task<IReadOnlyList<AssetSummary>> QueryAsync(AssetQuery query, CancellationToken cancellationToken);
    Task<int> CountAsync(AssetQuery query, CancellationToken cancellationToken);

    /// <summary>Coordinates of the located assets matching <paramref name="query"/> (assets without GPS are skipped).</summary>
    Task<IReadOnlyList<GeoPoint>> QueryGeoPointsAsync(AssetQuery query, CancellationToken cancellationToken);

    /// <summary>Sets (or clears, when null) the catalog location of several assets. Original files are never touched.</summary>
    Task SetLocationAsync(IReadOnlyCollection<long> ids, GeoLocation? location, CancellationToken cancellationToken);
    Task<AssetFile?> FindFileByStoredPathAsync(string storedPath, CancellationToken cancellationToken);

    /// <summary>The files with this content, those in Recently deleted last.</summary>
    Task<IReadOnlyList<(AssetFile File, bool InTrash)>> FindFilesByHashAsync(string sha256, CancellationToken cancellationToken);
    Task AttachFileAsync(AssetFile file, CancellationToken cancellationToken);

    // Each of these says which photos it really changed: those, and no others, are what undoing it has to put back.
    Task<IReadOnlyList<long>> SetFavoriteAsync(IReadOnlyCollection<long> ids, bool favorite, CancellationToken cancellationToken);
    Task<IReadOnlyList<long>> SetHiddenAsync(IReadOnlyCollection<long> ids, bool hidden, CancellationToken cancellationToken);
    Task<IReadOnlyList<long>> MoveToTrashAsync(IReadOnlyCollection<long> ids, DateTime deletedUtc, CancellationToken cancellationToken);
    Task<IReadOnlyList<TrashedAsset>> RestoreFromTrashAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken);

    /// <summary>Puts photos back in Recently Deleted with the date they had there. Returns how many.</summary>
    Task<int> ReturnToTrashAsync(IReadOnlyCollection<TrashedAsset> assets, CancellationToken cancellationToken);

    /// <summary>Deletes catalog rows (asset, files, memberships, edits). Returns the files that were referenced.</summary>
    Task<IReadOnlyList<AssetFile>> RemoveFromCatalogAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken);

    Task UpdateDetailsAsync(long id, AssetDetailsUpdate update, CancellationToken cancellationToken);

    /// <summary>Capture dates of some photos: how many, the first and the last. Null when none is in the catalog.</summary>
    Task<CaptureSpan?> GetCaptureSpanAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the capture date of some photos by the same time and marks it as corrected by the user. Returns the dates they
    /// had. Nothing changes if one of them would leave the calendar.
    /// </summary>
    Task<IReadOnlyList<DatedAsset>> ShiftCaptureDatesAsync(IReadOnlyCollection<long> ids, TimeSpan by, CancellationToken cancellationToken);

    /// <summary>Gives each photo its date. Returns how many are still in the catalog.</summary>
    Task<int> SetCaptureDatesAsync(IReadOnlyCollection<DatedAsset> dates, CancellationToken cancellationToken);
    Task SetThumbnailStateAsync(long id, ThumbnailState state, CancellationToken cancellationToken);

    /// <summary>The grid thumbnail is made, with the visual hash when it was computed on the way.</summary>
    Task SetThumbnailReadyAsync(long id, ulong? hash, CancellationToken cancellationToken);

    /// <summary>Marks every thumbnail as pending (the cache was emptied or moved). Returns how many changed.</summary>
    Task<int> ResetThumbnailStatesAsync(CancellationToken cancellationToken);

    /// <summary>Thumbnails still to be made; answered from an index, cheap enough to poll.</summary>
    Task<int> CountPendingThumbnailsAsync(CancellationToken cancellationToken);
    Task SetPerceptualHashAsync(long id, ulong hash, CancellationToken cancellationToken);
    Task<IReadOnlyList<long>> GetIdsWithThumbnailStateAsync(ThumbnailState state, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<(long Id, ulong Hash)>> GetPerceptualHashesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<long>> GetPhotosWithoutPerceptualHashAsync(int limit, CancellationToken cancellationToken);

    Task UpdateFileAvailabilityAsync(long fileId, bool available, DateTime verifiedUtc, CancellationToken cancellationToken);

    /// <summary>The same for several files in one transaction (a disconnected drive holds thousands).</summary>
    Task UpdateFileAvailabilityAsync(IReadOnlyCollection<long> fileIds, bool available, DateTime verifiedUtc, CancellationToken cancellationToken);
    Task UpdateFileLocationAsync(long fileId, string storedPath, long size, DateTime modifiedUtc, CancellationToken cancellationToken);

    /// <summary>
    /// Stores what an original that changed outside the app is now: its file data and what the camera wrote. What the user
    /// wrote (title, rating, keywords, a corrected date, a location) is kept. The thumbnail and the visual hash are redone.
    /// </summary>
    Task RefreshOriginalAsync(AssetFile file, Asset current, CancellationToken cancellationToken);
    Task<IReadOnlyList<AssetFile>> GetAllFilesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<IReadOnlyList<long>>> GetExactDuplicateGroupsAsync(CancellationToken cancellationToken);
    Task<LibraryStatistics> GetStatisticsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetDistinctValuesAsync(SmartField field, CancellationToken cancellationToken);

    /// <summary>Rebuilds full-text rows for the given assets (or all when null).</summary>
    Task RefreshSearchIndexAsync(IReadOnlyCollection<long>? ids, CancellationToken cancellationToken);
}

public interface IKeywordRepository
{
    /// <summary>Every keyword and how many photos that can be seen have it.</summary>
    Task<IReadOnlyList<Keyword>> GetAllAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> GetForAssetAsync(long assetId, CancellationToken cancellationToken);
    Task AddAsync(IReadOnlyCollection<long> assetIds, IReadOnlyCollection<string> keywords, CancellationToken cancellationToken);
    Task RemoveAsync(IReadOnlyCollection<long> assetIds, string keyword, CancellationToken cancellationToken);

    /// <summary>
    /// Gives some keywords the same name: with one it renames it, with several (or a name that exists) it merges them. The
    /// rules of smart albums that asked for one of them ask for the new name.
    /// </summary>
    Task RenameAsync(IReadOnlyCollection<long> keywordIds, string newName, CancellationToken cancellationToken);
    Task DeleteAsync(IReadOnlyCollection<long> keywordIds, CancellationToken cancellationToken);
}

/// <summary>A photo and when it was taken.</summary>
public sealed record DatedAsset(long Id, CaptureDate Date);

/// <summary>How many photos there are and when the first and the last were taken.</summary>
public sealed record CaptureSpan(int Count, DateTime First, DateTime Last);

/// <summary>A photo of Recently Deleted and since when it is there.</summary>
public sealed record TrashedAsset(long Id, DateTime DeletedUtc);

/// <summary>A photo of an album: its place in it and when it was added.</summary>
public sealed record AlbumEntry(long AssetId, long Position, DateTime AddedUtc);

public interface IAlbumRepository
{
    Task<IReadOnlyList<Album>> GetAlbumsAsync(CancellationToken cancellationToken);
    Task<Album?> GetAlbumAsync(long id, CancellationToken cancellationToken);
    Task<IReadOnlyList<AlbumFolder>> GetFoldersAsync(CancellationToken cancellationToken);
    Task<long> CreateAlbumAsync(string name, AlbumKind kind, long? folderId, SmartAlbumDefinition? definition, CancellationToken cancellationToken);
    Task RenameAlbumAsync(long id, string name, CancellationToken cancellationToken);
    Task UpdateSmartDefinitionAsync(long id, SmartAlbumDefinition definition, CancellationToken cancellationToken);
    Task DeleteAlbumAsync(long id, CancellationToken cancellationToken);
    Task MoveAlbumAsync(long id, long? folderId, CancellationToken cancellationToken);
    Task<long> CreateFolderAsync(string name, long? parentId, CancellationToken cancellationToken);
    Task RenameFolderAsync(long id, string name, CancellationToken cancellationToken);
    /// <summary>Deletes the folder; contained albums and sub-folders move to the parent folder.</summary>
    Task DeleteFolderAsync(long id, CancellationToken cancellationToken);
    Task MoveFolderAsync(long id, long? parentId, CancellationToken cancellationToken);
    /// <summary>Appends assets not already in the album; returns the ones added.</summary>
    Task<IReadOnlyList<long>> AddAssetsAsync(long albumId, IReadOnlyCollection<long> assetIds, CancellationToken cancellationToken);
    /// <summary>Returns the ones that were in the album, with the place they had.</summary>
    Task<IReadOnlyList<AlbumEntry>> RemoveAssetsAsync(long albumId, IReadOnlyCollection<long> assetIds, CancellationToken cancellationToken);

    /// <summary>
    /// Puts photos back in an album in the place they had: those that are no longer in it, and those that are but in another
    /// place. Returns how many; 0 when the album no longer exists.
    /// </summary>
    Task<int> PutBackAsync(long albumId, IReadOnlyCollection<AlbumEntry> entries, CancellationToken cancellationToken);

    /// <summary>
    /// Moves the given asset to <paramref name="newIndex"/> within the manual order. Returns the photos whose place changed,
    /// with the place they had.
    /// </summary>
    Task<IReadOnlyList<AlbumEntry>> MoveAssetAsync(long albumId, long assetId, int newIndex, CancellationToken cancellationToken);

    /// <summary>
    /// Saves the order the user sees. <paramref name="assetIds"/> may be only part of the album (a filter is on, or some
    /// photos are hidden or deleted): the others keep their place. Returns the photos whose place changed, with the one they had.
    /// </summary>
    Task<IReadOnlyList<AlbumEntry>> SetOrderAsync(long albumId, IReadOnlyList<long> assetIds, CancellationToken cancellationToken);
    Task<IReadOnlyList<long>> GetAlbumAssetIdsAsync(long albumId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Album>> GetAlbumsContainingAsync(long assetId, CancellationToken cancellationToken);
}

public sealed record ImportJob(
    long Id,
    Guid Uid,
    ImportMode Mode,
    ImportJobStatus Status,
    DateTime StartedUtc,
    DateTime? FinishedUtc,
    int Total,
    int Processed,
    int Imported,
    int Duplicates,
    int Skipped,
    int Failed,
    bool ImportDuplicates);

public sealed record ImportItem(
    long Id,
    long JobId,
    string SourcePath,
    ImportItemStatus Status,
    long? AssetId,
    string? Message,
    string? TargetPath);

public interface IImportJobRepository
{
    Task<long> CreateJobAsync(ImportMode mode, bool importDuplicates, IReadOnlyList<string> sourcePaths, DateTime startedUtc, CancellationToken cancellationToken);
    Task<ImportJob?> GetJobAsync(long jobId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ImportJob>> GetJobsAsync(int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<ImportItem>> GetItemsAsync(long jobId, ImportItemStatus? status, CancellationToken cancellationToken);
    Task UpdateItemAsync(long itemId, ImportItemStatus status, long? assetId, string? message, string? targetPath, CancellationToken cancellationToken);

    /// <summary>Updates several import items in one transaction.</summary>
    Task UpdateItemsAsync(IReadOnlyList<ImportItemUpdate> updates, CancellationToken cancellationToken);
    Task SetJobStatusAsync(long jobId, ImportJobStatus status, DateTime? finishedUtc, CancellationToken cancellationToken);
    /// <summary>Recomputes job counters from its items.</summary>
    Task RefreshCountersAsync(long jobId, CancellationToken cancellationToken);
    /// <summary>Marks jobs left in Running state (app crash/close) as Interrupted. Returns their ids.</summary>
    Task<IReadOnlyList<long>> MarkRunningAsInterruptedAsync(CancellationToken cancellationToken);
}

public sealed record StoredRecipe(EditRecipe Recipe, int Version, DateTime UpdatedUtc);

public interface IEditRepository
{
    Task<StoredRecipe?> GetAsync(long assetId, CancellationToken cancellationToken);
    /// <summary>Saves the recipe (identity recipes clear the edit) and appends it to history. Returns the new version.</summary>
    Task<int> SaveAsync(long assetId, EditRecipe recipe, DateTime utcNow, CancellationToken cancellationToken);
    Task<IReadOnlyList<StoredRecipe>> GetHistoryAsync(long assetId, int limit, CancellationToken cancellationToken);
}

public interface IDuplicateDismissalRepository
{
    Task DismissAsync(long assetA, long assetB, CancellationToken cancellationToken);
    Task<IReadOnlySet<(long, long)>> GetDismissedAsync(CancellationToken cancellationToken);
}

public sealed record ImportItemUpdate(long ItemId, ImportItemStatus Status, long? AssetId, string? Message, string? TargetPath);
