using System.Text.RegularExpressions;

namespace PhotosWindows.Integration.Tests;

/// <summary>
/// A page that was left goes from memory. .NET sees the circles between its objects and those of the page, but not those that
/// go through other objects of Windows: the timer of the DispatcherQueue keeps who listens to it, and a page that keeps the
/// timer stayed there with all its photos, one more for each visit. The label that a slider shows while it moves is a small
/// window that WinUI does not give back whole. Reads the code of the app.
/// </summary>
public sealed partial class PageLifetimeTests
{
    [GeneratedRegex(@"DispatcherQueueTimer|DispatcherQueue\s*\.\s*CreateTimer")]
    private static partial Regex TimerThatKeepsItsPage();

    private static string Views()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "PhotosWindows.sln"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new InvalidOperationException("Repository root not found."), "src", "PhotosWindows.App", "Views");
    }

    [Fact]
    public void Pages_use_the_timer_that_lets_them_go()
    {
        var files = Directory.GetFiles(Views(), "*.cs");
        Assert.Contains(files, f => File.ReadAllText(f).Contains("new DispatcherTimer", StringComparison.Ordinal));
        Assert.Empty(files.Where(f => TimerThatKeepsItsPage().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName));
    }

    [GeneratedRegex(@"<Slider\b(?![^>]*IsThumbToolTipEnabled=""False"")[^>]*>")]
    private static partial Regex SliderWithItsLabel();

    [Fact]
    public void Sliders_do_not_open_their_label()
    {
        var pages = Directory.GetFiles(Views(), "*.xaml").Select(f => (Name: Path.GetFileName(f), Text: File.ReadAllText(f))).ToList();
        Assert.Contains(pages, p => p.Text.Contains("<Slider ", StringComparison.Ordinal));
        Assert.Empty(pages.SelectMany(p => SliderWithItsLabel().Matches(p.Text).Select(m => $"{p.Name}: {m.Value}")));
        Assert.Matches(SliderWithItsLabel(), "<Slider Minimum=\"0\"\n Maximum=\"3\" />");
    }

    /// <summary>
    /// Giving up by hand the native reference of a Windows object leaves its dead wrapper at that address, and the next object
    /// made there comes out disposed: 95 of 4,000 pictures failed, and the app closed when it was a piece of a page.
    /// </summary>
    [Fact]
    public void Native_references_are_left_to_the_garbage_collector()
    {
        var app = Directory.GetParent(Views())!.FullName;
        var files = Directory.GetFiles(app, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(files);
        Assert.Empty(files.Where(f => NativeReferenceGivenUp().IsMatch(File.ReadAllText(f))).Select(Path.GetFileName));
        Assert.Matches(NativeReferenceGivenUp(), "((WinRT.IWinRTObject)bitmap).NativeObject.Dispose();");
    }

    [GeneratedRegex(@"NativeObject\s*\??\.\s*Dispose")]
    private static partial Regex NativeReferenceGivenUp();

    [Theory]
    [InlineData("private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dates;")]
    [InlineData("_dates = DispatcherQueue.CreateTimer();")]
    public void The_check_finds_what_it_looks_for(string code) => Assert.Matches(TimerThatKeepsItsPage(), code);
}
