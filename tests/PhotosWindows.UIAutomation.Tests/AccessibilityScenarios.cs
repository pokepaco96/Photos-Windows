using System.Collections.Concurrent;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;

namespace PhotosWindows.UIAutomation.Tests;

/// <summary>The app without a mouse, and what a screen reader is told.</summary>
public sealed partial class EndToEndTests
{
    private static string Describe(AutomationElement e) =>
        $"{e.Properties.ControlType.ValueOrDefault} '{e.Properties.Name.ValueOrDefault}' [{e.Properties.AutomationId.ValueOrDefault}]";

    private static string Key(AutomationElement e) => string.Join(".", e.Properties.RuntimeId.ValueOrDefault ?? []);

    private static readonly ControlType[] Reachable = [ControlType.Button, ControlType.CheckBox, ControlType.ComboBox, ControlType.Edit, ControlType.Slider, ControlType.Hyperlink, ControlType.SplitButton];

    /// <summary>
    /// Goes through the window with Tab until it comes back to where it started. Returns the controls on screen that never
    /// had the focus, and the ones that had it without a name.
    /// </summary>
    private (List<string> Missed, List<string> Nameless, int Stops) WalkWithTab()
    {
        var visited = new HashSet<string>();
        var nameless = new List<string>();
        string? first = null;
        var stops = 0;
        for (; stops < 150; stops++)
        {
            AppSession.Keys(VirtualKeyShort.TAB);
            var focused = App.Automation.FocusedElement();
            if (focused is null) continue;
            var key = Key(focused);
            if (key == first) break;
            first ??= key;
            visited.Add(key);
            if (string.IsNullOrWhiteSpace(focused.Properties.Name.ValueOrDefault)) nameless.Add(Describe(focused));
        }

        bool WasVisited(AutomationElement e)
        {
            // The text box of a search box or a number box has the focus for it, and the other way round.
            if (visited.Contains(Key(e))) return true;
            if (e.Parent is { } parent && visited.Contains(Key(parent))) return true;
            return e.FindAllDescendants().Any(d => visited.Contains(Key(d)));
        }

        bool InAList(AutomationElement e)
        {
            for (var p = e.Parent; p is not null; p = p.Parent)
            {
                // Inside a list the arrows go from one to the next; a header of the grid has Ctrl+Shift+A.
                if (p.Properties.ControlType.ValueOrDefault is ControlType.List or ControlType.DataGrid or ControlType.Tree or ControlType.TitleBar or ControlType.ScrollBar or ControlType.Spinner) return true;
            }

            return false;
        }

        var missed = App.MainWindow.FindAllDescendants()
            .Where(e => Reachable.Contains(e.Properties.ControlType.ValueOrDefault) && e.Properties.IsEnabled.ValueOrDefault && e.Properties.IsKeyboardFocusable.ValueOrDefault && !e.Properties.IsOffscreen.ValueOrDefault)
            .Where(e => !WasVisited(e) && !InAList(e)).Select(Describe).ToList();
        return (missed, nameless, stops);
    }

    [Fact, Step(97)]
    public void S97_Without_a_mouse() => Run(97, "Keyboard: every page is walked with Tab and everything with the focus has a name; after deleting, the next photo has the focus", ["library"], null, () =>
    {
        var problems = new List<string>();
        foreach (var page in new[] { "Nav_All", "Nav_Places", "Nav_Memories", "Nav_Albums", "Nav_Keywords", "Nav_Duplicates", "Nav_Trash", "Nav_Devices", "Nav_Imports", "Nav_Backup", "SettingsItem" })
        {
            if (page == "SettingsItem") OpenSettings();
            else Nav(page);
            (App.TryFindById(page) ?? App.Find("NavView")).Focus();
            var (missed, nameless, stops) = WalkWithTab();
            qa.Evidence.Log($"{page}: {stops} stops of Tab; never reached: {string.Join(", ", missed)}; without a name: {string.Join(", ", nameless)}");
            if (stops >= 150) problems.Add($"{page}: Tab never comes back to the beginning");
            problems.AddRange(missed.Select(m => $"{page}: {m} is not reached with Tab"));
            problems.AddRange(nameless.Select(n => $"{page}: {n} has no name"));
        }

        if (problems.Count > 0) throw new InvalidOperationException(string.Join("\n", problems));

        // Deleting photos one after the other, with the keyboard alone.
        Nav("Nav_All");
        WaitLibraryIdle();
        App.Find("AssetsGrid").Patterns.Scroll.PatternOrDefault?.SetScrollPercent(-1, 0);
        Thread.Sleep(600);
        List<string> Order() => TilesOnScreen().OrderBy(t => t.Bounds.Top).ThenBy(t => t.Bounds.Left).Select(t => t.Name["Tile_".Length..]).ToList();
        var order = Order();
        string Focused() => App.Automation.FocusedElement()?.Properties.AutomationId.ValueOrDefault ?? "nothing";
        Tile(order[0]).Focus();
        for (var i = 0; i < 2 && Focused() != "Tile_" + order[1]; i++)
        {
            AppSession.Keys(VirtualKeyShort.RIGHT);
            if (Focused().StartsWith("Tile_", StringComparison.Ordinal)) continue;
            // The header of a day is on the way: it says which one, and the space bar selects its photos.
            var header = App.Automation.FocusedElement();
            var name = header.Properties.Name.ValueOrDefault ?? string.Empty;
            qa.Evidence.Log("header with the focus: " + Describe(header));
            AppSession.Keys(VirtualKeyShort.SPACE);
            Thread.Sleep(300);
            if (!name.Contains("20", StringComparison.Ordinal) || !name.Contains("item", StringComparison.Ordinal) || SelectedCount() < 1) throw new InvalidOperationException($"With the focus on the header of a day, {Describe(header)}, the space bar selects {SelectedCount()}.");
        }

        AppSession.Keys(VirtualKeyShort.SPACE);
        Thread.Sleep(300);
        if (Focused() != "Tile_" + order[1] || SelectedCount() != 1) throw new InvalidOperationException($"The right arrow and the space bar leave the focus in {Focused()} with {SelectedCount()} selected.");
        var deleted = new List<string>();
        for (var i = 1; i <= 2; i++)
        {
            order = Order();
            deleted.Add(order[1]);
            AppSession.Keys(VirtualKeyShort.DELETE);
            App.DialogButton();
            App.WaitUntil(() => !App.Exists("Tile_" + order[1]), "the photo to leave the library");
            App.WaitUntil(() => Focused() == "Tile_" + order[2], $"the focus to go to the next photo, {order[2]} (it is in {Focused()})", TimeSpan.FromSeconds(5));
            App.Screenshot("97_focus_after_deleting");
            AppSession.Keys(VirtualKeyShort.SPACE);
            Thread.Sleep(300);
        }

        AppSession.Keys(VirtualKeyShort.ESCAPE);
        CtrlZ();
        App.WaitUntil(() => TileExists(deleted[1]), "Ctrl+Z to bring the second photo back");
        CtrlZ();
        App.WaitUntil(() => TileExists(deleted[0]), "Ctrl+Z to bring the first photo back");

        // An album deleted from its menu: the focus stays among the albums.
        Nav("Nav_Albums");
        foreach (var name in new[] { "Foco QA 1", "Foco QA 2" })
        {
            App.Click("Albums_NewAlbumButton");
            App.SetText("PromptTextBox", name);
            App.DialogButton("PrimaryButton");
            App.Find("AlbumCard_" + name);
        }

        foreach (var name in new[] { "Foco QA 1", "Foco QA 2" })
        {
            App.Find("AlbumCard_" + name).Focus();
            AppSession.Keys(VirtualKeyShort.SHIFT, VirtualKeyShort.F10);
            App.Click("Common_DeleteMenu");
            App.DialogButton();
            App.WaitUntil(() => !App.Exists("AlbumCard_" + name), "the album to be deleted");
            Thread.Sleep(500);
            qa.Evidence.Log("focus after deleting an album: " + Focused());
            // Another album, or the button for a new one when none is left.
            if (!Focused().StartsWith("AlbumCard_", StringComparison.Ordinal) && Focused() != "Albums_NewAlbumButton") throw new InvalidOperationException($"After deleting an album the focus is in {Focused()}.");
        }
    });

    [Fact, Step(98)]
    public void S98_What_a_screen_reader_is_told() => Run(98, "Screen readers: the selection, a change with undo and the end of a task are announced without moving the focus", ["library"], null, () =>
    {
        var said = new ConcurrentQueue<string>();
        using var handler = App.MainWindow.RegisterNotificationEvent(TreeScope.Subtree, (_, _, _, text, about) =>
        {
            said.Enqueue(text);
            qa.Evidence.Log($"announced ({about}): {text}");
        });
        void Heard(string expected, string when, TimeSpan? timeout = null) =>
            App.WaitUntil(() => said.Any(t => t.Contains(expected, StringComparison.OrdinalIgnoreCase)), $"'{expected}' to be announced {when}", timeout ?? TimeSpan.FromSeconds(10));

        Nav("Nav_All");
        WaitLibraryIdle();
        App.Find("AssetsGrid").Patterns.Scroll.PatternOrDefault?.SetScrollPercent(-1, 0);
        Thread.Sleep(600);
        var photos = TilesOnScreen().OrderBy(t => t.Bounds.Top).ThenBy(t => t.Bounds.Left).Select(t => t.Name["Tile_".Length..]).Take(3).ToArray();
        SelectTiles(photos);
        Heard("3", "after selecting three photos");
        var count = said.Count(t => t.Contains('3', StringComparison.Ordinal));
        if (count != 1) throw new InvalidOperationException($"The selection of three photos was announced {count} times.");
        Command("Cmd_Favorite");
        Heard("favorite", "after marking them");
        CtrlZ();
        Heard("undone", "after Ctrl+Z");
        App.Find("AssetsGrid").Focus();
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        Heard("Nothing selected", "after Escape");

        OpenSettings();
        said.Clear();
        App.Click("Settings_Verify");
        var result = WaitActivity();
        if (App.Exists("PrimaryButton") || App.Exists("CloseButton")) AppSession.Keys(VirtualKeyShort.ESCAPE);
        Heard("Checking library: All good", "at the end of the verification (" + result + ")");
        if (said.Any(t => t.Contains("Import", StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException("The result of the previous task was announced again: " + string.Join(" | ", said));
        DismissActivity();
    });
}
