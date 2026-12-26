using System.Globalization;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;

namespace PhotosWindows.Integration.Tests;

public class GridTimelineTests
{
    private static AssetSummary Row(long id, DateTime taken) =>
        new(id, Guid.Empty, MediaType.Photo, taken, 4, 3, null, false, false, 0, false, false, true, ThumbnailState.Ready, $"{id}.jpg", null);

    [Theory]
    [InlineData(GroupingMode.Days, "es-ES")]
    [InlineData(GroupingMode.Months, "es-ES")]
    [InlineData(GroupingMode.Years, "en-US")]
    [InlineData(GroupingMode.Days, "en-US")]
    public void Groups_are_the_runs_of_rows_with_the_same_title(GroupingMode mode, string language)
    {
        var culture = CultureInfo.GetCultureInfo(language);
        var random = new Random(3);
        var rows = Enumerable.Range(1, 400).Select(i => Row(i, new DateTime(2019, 1, 1).AddHours(random.Next(0, 24 * 900)))).OrderByDescending(r => r.CaptureLocal).ToList();
        string Title(DateTime d) => mode switch
        {
            GroupingMode.Years => d.ToString("yyyy", culture),
            GroupingMode.Months => d.ToString("Y", culture),
            _ => d.ToString("D", culture),
        };

        var groups = GridTimeline.Split(rows, mode, culture);

        Assert.Equal(rows.GroupBy(r => Title(r.CaptureLocal)).Select(g => (g.Key, g.Count())), groups.Select(g => (g.Title, g.Count)), TitleComparer);
        Assert.Equal(groups.Skip(1).Select(g => g.Start), groups.Take(groups.Count - 1).Select(g => g.Start + g.Count));
    }

    /// <summary>The title is the date as the language writes it, with the first letter in capitals.</summary>
    private static readonly EqualityComparer<(string Title, int Count)> TitleComparer =
        EqualityComparer<(string Title, int Count)>.Create((a, b) => a.Count == b.Count && string.Equals(a.Title, b.Title, StringComparison.CurrentCultureIgnoreCase) && char.IsUpper(b.Title[0]) | char.IsDigit(b.Title[0]) && a.Title[1..] == b.Title[1..], x => x.Count);

    [Fact]
    public void Titles_are_written_as_the_language_does()
    {
        var row = Row(1, new DateTime(2023, 11, 14));
        string Title(GroupingMode mode, string language) => GridTimeline.Split([row], mode, CultureInfo.GetCultureInfo(language)).Single().Title;
        Assert.Equal("Martes, 14 de noviembre de 2023", Title(GroupingMode.Days, "es-ES"));
        Assert.Equal("Noviembre de 2023", Title(GroupingMode.Months, "es-ES"));
        Assert.Equal("Tuesday, November 14, 2023", Title(GroupingMode.Days, "en-US"));
    }

    [Fact]
    public void Without_grouping_there_is_one_group_even_when_empty()
    {
        Assert.Equal([new TimelineGroup("", 0, 0)], GridTimeline.Split([], GroupingMode.None, CultureInfo.InvariantCulture));
        Assert.Empty(GridTimeline.Split([], GroupingMode.Days, CultureInfo.InvariantCulture));
    }

    private static List<GridGroupShape> Apply(IReadOnlyList<GridGroupShape> current, IReadOnlyList<GridGroupShape> target, IReadOnlyList<GridChange> changes)
    {
        var groups = current.Select(g => (g.Title, Ids: g.Ids.ToList())).ToList();
        foreach (var c in changes)
        {
            switch (c.Kind)
            {
                case GridChangeKind.RemoveGroup: groups.RemoveAt(c.Group); break;
                case GridChangeKind.RemoveItem: groups[c.Group].Ids.RemoveAt(c.Item); break;
                case GridChangeKind.InsertGroup: groups.Insert(c.Group, (target[c.Group].Title, target[c.Group].Ids.ToList())); break;
                case GridChangeKind.InsertItem: groups[c.Group].Ids.Insert(c.Item, target[c.Group].Ids[c.Item]); break;
            }
        }

        return groups.Select(g => new GridGroupShape(g.Title, g.Ids)).ToList();
    }

    private static string Text(IEnumerable<GridGroupShape> groups) => string.Join(" | ", groups.Select(g => g.Title + ":" + string.Join(',', g.Ids)));

    [Fact]
    public void Applying_the_plan_always_gives_the_target()
    {
        var random = new Random(9);
        List<GridGroupShape> Shape(IEnumerable<long> ids) => ids.GroupBy(id => id / 7).Select(g => new GridGroupShape("day " + g.Key, g.ToList())).ToList();
        for (var round = 0; round < 1000; round++)
        {
            var current = Shape(Enumerable.Range(0, 60).Select(i => (long)i).Where(_ => random.Next(3) > 0));
            var target = Shape(Enumerable.Range(0, 60).Select(i => (long)i).Where(_ => random.Next(3) > 0));
            var plan = GridDiff.Plan(current, target, int.MaxValue);
            Assert.NotNull(plan);
            Assert.Equal(Text(target), Text(Apply(current, target, plan)));
        }
    }

    [Fact]
    public void Nothing_to_do_when_both_are_equal()
    {
        GridGroupShape[] same = [new("a", [1, 2]), new("b", [3])];
        Assert.Empty(GridDiff.Plan(same, [new("a", [1, 2]), new("b", [3])], 10)!);
        Assert.Empty(GridDiff.Plan([new("", [])], [new("", [])], 10)!);
    }

    [Fact]
    public void Reordered_or_regrouped_photos_and_large_changes_replace_the_grid()
    {
        GridGroupShape[] current = [new("a", [1, 2]), new("b", [3])];
        Assert.Null(GridDiff.Plan(current, [new("a", [2, 1]), new("b", [3])], 10));
        Assert.Null(GridDiff.Plan(current, [new("a", [1]), new("b", [2, 3])], 10));
        Assert.Null(GridDiff.Plan(current, [new("c", [1, 2, 3])], 10));
        Assert.Null(GridDiff.Plan([new("a", [.. Enumerable.Range(0, 50).Select(i => (long)i)])], [new("a", [1])], 10));
        Assert.Null(GridDiff.Plan([], [new("a", [1]), new("b", [2]), new("c", [3])], 2));
    }

    [Fact]
    public void The_photos_of_a_group_that_comes_or_goes_count_one_by_one()
    {
        GridGroupShape[] few = [new("a", [1]), new("b", [2, 3])], many = [new("a", [1]), new("b", [2, 3]), new("c", [4, 5, 6])];
        Assert.Equal([new GridChange(GridChangeKind.InsertGroup, 2)], GridDiff.Plan(few, many, 3));
        Assert.Null(GridDiff.Plan(few, many, 2));
        Assert.Equal([new GridChange(GridChangeKind.RemoveGroup, 2)], GridDiff.Plan(many, few, 3));
        Assert.Null(GridDiff.Plan(many, few, 2));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void Each_year_and_month_says_where_it_starts(int direction)
    {
        var random = new Random(4);
        var dates = Enumerable.Range(0, 700).Select(_ => new DateTime(2015, 1, 1).AddDays(random.Next(3000))).OrderBy(d => d.Ticks * direction).ToList();
        var years = DateIndex.Build(dates.Select((d, i) => Row(i, d)).ToList());

        Assert.Equal(dates.Select(d => d.Year).Distinct(), years.Select(y => y.Year));
        for (var i = 0; i < dates.Count; i++)
        {
            var (y, m) = DateIndex.At(years, i)!.Value;
            Assert.Equal((dates[i].Year, dates[i].Month), (years[y].Year, years[y].Months[m].Month));
        }

        foreach (var year in years)
        {
            Assert.Equal(dates.FindIndex(d => d.Year == year.Year), year.First);
            Assert.Equal(dates.Count(d => d.Year == year.Year), year.Count);
            Assert.Equal(year.Count, year.Months.Sum(m => m.Count));
            Assert.All(year.Months, m => Assert.Equal(dates.FindIndex(d => d.Year == year.Year && d.Month == m.Month), m.First));
        }

        Assert.Null(DateIndex.At([], 0));
        Assert.Empty(DateIndex.Build([]));
    }

    [Fact]
    public void The_only_group_is_kept_when_it_becomes_empty() =>
        // An album without grouping: the page is bound to that group object.
        Assert.Equal([new GridChange(GridChangeKind.RemoveItem, 0, 1), new GridChange(GridChangeKind.RemoveItem, 0, 0)], GridDiff.Plan([new("", [1, 2])], [new("", [])], 10));
}
