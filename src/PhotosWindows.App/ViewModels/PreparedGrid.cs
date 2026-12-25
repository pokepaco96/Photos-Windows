using System.Globalization;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;

namespace PhotosWindows.App.ViewModels;

/// <summary>What has to change in a grid, with the new groups already made when all of it is replaced.</summary>
public sealed record PreparedGrid(GridUpdate Update, List<AssetGroup> Groups)
{
    /// <summary>Off the UI thread: with 50,000 photos it takes about 10 ms.</summary>
    /// <param name="byDate">The photos come in the order they were taken, so there can be a bar of dates.</param>
    public static PreparedGrid Make(GridContents shown, IReadOnlyList<AssetSummary> rows, GroupingMode mode, bool byDate, CultureInfo culture, CancellationToken ct)
    {
        var update = GridUpdate.Plan(shown, rows, mode, byDate && rows.Count >= DateBar.MinPhotos, culture, ct);
        return update.Changes is null ? Fill(update) : new PreparedGrid(update, []);
    }

    /// <summary>The same contents as another time, for a grid that shows nothing yet.</summary>
    public static PreparedGrid Make(GridContents contents) => Fill(GridUpdate.Fill(contents));

    private static PreparedGrid Fill(GridUpdate update)
    {
        var groups = new List<AssetGroup>(update.Contents.Groups.Count);
        var first = 0;
        foreach (var group in update.Contents.Groups)
        {
            groups.Add(new AssetGroup(group.Title, update.Contents.Rows, first, group.Ids.Count));
            first += group.Ids.Count;
        }

        return new PreparedGrid(update, groups);
    }
}
