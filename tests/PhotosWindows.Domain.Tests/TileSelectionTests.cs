using PhotosWindows.Domain;

namespace PhotosWindows.Domain.Tests;

public class TileSelectionTests
{
    // Two groups (5 and 3 items), 3 columns of 100×100 cells, 40 px headers:
    //   0..40 header, rows at 40 (0 1 2) and 140 (3 4), 240..280 header, row at 280 (5 6 7).
    private static readonly TileGridLayout Layout = new([5, 3], columns: 3, tileWidth: 100, tileHeight: 100, headerHeight: 40, gap: 2);

    private static int[] Items(IEnumerable<IndexRange> ranges) => ranges.SelectMany(r => Enumerable.Range(r.First, r.Length)).ToArray();

    [Theory]
    [InlineData(0, 0, 40)]
    [InlineData(2, 200, 40)]
    [InlineData(4, 100, 140)]
    [InlineData(5, 0, 280)]
    [InlineData(7, 200, 280)]
    public void Position_accounts_for_rows_groups_and_headers(int index, double x, double y) => Assert.Equal((x, y), Layout.PositionOf(index));

    [Fact]
    public void Height_covers_every_group() => Assert.Equal((380.0, 8), (Layout.Height, Layout.Count));

    [Theory]
    [InlineData(50, 90, 60, 95, new[] { 0 })]                          // inside one tile
    [InlineData(50, 90, 150, 95, new[] { 0, 1 })]                      // two tiles of a row
    [InlineData(150, 90, 160, 200, new[] { 1, 4 })]                    // a column
    [InlineData(-500, -500, 900, 900, new[] { 0, 1, 2, 3, 4, 5, 6, 7 })] // everything
    [InlineData(10, 5, 290, 35, new int[0])]                           // only the header
    [InlineData(210, 145, 290, 235, new int[0])]                       // the empty cell after item 4
    [InlineData(150, 200, 160, 300, new[] { 4, 6 })]                   // across a group header
    [InlineData(99, 90, 101, 95, new int[0])]                          // the gap between two tiles
    [InlineData(97, 90, 101, 95, new[] { 0 })]                         // just reaches the first one
    [InlineData(400, 0, 500, 900, new int[0])]                         // right of the last column
    [InlineData(0, 900, 300, 950, new int[0])]                         // below the last row
    public void Touching_returns_the_tiles_under_the_rectangle(double l, double t, double r, double b, int[] expected) =>
        Assert.Equal(expected, Items(Layout.Touching(new TileRect(l, t, r, b))));

    [Theory]
    [InlineData(MarqueeMode.Replace, new[] { 3, 4, 5 })]
    [InlineData(MarqueeMode.Add, new[] { 0, 3, 4, 5, 8 })]
    [InlineData(MarqueeMode.Toggle, new[] { 0, 3, 4, 5, 8 })] // one was missing: the day is completed
    public void A_header_selects_its_group(MarqueeMode mode, int[] expected) =>
        Assert.Equal(expected, Items(IndexRanges.WithGroup([new(0, 1), new(4, 1), new(8, 1)], new IndexRange(3, 3), mode)));

    [Fact]
    public void Ctrl_on_a_header_takes_out_a_group_that_is_all_selected()
    {
        Assert.Equal([0, 1, 2, 6], Items(IndexRanges.WithGroup([new(0, 7)], new IndexRange(3, 3), MarqueeMode.Toggle)));
        Assert.Equal([2], Items(IndexRanges.WithGroup([new(2, 1)], new IndexRange(0, 0), MarqueeMode.Toggle)));
    }

    [Fact]
    public void Full_rows_are_a_single_run() => Assert.Equal([new IndexRange(0, 8)], Layout.Touching(new TileRect(0, 0, 300, 380)));

    [Fact]
    public void The_corners_can_come_in_any_order() => Assert.Equal(new TileRect(1, 2, 3, 4), TileRect.Between(3, 2, 1, 4));

    [Fact]
    public void Empty_groups_and_an_empty_grid_are_harmless()
    {
        var layout = new TileGridLayout([0, 2, 0, 1], 2, 10, 10, 5);
        Assert.Equal([0, 1, 2], Items(layout.Touching(new TileRect(-1, -1, 99, 99))));
        Assert.Equal((0.0, 10.0), layout.PositionOf(0));
        Assert.Equal((0.0, 30.0), layout.PositionOf(2));
        Assert.Empty(new TileGridLayout([], 4, 10, 10, 5).Touching(new TileRect(0, 0, 99, 99)));
    }

    /// <summary>The fast lookup must agree with checking every tile one by one, for any rectangle and grouping.</summary>
    [Fact]
    public void Touching_agrees_with_testing_every_tile()
    {
        var random = new Random(11);
        for (var round = 0; round < 400; round++)
        {
            var groups = Enumerable.Range(0, random.Next(1, 9)).Select(_ => random.Next(0, 14)).ToList();
            double w = random.Next(20, 60), h = random.Next(20, 60), header = random.Next(0, 30), gap = random.Next(0, 4);
            var layout = new TileGridLayout(groups, random.Next(1, 7), w, h, header, gap);
            var rect = TileRect.Between(random.Next(-50, 400), random.Next(-50, 900), random.Next(-50, 400), random.Next(-50, 900));
            var expected = Enumerable.Range(0, layout.Count).Where(i =>
            {
                var (x, y) = layout.PositionOf(i);
                return x + gap <= rect.Right && x + w - gap > rect.Left && y + gap <= rect.Bottom && y + h - gap > rect.Top;
            }).ToArray();
            Assert.Equal(expected, Items(layout.Touching(rect)));
        }
    }

    [Fact]
    public void Modes_combine_like_file_explorer()
    {
        IndexRange[] before = [new(0, 3), new(10, 2)];
        IndexRange[] touching = [new(2, 3)];
        Assert.Equal([2, 3, 4], Items(IndexRanges.Combine(before, touching, MarqueeMode.Replace)));
        Assert.Equal([0, 1, 2, 3, 4, 10, 11], Items(IndexRanges.Combine(before, touching, MarqueeMode.Add)));
        Assert.Equal([0, 1, 3, 4, 10, 11], Items(IndexRanges.Combine(before, touching, MarqueeMode.Toggle)));
        Assert.Equal([0, 1, 10, 11], Items(IndexRanges.Except(before, touching)));
    }

    [Fact]
    public void Range_operations_agree_with_sets()
    {
        var random = new Random(5);
        IReadOnlyList<IndexRange> Some() => IndexRanges.Normalize(Enumerable.Range(0, random.Next(0, 8)).Select(_ => new IndexRange(random.Next(0, 60), random.Next(0, 9))));
        for (var round = 0; round < 500; round++)
        {
            var (a, b) = (Some(), Some());
            var (sa, sb) = (Items(a).ToHashSet(), Items(b).ToHashSet());
            Assert.Equal(sa.Union(sb).Order(), Items(IndexRanges.Combine(a, b, MarqueeMode.Add)));
            Assert.Equal(sa.Except(sb).Union(sb.Except(sa)).Order(), Items(IndexRanges.Combine(a, b, MarqueeMode.Toggle)));
            Assert.Equal(sa.Except(sb).Order(), Items(IndexRanges.Except(a, b)));
            Assert.Equal(sa.Count, IndexRanges.Count(a));
        }
    }

    [Fact]
    public void Scrolling_starts_near_the_edge_and_speeds_up_outside()
    {
        Assert.Equal(0, EdgeScroll.Speed(300, 600));
        Assert.True(EdgeScroll.Speed(590, 600) > 0);
        Assert.True(EdgeScroll.Speed(10, 600) < 0);
        Assert.True(EdgeScroll.Speed(700, 600) > EdgeScroll.Speed(600, 600));
        Assert.Equal(-EdgeScroll.Speed(700, 600), EdgeScroll.Speed(-100, 600), 6);
        Assert.Equal(6000, EdgeScroll.Speed(5000, 600));
        Assert.Equal(0, EdgeScroll.Speed(5, 0));
    }
}
