using PhotosWindows.Domain;

namespace PhotosWindows.Domain.Tests;

public class RangeSelectionTests
{
    /// <summary>Thousands of random operations against the obvious (and slow) way of doing the same.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Does_the_same_as_a_list_of_flags(int seed)
    {
        var random = new Random(seed);
        var selection = new RangeSelection();
        var flags = Enumerable.Repeat(false, 60).ToList();
        for (var step = 0; step < 4000; step++)
        {
            var at = random.Next(flags.Count + 1);
            var count = random.Next(0, 9);
            switch (random.Next(9))
            {
                case 0 or 1 or 2:
                    count = Math.Min(count, flags.Count - at);
                    for (var i = at; i < at + count; i++) flags[i] = true;
                    selection.Select(new IndexRange(at, count));
                    break;
                case 3 or 4:
                    count = Math.Min(count, flags.Count - at);
                    for (var i = at; i < at + count; i++) flags[i] = false;
                    selection.Deselect(new IndexRange(at, count));
                    break;
                case 5 or 6 when flags.Count < 200:
                    flags.InsertRange(at, Enumerable.Repeat(false, count));
                    selection.Inserted(at, count);
                    break;
                case 7:
                    count = Math.Min(count, flags.Count - at);
                    flags.RemoveRange(at, count);
                    selection.Removed(at, count);
                    break;
                case 8 when random.Next(20) == 0:
                    selection.Clear();
                    for (var i = 0; i < flags.Count; i++) flags[i] = false;
                    break;
            }

            Assert.Equal(flags.Count(f => f), selection.Count);
            Assert.Equal(flags, Enumerable.Range(0, flags.Count).Select(selection.Contains));
            Assert.False(selection.Contains(flags.Count));
            Assert.False(selection.Contains(-1));
            Assert.All(selection.Ranges.Zip(selection.Ranges.Skip(1)), pair => Assert.True(pair.First.End < pair.Second.First, "runs that touch or overlap"));
            Assert.All(selection.Ranges, r => Assert.True(r.Length > 0));
        }
    }

    [Fact]
    public void Everything_is_one_run_however_many_photos_there_are()
    {
        var selection = new RangeSelection();
        selection.Select(new IndexRange(0, 100_000));
        Assert.Equal([new IndexRange(0, 100_000)], selection.Ranges);
        selection.Deselect(new IndexRange(0, int.MaxValue));
        Assert.Empty(selection.Ranges);
        Assert.Equal(0, selection.Count);
    }

    [Fact]
    public void Selecting_only_a_run_takes_out_the_rest()
    {
        var selection = new RangeSelection();
        selection.Select(new IndexRange(0, 50));
        selection.SelectOnly(new IndexRange(0, 1));
        Assert.Equal([new IndexRange(0, 1)], selection.Ranges);
        Assert.Equal(1, selection.Count);
    }

    [Fact]
    public void A_list_that_was_read_does_not_change_later()
    {
        var selection = new RangeSelection();
        selection.Select(new IndexRange(5, 10));
        var kept = selection.Ranges;
        selection.Inserted(0, 3);
        selection.Removed(9, 2);
        Assert.Equal([new IndexRange(5, 10)], kept);
    }
}
