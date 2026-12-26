using Microsoft.Extensions.Logging.Abstractions;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Library;
using PhotosWindows.Infrastructure.Settings;
using PhotosWindows.Integration.Tests.Support;

namespace PhotosWindows.Integration.Tests;

public class WindowPlacementTests
{
    private static readonly ScreenRect Main = new(0, 0, 1920, 1040);
    private static readonly ScreenRect Left = new(-2560, 100, 2560, 1400);

    private static ScreenRect Restore(SavedWindow? saved, params ScreenRect[] areas) => WindowPlacement.Restore(saved, areas.Length == 0 ? [Main] : areas, Main);

    [Fact]
    public void The_first_time_it_is_centred_on_the_main_monitor()
    {
        Assert.Equal(new ScreenRect(260, 70, 1400, 900), Restore(null));
        var small = new ScreenRect(0, 0, 1000, 700);
        Assert.Equal(new ScreenRect(50, 35, 900, 630), WindowPlacement.Restore(null, [small], small));
    }

    [Fact]
    public void It_opens_where_it_was_closed()
    {
        Assert.Equal(new ScreenRect(200, 150, 1100, 800), Restore(new(200, 150, 1100, 800, false)));
        Assert.Equal(new ScreenRect(-2300, 300, 1500, 1000), Restore(new(-2300, 300, 1500, 1000, true), Main, Left));
        // Next to the edges the invisible borders of the window are outside the screen.
        Assert.Equal(new ScreenRect(-8, 0, 976, 1048), Restore(new(-8, 0, 976, 1048, false)));
        // Partly outside, but its title bar can be taken.
        Assert.Equal(new ScreenRect(1700, 900, 1100, 800), Restore(new(1700, 900, 1100, 800, false)));
    }

    [Theory]
    [InlineData(-2300, 300)]   // the monitor on the left is no longer connected
    [InlineData(1900, 100)]    // only a strip of 20 pixels would be seen
    [InlineData(100, 1030)]    // below the taskbar
    [InlineData(100, -700)]    // its title bar would be above the screen
    public void It_never_opens_where_it_cannot_be_reached(int x, int y) => Assert.Equal(Restore(null), Restore(new(x, y, 1500, 1000, false)));

    [Fact]
    public void A_window_of_a_larger_monitor_is_made_to_fit()
    {
        Assert.Equal(new ScreenRect(0, 0, 1920, 1040), Restore(new(100, 100, 2500, 1390, false)));
        Assert.Equal(new ScreenRect(300, 0, 1200, 1040), Restore(new(300, 200, 1200, 1390, false)));
    }

    [Fact]
    public void The_smallest_window_grows_with_the_scale_but_fits_the_monitor()
    {
        Assert.Equal((760, 520), WindowPlacement.Smallest(1, Main));
        Assert.Equal((950, 650), WindowPlacement.Smallest(1.25, Main));
        Assert.Equal((1366, 728), WindowPlacement.Smallest(2, new ScreenRect(0, 0, 1366, 728)));
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, 900)]
    [InlineData(160, 28)] // the size of a minimised window
    public void A_damaged_size_is_ignored(int width, int height) => Assert.Equal(Restore(null), Restore(new(100, 100, width, height, false)));

    [Fact]
    public async Task Settings_changed_at_the_same_time_do_not_overwrite_each_other()
    {
        await using var host = new TestHost();
        var paths = host.Get<IAppPaths>();
        var store = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance);
        await Task.WhenAll(
            Task.Run(() => { for (var i = 1; i <= 200; i++) store.Update(s => s with { GridItemSize = s.GridItemSize + 1 }); }),
            Task.Run(() => { for (var i = 1; i <= 200; i++) store.Update(s => s with { SlideshowSeconds = s.SlideshowSeconds + 1 }); }));
        store.Update(s => s with { Window = new SavedWindow(-5, 6, 700, 500, true) });

        var read = new JsonSettingsStore(paths, NullLogger<JsonSettingsStore>.Instance).Load();
        Assert.Equal((380, 203, new SavedWindow(-5, 6, 700, 500, true)), (read.GridItemSize, read.SlideshowSeconds, read.Window));
    }
}
