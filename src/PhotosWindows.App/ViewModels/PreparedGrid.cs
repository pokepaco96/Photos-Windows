using System.Globalization;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;

namespace PhotosWindows.App.ViewModels;

/// <summary>What has to change in a grid, with the new tiles already made when all of it is replaced.</summary>
public sealed record PreparedGrid(GridUpdate Update, List<AssetGroup> Groups, Dictionary<long, AssetItemViewModel> Tiles)
{
    /// <summary>Off the UI thread: with 50,000 photos it takes about 30 ms.</summary>
    /// <param name="byDate">The photos come in the order they were taken, so there can be a bar of dates.</param>
    public static PreparedGrid Make(GridContents shown, IReadOnlyList<AssetSummary> rows, GroupingMode mode, bool byDate, CultureInfo culture, CancellationToken ct)
    {
        var update = GridUpdate.Plan(shown, rows, mode, byDate && rows.Count >= DateBar.MinPhotos, culture, ct);
        if (update.Changes is not null) return new PreparedGrid(update, [], []);
        var contents = update.Contents;
        var tiles = new Dictionary<long, AssetItemViewModel>(contents.Rows.Count);
        var groups = new List<AssetGroup>(contents.Groups.Count);
        var start = 0;
        foreach (var group in contents.Groups)
        {
            groups.Add(new AssetGroup(group.Title, Enumerable.Range(start, group.Ids.Count).Select(i => tiles[contents.Rows[i].Id] = new AssetItemViewModel(contents.Rows[i]))));
            start += group.Ids.Count;
        }

        return new PreparedGrid(update, groups, tiles);
    }
}
