using PhotosWindows.Application.Viewing;
using PhotosWindows.Domain;

namespace PhotosWindows.Integration.Tests;

public class ViewerLogicTests
{
    // ---------------- Which photo ----------------

    [Fact]
    public void It_goes_from_one_photo_to_the_next_and_stops_at_the_ends()
    {
        var photos = new ViewerSequence([10, 20, 30], 1);
        Assert.Equal((20, true, true), (photos.Current, photos.HasPrevious, photos.HasNext));
        Assert.True(photos.Move(1));
        Assert.Equal((30, false), (photos.Current, photos.HasNext));
        Assert.False(photos.Move(1));
        Assert.Equal(30, photos.Current);
        Assert.True(photos.Move(-1));
        Assert.True(photos.Move(-1));
        Assert.False(photos.Move(-1));
        Assert.Equal((10, false), (photos.Current, photos.HasPrevious));
    }

    [Theory]
    [InlineData(-4, 10)]
    [InlineData(99, 30)]
    public void A_position_that_does_not_exist_is_the_nearest_one(int index, long expected) => Assert.Equal(expected, new ViewerSequence([10, 20, 30], index).Current);

    [Fact]
    public void With_no_photos_there_is_nothing_to_show()
    {
        var photos = ViewerSequence.Empty;
        Assert.Equal((null, false, false, null), (photos.Current, photos.HasPrevious, photos.HasNext, photos.Expected));
        Assert.False(photos.Move(1));
        photos.Remove(10);
        Assert.False(photos.Restore([10]));
    }

    [Fact]
    public void The_photo_prepared_is_the_following_one_in_the_direction_of_the_user()
    {
        var photos = new ViewerSequence([10, 20, 30, 40], 1);
        Assert.Equal(30, photos.Expected); // just opened
        photos.Move(1);
        Assert.Equal(40, photos.Expected);
        photos.Move(-1);
        Assert.Equal(10, photos.Expected);
        photos.Move(-1);
        Assert.Null(photos.Expected);
    }

    [Fact]
    public void Deleting_shows_the_next_photo_and_undoing_it_the_deleted_one_in_its_place()
    {
        var photos = new ViewerSequence([10, 20, 30], 1);
        photos.Remove(20);
        Assert.Equal(30, photos.Current);
        photos.Remove(30);
        Assert.Equal(10, photos.Current); // it was the last one
        Assert.False(photos.Restore([20])); // the last one deleted is undone first
        Assert.True(photos.Restore([30]));
        Assert.Equal((30L, 1), (photos.Current, photos.Index));
        Assert.True(photos.Restore([20]));
        Assert.Equal([10, 20, 30], photos.Ids);
        Assert.Equal(20, photos.Current);
        Assert.False(photos.Restore([20]));
    }

    [Fact]
    public void Deleting_the_only_photo_leaves_nothing()
    {
        var photos = new ViewerSequence([10], 0);
        photos.Remove(10);
        Assert.Null(photos.Current);
        Assert.True(photos.Restore([10]));
        Assert.Equal(10, photos.Current);
    }

    /// <summary>The user goes on to another photo while the first one is still being deleted: the viewer used to take out the new one.</summary>
    [Fact]
    public void A_photo_deleted_when_it_is_no_longer_on_screen_does_not_change_what_is_seen()
    {
        var photos = new ViewerSequence([10, 20, 30, 40], 1);
        photos.Move(1);
        photos.Remove(20);
        Assert.Equal((30L, 1), (photos.Current, photos.Index));
        photos.Remove(40);
        Assert.Equal((30L, 1), (photos.Current, photos.Index));
        photos.Remove(99);
        Assert.Equal([10, 30], photos.Ids);
    }

    // ---------------- How many pixels ----------------

    [Theory]
    [InlineData(1, 1920)]
    [InlineData(0.5, 1920)] // smaller than the window needs no fewer
    [InlineData(2, 3840)]
    [InlineData(10, 4032)] // never more than the photo has
    public void The_pixels_needed_are_those_of_the_screen_up_to_those_of_the_photo(double zoom, int expected) =>
        Assert.Equal(expected, new ViewerResolution(4032, 3024, 1920).Needed(zoom));

    [Fact]
    public void A_photo_of_unknown_size_is_asked_for_what_the_screen_needs()
    {
        var photo = new ViewerResolution(0, 0, 1920);
        Assert.Equal((0, 3840, 4096), (photo.LongSide, photo.Needed(2), photo.Whole(4)));
        Assert.Equal(320, new ViewerResolution(0, 0, 0).Needed(1)); // the window has not been measured yet
    }

    [Fact]
    public void Only_a_photo_bigger_than_what_is_kept_whole_needs_a_part()
    {
        Assert.False(new ViewerResolution(4032, 3024, 1920).NeedsPart(8, 2048));
        var big = new ViewerResolution(12000, 9000, 1920);
        Assert.False(big.NeedsPart(2, 4096)); // 3840: the whole picture has them
        Assert.True(big.NeedsPart(3, 4096)); // 5760
        Assert.Equal(4096, big.Whole(3));
    }

    [Fact]
    public void The_part_has_a_margin_and_its_edges_are_whole_pixels_of_the_photo()
    {
        var photo = new ViewerResolution(12000, 9000, 1920);
        var random = new Random(7);
        for (var i = 0; i < 500; i++)
        {
            var (w, h) = (0.02 + random.NextDouble() * 0.3, 0.02 + random.NextDouble() * 0.3);
            var visible = new NormalizedRect(random.NextDouble() * (1 - w), random.NextDouble() * (1 - h), w, h);
            var needed = photo.Needed(3 + random.NextDouble() * 4);
            var part = photo.Part(visible, needed);

            Assert.InRange(part.X, 0, visible.X);
            Assert.InRange(part.Y, 0, visible.Y);
            Assert.InRange(part.X + part.Width, visible.X + visible.Width, 1 + 1e-9);
            Assert.InRange(part.Y + part.Height, visible.Y + visible.Height, 1 + 1e-9);
            Assert.True(ViewerResolution.Covers(part, needed, visible, needed));
            var scale = needed / 12000.0;
            foreach (var (edge, size) in new[] { (part.X, 12000), (part.X + part.Width, 12000), (part.Y, 9000), (part.Y + part.Height, 9000) })
            {
                var pixels = edge * Math.Round(size * scale);
                Assert.Equal(Math.Round(pixels), pixels, 6);
            }

            // A 4K window at 100 %: the margin gives way before the memory goes over 12 MP (plus the 2 % always kept).
            var megapixels = part.Width * part.Height * needed * needed * 0.75 / 1e6;
            Assert.True(megapixels < Math.Max(12.1, visible.Width * visible.Height * needed * needed * 0.75 / 1e6 * 1.1), $"{megapixels} MP");
        }
    }

    [Fact]
    public void A_part_serves_while_it_covers_what_is_seen_with_enough_pixels()
    {
        var part = new NormalizedRect(0.2, 0.2, 0.4, 0.4);
        Assert.True(ViewerResolution.Covers(part, 6000, new NormalizedRect(0.25, 0.25, 0.3, 0.3), 6200));
        Assert.False(ViewerResolution.Covers(part, 6000, new NormalizedRect(0.25, 0.25, 0.3, 0.3), 7000)); // more zoom
        Assert.False(ViewerResolution.Covers(part, 6000, new NormalizedRect(0.1, 0.25, 0.3, 0.3), 6000)); // moved out of it
        Assert.False(ViewerResolution.Covers(part, 6000, new NormalizedRect(0.25, 0.35, 0.3, 0.3), 6000));
    }
}
