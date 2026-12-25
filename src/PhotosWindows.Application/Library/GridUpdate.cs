using System.Globalization;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;

namespace PhotosWindows.Application.Library;

/// <summary>What a grid shows: its photos in order, how they are grouped, and where each year starts.</summary>
public sealed record GridContents(IReadOnlyList<AssetSummary> Rows, IReadOnlyList<GridGroupShape> Groups, IReadOnlyList<YearMark> Years)
{
    public static GridContents Empty { get; } = new([], [], []);
}

/// <summary>
/// The grid after a query and how to get to it from the one on screen. Everything that goes through all the photos is here,
/// to do it off the UI thread: with 100,000 of them it was a pause.
/// </summary>
/// <param name="Changes">The steps, or null when the whole grid is replaced.</param>
/// <param name="Changed">With <paramref name="Changes"/>: the new photos and those with something different (a favourite, an edit).</param>
/// <param name="Photos">How many are photos; the rest are videos.</param>
public sealed record GridUpdate(GridContents Contents, IReadOnlyList<GridChange>? Changes, IReadOnlyDictionary<long, AssetSummary> Changed, int Photos)
{
    /// <summary>
    /// Above this many photos that come or go, the grid is replaced: WinUI takes about 45 µs for each one, and the window
    /// must not stop for more than 50 ms.
    /// </summary>
    private const int MaxIncrementalPhotos = 600;

    /// <summary>Everything new, in a grid that shows nothing yet, with contents that are already known.</summary>
    public static GridUpdate Fill(GridContents contents)
    {
        ArgumentNullException.ThrowIfNull(contents);
        return new GridUpdate(contents, null, new Dictionary<long, AssetSummary>(), contents.Rows.Count(r => r.MediaType == MediaType.Photo));
    }

    /// <param name="shown">What is on screen.</param>
    /// <param name="rows">Result of the query, in order.</param>
    /// <param name="mode">How it is grouped now.</param>
    /// <param name="years">Whether to look for where each year starts (only when the photos are in order of date).</param>
    /// <param name="culture">For the titles of the groups.</param>
    /// <param name="ct">Another query has been asked for.</param>
    public static GridUpdate Plan(GridContents shown, IReadOnlyList<AssetSummary> rows, GroupingMode mode, bool years, CultureInfo culture, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(shown);
        ArgumentNullException.ThrowIfNull(rows);
        var groups = new List<GridGroupShape>();
        foreach (var group in GridTimeline.Split(rows, mode, culture))
        {
            var ids = new long[group.Count];
            for (var i = 0; i < ids.Length; i++) ids[i] = rows[group.Start + i].Id;
            groups.Add(new GridGroupShape(group.Title, ids));
        }

        var changes = shown.Groups.Count == 0 ? null : GridDiff.Plan(shown.Groups, groups, MaxIncrementalPhotos);
        ct.ThrowIfCancellationRequested();
        var changed = new Dictionary<long, AssetSummary>();
        if (changes is not null)
        {
            var before = shown.Rows.ToDictionary(r => r.Id);
            foreach (var row in rows)
            {
                if (!before.TryGetValue(row.Id, out var old) || old != row) changed.Add(row.Id, row);
            }
        }

        return new GridUpdate(new GridContents(rows, groups, years ? DateIndex.Build(rows) : []), changes, changed, rows.Count(r => r.MediaType == MediaType.Photo));
    }
}
