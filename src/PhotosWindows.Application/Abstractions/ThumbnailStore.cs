namespace PhotosWindows.Application.Abstractions;

/// <summary>A small thumbnail as it is stored: of which edit of the photo and made by which revision of the app.</summary>
public sealed record StoredThumbnail(byte[] Jpeg, int Version, int Revision);

/// <summary>
/// The small thumbnails of a library, all in one file inside its cache folder. One file for each made Windows create and
/// check tens of thousands of them, which took a third of the time of the whole background pass. Like the rest of the cache,
/// it can be deleted at any time: the thumbnails are made again.
/// </summary>
public interface IThumbnailStore
{
    /// <summary>Null when there is none. Waits for the disk: not for the UI thread.</summary>
    StoredThumbnail? Read(LibraryInfo library, Guid uid);

    /// <summary>Replaces the one the photo had.</summary>
    Task SaveAsync(LibraryInfo library, Guid uid, StoredThumbnail thumbnail);

    Task DeleteAsync(LibraryInfo library, IReadOnlyCollection<Guid> uids);

    Task ClearAsync(LibraryInfo library);
}
