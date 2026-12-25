using PhotosWindows.Domain;
using Xunit;

namespace PhotosWindows.Domain.Tests;

public sealed class MarqueeDragTests
{
    // Two days of 5 and 4 photos, 3 per row, tiles of 100 × 100, headers of 40.
    private static readonly TileGridLayout Layout = new([5, 4], 3, 100, 100, 40);

    private static int[] Items(IReadOnlyList<IndexRange> ranges) => [.. ranges.SelectMany(r => Enumerable.Range(r.First, r.Length))];

    private static MarqueeDrag Start(MarqueeMode mode = MarqueeMode.Replace, double shift = 0, params IndexRange[] before) => new(Layout, shift, (10, 50), mode, before);

    [Theory]
    [InlineData(4, 4, false)]
    [InlineData(-4, 4, false)]
    [InlineData(5, 0, true)]
    [InlineData(0, -5, true)]
    public void A_small_movement_is_still_a_click(double dx, double dy, bool drag) => Assert.Equal(drag, MarqueeDrag.IsDrag(dx, dy));

    [Fact]
    public void Only_what_differs_from_the_previous_place_is_changed()
    {
        var drag = Start();
        Assert.Equal([0, 1], Items(drag.MoveTo(150, 60, out _)!.Add));
        var wider = drag.MoveTo(250, 160, out var rectangle)!;
        Assert.Equal([2, 3, 4], Items(wider.Add));
        Assert.Empty(wider.Remove);
        Assert.Equal(new TileRect(10, 50, 250, 160), rectangle);
        var back = drag.MoveTo(20, 60, out _)!;
        Assert.Equal([1, 2, 3, 4], Items(back.Remove));
        Assert.Empty(back.Add);
        Assert.Equal([0], Items(drag.Selection));
    }

    [Fact]
    public void Nothing_is_reported_when_the_same_tiles_are_touched()
    {
        var drag = Start();
        Assert.NotNull(drag.MoveTo(150, 60, out _));
        Assert.Null(drag.MoveTo(150, 60, out _));
        Assert.Null(drag.MoveTo(160, 70, out _));
    }

    [Theory]
    [InlineData(MarqueeMode.Replace, new[] { 0, 1 })]
    [InlineData(MarqueeMode.Add, new[] { 0, 1, 7 })]
    [InlineData(MarqueeMode.Toggle, new[] { 0, 7 })]
    public void The_keys_say_what_happens_with_what_was_selected(MarqueeMode mode, int[] expected)
    {
        var drag = Start(mode, 0, new IndexRange(1, 1), new IndexRange(7, 1));
        drag.MoveTo(150, 60, out _);
        Assert.Equal(expected, Items(drag.Selection));
    }

    [Fact]
    public void Cancelling_brings_back_what_was_selected()
    {
        var drag = Start(MarqueeMode.Replace, 0, new IndexRange(6, 2));
        drag.MoveTo(250, 160, out _);
        var change = drag.Cancel()!;
        Assert.Equal([0, 1, 2, 3, 4], Items(change.Remove));
        Assert.Equal([6, 7], Items(change.Add));
        Assert.Equal([6, 7], Items(drag.Selection));
        Assert.Null(drag.Cancel());
    }

    [Fact]
    public void The_real_tiles_can_be_lower_than_calculated_and_move_when_the_window_changes()
    {
        var drag = Start(MarqueeMode.Replace, shift: 30);
        Assert.Null(drag.MoveTo(50, 65, out _)); // the first row starts at 70
        Assert.Equal([0], Items(drag.MoveTo(50, 75, out _)!.Add));

        drag.Resize(new TileGridLayout([5, 4], 1, 100, 100, 40), 0);
        drag.MoveTo(50, 260, out _);
        Assert.Equal([0, 1, 2], Items(drag.Selection));
    }

    [Theory]
    [InlineData(75)]
    [InlineData(150)]
    public void The_grid_scrolls_the_same_distance_in_the_same_time_whatever_the_screen(int framesPerSecond)
    {
        var drag = Start();
        var offset = 1000.0;
        for (var i = 0; i <= framesPerSecond; i++) offset = drag.Scroll(TimeSpan.FromSeconds(i / (double)framesPerSecond), 648, 600, offset, 100_000) ?? offset;
        // Two zones past the edge: 300·2 + 700·4 pixels per second.
        Assert.InRange(offset, 1000 + 3400 - 60, 1000 + 3400 + 60);
    }

    [Fact]
    public void It_stops_at_the_end_and_away_from_the_edges()
    {
        var drag = Start();
        Assert.Null(drag.Scroll(TimeSpan.Zero, 700, 600, 990, 1000)); // the first frame only starts the clock
        Assert.Equal(1000, drag.Scroll(TimeSpan.FromSeconds(0.1), 700, 600, 990, 1000));
        Assert.Null(drag.Scroll(TimeSpan.FromSeconds(0.2), 700, 600, 1000, 1000));
        Assert.Null(drag.Scroll(TimeSpan.FromSeconds(0.3), 300, 600, 1000, 1000));
        Assert.Null(drag.Scroll(TimeSpan.FromSeconds(0.4), 700, 600, 0, 0)); // everything fits
    }

    [Fact]
    public void After_the_wheel_it_goes_on_from_where_the_grid_is()
    {
        var drag = Start();
        drag.Scroll(TimeSpan.Zero, 700, 600, 0, 10_000);
        drag.Scroll(TimeSpan.FromSeconds(0.1), 300, 600, 4000, 10_000); // away from the edge, moved with the wheel
        Assert.InRange(drag.Scroll(TimeSpan.FromSeconds(0.2), -100, 600, 4000, 10_000)!.Value, 3000, 3999);
    }
}
