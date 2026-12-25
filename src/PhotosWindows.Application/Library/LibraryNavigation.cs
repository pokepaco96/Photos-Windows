using PhotosWindows.Application.Search;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Library;

/// <summary>What a library grid should show.</summary>
public sealed record LibraryNavigation(LibraryScope Scope, long? AlbumId = null, string? SearchText = null, long? PersonId = null, IReadOnlyList<long>? Ids = null, string? Title = null, string? Keyword = null, string? Camera = null)
{
    public static LibraryNavigation AllPhotos { get; } = new(LibraryScope.All);

    /// <summary>The photos come in the order they were taken, so days, months and years make sense.</summary>
    /// <param name="album">The album of <see cref="AlbumId"/>, if there is one.</param>
    /// <param name="order">Order of the library, from the settings.</param>
    public bool IsByDate(Album? album, AssetSort order) =>
        album?.Kind != AlbumKind.Manual && Scope != LibraryScope.RecentlyAdded && order is AssetSort.CaptureDateAscending or AssetSort.CaptureDateDescending;

    /// <summary>The query for this view.</summary>
    /// <param name="album">The album of <see cref="AlbumId"/>, if there is one.</param>
    /// <param name="only">Only photos, only videos, or both (null).</param>
    /// <param name="favorites">Only the favourites.</param>
    /// <param name="order">Order of the library, from the settings.</param>
    public AssetQuery Query(Album? album, MediaType? only, bool favorites, AssetSort order)
    {
        var manual = album?.Kind == AlbumKind.Manual;
        var query = new AssetQuery
        {
            Scope = Scope,
            AlbumId = manual ? album!.Id : null,
            PersonId = PersonId,
            Ids = Ids,
            Keywords = Keyword is { } keyword ? [keyword] : [],
            Camera = Camera,
            Smart = album?.Kind == AlbumKind.Smart ? album.SmartDefinition : null,
            MediaType = only,
            Favorite = favorites ? true : null,
            Sort = manual ? AssetSort.AlbumOrder : Scope == LibraryScope.RecentlyAdded ? AssetSort.ImportDateDescending : order,
        };
        if (SearchText is null) return query;
        var parsed = SearchService.Parse(SearchText, query);
        return parsed with { MediaType = only ?? parsed.MediaType }; // the filter wins over what the text says ("videos 2023")
    }
}
