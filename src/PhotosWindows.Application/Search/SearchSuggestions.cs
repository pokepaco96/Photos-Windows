using System.Globalization;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Search;

public enum SuggestionKind
{
    Album,
    Keyword,
    Person,
    Year,
    Camera,
}

/// <summary>Something of the library whose name has what the user is typing. <paramref name="Id"/> is that of the album or the person.</summary>
public sealed record SearchSuggestion(SuggestionKind Kind, string Text, long Id = 0);

/// <summary>
/// Albums, keywords, people, years and cameras of the library that match what is being typed. Their names are read once and
/// again only after the catalog changes, so each key costs nothing.
/// </summary>
public sealed class SearchSuggestions(IAssetRepository assets, IAlbumRepository albums, IKeywordRepository keywords, IPeopleRepository people, ILibraryContext context, CatalogActivity changes)
{
    public const int Max = 8;
    private Names? _names;

    private sealed record Names(IReadOnlyList<SearchSuggestion> All, bool People, LibraryInfo Library, Task Change);

    /// <summary>The best <see cref="Max"/>: names that start with the text, then those with a word that does, then the rest.</summary>
    /// <param name="includePeople">Whether the user has People on.</param>
    public async Task<IReadOnlyList<SearchSuggestion>> FindAsync(string? text, bool includePeople, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) || context.Current is not { } library) return [];
        var wanted = text.Trim();
        var names = _names;
        if (names is null || names.Library != library || names.People != includePeople || names.Change.IsCompleted) _names = names = await ReadAsync(library, includePeople, ct).ConfigureAwait(false);
        return names.All
            .Select(s => (Suggestion: s, Rank: Rank(s.Text, wanted)))
            .Where(x => x.Rank is not null)
            .OrderBy(x => x.Rank).ThenBy(x => x.Suggestion.Kind) // stable: within a kind, the order they were read in
            .Take(Max).Select(x => x.Suggestion).ToList();
    }

    private async Task<Names> ReadAsync(LibraryInfo library, bool includePeople, CancellationToken ct)
    {
        var change = changes.NextChange;
        var all = new List<SearchSuggestion>();
        all.AddRange((await albums.GetAlbumsAsync(ct).ConfigureAwait(false)).Select(a => new SearchSuggestion(SuggestionKind.Album, a.Name, a.Id)));
        // The names on hidden or deleted photos only are not shown: hiding a photo hides that too.
        all.AddRange((await keywords.GetAllAsync(ct).ConfigureAwait(false)).Where(k => k.UsageCount > 0).Select(k => new SearchSuggestion(SuggestionKind.Keyword, k.Name)));
        if (includePeople) all.AddRange((await people.GetPeopleAsync(ct).ConfigureAwait(false)).Where(p => p.IsNamed).Select(p => new SearchSuggestion(SuggestionKind.Person, p.Name!, p.Id)));
        all.AddRange((await assets.GetDistinctValuesAsync(SmartField.CaptureDate, ct).ConfigureAwait(false)).Select(y => new SearchSuggestion(SuggestionKind.Year, y)));
        all.AddRange((await assets.GetDistinctValuesAsync(SmartField.Camera, ct).ConfigureAwait(false)).Select(c => new SearchSuggestion(SuggestionKind.Camera, c)));
        return new Names(all, includePeople, library, change);
    }

    /// <summary>0 when the name starts with the text, 1 when one of its words does, 2 when it is inside a word. Accents and case do not matter.</summary>
    internal static int? Rank(string name, string text)
    {
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        int? best = null;
        for (var from = 0; from < name.Length;)
        {
            var at = compare.IndexOf(name, text, from, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace);
            if (at < 0) break;
            if (at == 0) return 0;
            if (!char.IsLetterOrDigit(name[at - 1])) return 1;
            best = 2;
            from = at + 1;
        }

        return best;
    }
}
