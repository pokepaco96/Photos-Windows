using System.Drawing;
using System.Globalization;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PhotosWindows.UIAutomation.Tests;

/// <summary>Undoing a change, selecting a whole day, and what the app remembers between sessions.</summary>
public sealed partial class EndToEndTests
{
    private void WaitUndoNotice(string expected) =>
        App.WaitUntil(() => App.TryFindById("UndoNotice_Text") is { } t && t.Name.Contains(expected, StringComparison.OrdinalIgnoreCase), $"the notice '{expected}'", TimeSpan.FromSeconds(10));

    private static void CtrlZ() => AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);

    [Fact, Step(86)]
    public void S86_Undo_in_the_library() => Run(86, "Undo: delete, hide, favourite and remove from an album, with Ctrl+Z and with the button of the notice", ["imported-copy", "albums"], null, () =>
    {
        const string photo = "IMG_0003.jpg";
        Nav("Nav_All");
        SelectTiles(photo);
        Command("Cmd_Delete");
        App.DialogButton();
        App.WaitUntil(() => !TileExists(photo), "the photo to leave the library");
        WaitUndoNotice("Recently Deleted");
        App.Screenshot("86_deleted");
        CtrlZ();
        App.WaitUntil(() => TileExists(photo), "Ctrl+Z to bring the photo back");
        WaitUndoNotice("undone");
        App.Screenshot("86_undone");

        SelectTiles(photo);
        Command("Cmd_Hide");
        App.WaitUntil(() => !TileExists(photo), "the photo to be hidden");
        WaitUndoNotice("hidden");
        App.Click("UndoNotice_Undo");
        App.WaitUntil(() => TileExists(photo), "the button to show the photo again");

        SelectTiles(photo);
        Command("Cmd_Favorite");
        App.WaitUntil(() => Tile(photo).Name.Contains("favorite", StringComparison.OrdinalIgnoreCase), "the photo to be a favourite");
        CtrlZ();
        App.WaitUntil(() => !Tile(photo).Name.Contains("favorite", StringComparison.OrdinalIgnoreCase), "Ctrl+Z to take the favourite off");

        // In a text box Ctrl+Z belongs to the text: the library does not change.
        SelectTiles(photo);
        Command("Cmd_Favorite");
        App.WaitUntil(() => Tile(photo).Name.Contains("favorite", StringComparison.OrdinalIgnoreCase), "the photo to be a favourite again");
        var box = App.Find("SearchBox");
        (box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box).Focus();
        CtrlZ();
        Thread.Sleep(1000);
        if (!Tile(photo).Name.Contains("favorite", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Ctrl+Z in the search box undid a change of the library.");
        App.Find("AssetsGrid").Focus();
        CtrlZ();
        App.WaitUntil(() => !Tile(photo).Name.Contains("favorite", StringComparison.OrdinalIgnoreCase), "Ctrl+Z outside the box to undo it");

        Nav("Nav_Albums");
        App.MouseClick(App.Find("AlbumCard_Viaje QA"));
        App.WaitUntil(() => App.TextOf("PageTitle") == "Viaje QA", "the album to open");
        WaitLibraryIdle();
        var before = VisibleTiles();
        SelectTiles(before[0]);
        Command("Cmd_RemoveFromAlbum");
        App.WaitUntil(() => !TileExists(before[0]), "the photo to leave the album");
        CtrlZ();
        App.WaitUntil(() => VisibleTiles().SequenceEqual(before), "Ctrl+Z to put it back in its place");
    });

    [Fact, Step(87)]
    public void S87_Undo_in_the_viewer() => Run(87, "Undo in the viewer: a deleted photo comes back to the screen; Ctrl+Z does not change the zoom", ["viewer"], null, () =>
    {
        const string photo = "IMG_0003.jpg";
        Nav("Nav_All");
        OpenInViewer(photo);
        AppSession.Keys(VirtualKeyShort.DELETE);
        App.DialogButton();
        App.WaitUntil(() => App.Exists("Viewer_FileName") && App.TextOf("Viewer_FileName") != photo, "the next photo after deleting");
        WaitUndoNotice("Recently Deleted");
        App.Screenshot("87_deleted");
        CtrlZ();
        App.WaitUntil(() => App.TextOf("Viewer_FileName") == photo, "Ctrl+Z to bring the deleted photo back to the screen");
        App.Screenshot("87_undone");
        BackToLibrary();
        App.WaitUntil(() => TileExists(photo), "the photo in the library");
    });

    [Fact, Step(88)]
    public void S88_Select_a_whole_day() => Run(88, "Library: the header of a day selects its photos; Ctrl adds and takes out; Ctrl+Shift+A from the keyboard", ["library"], null, () =>
    {
        Nav("Nav_All");
        App.Find("AssetsGrid").Patterns.Scroll.PatternOrDefault?.SetScrollPercent(-1, 0);
        Thread.Sleep(500);
        var headers = App.FindAll(cf => cf.ByAutomationId("Library_GroupHeader")).Where(h => !h.Properties.IsOffscreen.ValueOrDefault).OrderBy(h => h.BoundingRectangle.Top).Take(2).ToList();
        if (headers.Count < 2) throw new InvalidOperationException("Two days are needed on the screen.");
        int Photos(AutomationElement header) => int.Parse(System.Text.RegularExpressions.Regex.Match(header.Name[(header.Name.LastIndexOf(',') + 1)..], @"\d+").Value, CultureInfo.InvariantCulture);
        var (first, second) = (Photos(headers[0]), Photos(headers[1]));
        void Click(AutomationElement header)
        {
            var r = header.BoundingRectangle;
            Mouse.Click(new Point(r.Left + 20, r.Top + r.Height / 2));
            Thread.Sleep(500);
        }

        void Expect(int count, string after)
        {
            if (SelectedCount() != count) throw new InvalidOperationException($"After {after} there are {SelectedCount()} photos selected instead of {count}.");
        }

        Click(headers[0]);
        App.Screenshot("88_day");
        Expect(first, "clicking the first day");
        using (Keyboard.Pressing(VirtualKeyShort.CONTROL)) Click(headers[1]);
        Expect(first + second, "Ctrl + the second day");
        using (Keyboard.Pressing(VirtualKeyShort.CONTROL)) Click(headers[0]);
        Expect(second, "Ctrl + the first day again");
        Click(headers[0]);
        Expect(first, "clicking the first day alone");

        var tile = TilesOnScreen().OrderBy(t => t.Bounds.Top).ThenBy(t => t.Bounds.Left).First().Bounds;
        Mouse.Click(new Point(tile.Left + tile.Width / 2, tile.Top + tile.Height / 2));
        Thread.Sleep(300);
        Expect(1, "clicking a photo");
        if (first > 1)
        {
            AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_A);
            Thread.Sleep(500);
            Expect(first, "Ctrl+Shift+A");
        }

        AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.SHIFT, VirtualKeyShort.KEY_A);
        Thread.Sleep(500);
        Expect(0, "Ctrl+Shift+A with the whole day selected");
    });

    [Fact, Step(89)]
    public void S89_Settings_and_window_are_remembered() => Run(89, "The order of the library, the seconds of slideshows, and the place and size of the window are kept after restarting", ["library"], null, () =>
    {
        static bool InSearchBox(AutomationElement? e)
        {
            for (; e is not null; e = e.Parent)
            {
                if (e.Properties.AutomationId.ValueOrDefault == "SearchBox") return true;
            }

            return false;
        }

        string FirstTile() => TilesOnScreen().OrderBy(t => t.Bounds.Top).ThenBy(t => t.Bounds.Left).First().Name;
        void Top()
        {
            Nav("Nav_All");
            WaitLibraryIdle();
            App.Find("AssetsGrid").Patterns.Scroll.PatternOrDefault?.SetScrollPercent(-1, 0);
            Thread.Sleep(700);
        }

        Top();
        var newest = FirstTile();
        try
        {
            OpenSettings();
            App.SelectComboIndex("Settings_Order", 1);
            App.SetText("Settings_SlideshowSeconds", "7");
            App.Find("Settings_Order").Focus();
            Thread.Sleep(500);
            App.Screenshot("89_settings");
            Top();
            var oldest = FirstTile();
            if (oldest == newest) throw new InvalidOperationException($"The library still starts with {newest}.");
            App.Screenshot("89_oldest_first");

            App.MoveWindow(140, 90, 1120, 760);
            Thread.Sleep(700);
            qa.CloseApp();
            qa.Launch();
            App.Find("AssetsGrid", TimeSpan.FromSeconds(40));
            WaitLibraryIdle();
            var place = App.MainWindow.BoundingRectangle;
            qa.Evidence.Log("window after restarting: " + place);
            if (place != new Rectangle(140, 90, 1120, 760)) throw new InvalidOperationException($"The window opened at {place}.");
            Top();
            if (FirstTile() != oldest) throw new InvalidOperationException("The order of the library was not kept.");

            // Smaller than this, buttons and texts would be left out.
            App.MoveWindow(140, 90, 300, 200);
            Thread.Sleep(700);
            var smallest = App.MainWindow.BoundingRectangle;
            qa.Evidence.Log("the smallest window: " + smallest);
            App.Screenshot("89_smallest");
            var photos = App.Find("AssetsGrid").BoundingRectangle;
            AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_F);
            App.WaitUntil(() => InSearchBox(App.Automation.FocusedElement()), "Ctrl+F to go to the search box, which the narrow pane hides");
            AppSession.Keys(VirtualKeyShort.ESCAPE);
            App.MoveWindow(place.X, place.Y, place.Width, place.Height);
            Thread.Sleep(700);
            if (smallest.Width < 760 || smallest.Height < 520) throw new InvalidOperationException($"The window can be made {smallest.Width}×{smallest.Height}.");
            if (photos.Width < 600 || photos.Height < 250) throw new InvalidOperationException($"In the smallest window the photos have {photos.Width}×{photos.Height}.");

            App.MainWindow.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Maximized);
            Thread.Sleep(700);
            qa.CloseApp();
            qa.Launch();
            App.Find("AssetsGrid", TimeSpan.FromSeconds(40));
            if (App.MainWindow.Patterns.Window.Pattern.WindowVisualState.Value != WindowVisualState.Maximized) throw new InvalidOperationException("The window was closed maximised and did not open so.");
            App.MainWindow.Patterns.Window.Pattern.SetWindowVisualState(WindowVisualState.Normal);
            Thread.Sleep(700);
            if (App.MainWindow.BoundingRectangle != place) throw new InvalidOperationException($"Restored from maximised it is at {App.MainWindow.BoundingRectangle} instead of {place}.");

            OpenSettings();
            if (App.Find("Settings_SlideshowSeconds").FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) is not { } seconds || !seconds.AsTextBox().Text.StartsWith('7')) throw new InvalidOperationException("The seconds of slideshows were not kept.");
        }
        catch (Exception ex)
        {
            qa.Evidence.Log("failed: " + ex.Message); // what follows may fail as well and hide it
            throw;
        }
        finally
        {
            // Also when something fails: the scenarios that follow count on the usual order. They run in this smaller window, so that both sizes are used.
            OpenSettings();
            App.SelectComboIndex("Settings_Order", 0);
            App.SetText("Settings_SlideshowSeconds", "3");
        }

        Top();
        if (FirstTile() != newest) throw new InvalidOperationException("Back to the usual order the library does not start with the newest photo.");
    });

    /// <summary>
    /// The grid keeps its own selection because WinUI took 18 s to select 50,000 photos. WinUI then never takes out what is left
    /// over when a selection made with Shift shrinks, and in an album it would move one photo when two are dragged.
    /// </summary>
    [Fact, Step(90)]
    public void S90_Extend_shrink_and_reorder() => Run(90, "Library: Shift extends and shrinks the selection, Ctrl+A selects everything and Escape nothing; in an album, two photos are dragged to another place together", ["library"], null, () =>
    {
        static Point Center((string Name, Rectangle Bounds, bool Selected) t) => new(t.Bounds.Left + t.Bounds.Width / 2, t.Bounds.Top + t.Bounds.Height / 2);
        List<(string Name, Rectangle Bounds, bool Selected)> InOrder() => TilesOnScreen().OrderBy(t => t.Bounds.Top).ThenBy(t => t.Bounds.Left).ToList();
        void ClickAt(Point at, params VirtualKeyShort[] keys)
        {
            foreach (var key in keys) Keyboard.Press(key);
            Thread.Sleep(150);
            Press(at);
            Release();
            foreach (var key in keys) Keyboard.Release(key);
            Thread.Sleep(300);
        }

        void Expect(int first, int last, string when)
        {
            var wrong = InOrder().Select((t, i) => (t, i)).Where(x => x.t.Selected != (x.i >= first && x.i <= last)).Select(x => $"{x.i} {x.t.Name}").ToList();
            if (wrong.Count > 0 || SelectedCount() != last - first + 1) throw new InvalidOperationException($"{when}: {SelectedCount()} selected instead of tiles {first} to {last}; wrong: {string.Join(", ", wrong.Take(5))}");
        }

        Nav("Nav_All");
        WaitLibraryIdle();
        App.SetSlider("Library_Zoom", 90); // enough photos on screen also when every day has one
        App.Find("AssetsGrid").Patterns.Scroll.PatternOrDefault?.SetScrollPercent(-1, 0);
        Thread.Sleep(900);
        var tiles = InOrder();
        ClickAt(Center(tiles[1]));
        ClickAt(Center(tiles[3]), VirtualKeyShort.SHIFT);
        Expect(1, 3, "Shift + click");
        ClickAt(Center(tiles[2]), VirtualKeyShort.SHIFT);
        Expect(1, 2, "Shift + click nearer");
        ClickAt(Center(tiles[0]), VirtualKeyShort.SHIFT);
        Expect(0, 1, "Shift + click on the other side");
        AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        Thread.Sleep(500);
        var all = Regex.Matches(App.TextOf("LibrarySubtitle"), @"\d+").Sum(m => int.Parse(m.Value, CultureInfo.InvariantCulture));
        if (SelectedCount() != all || InOrder().Any(t => !t.Selected)) throw new InvalidOperationException($"Ctrl+A selected {SelectedCount()} of {all}.");
        App.Screenshot("90_all");
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        Thread.Sleep(400);
        if (SelectedCount() != 0 || InOrder().Any(t => t.Selected)) throw new InvalidOperationException($"Escape left {SelectedCount()} selected.");

        // An album made by hand with the first four.
        Nav("Nav_Albums");
        App.Click("Albums_NewAlbumButton");
        App.SetText("PromptTextBox", "Orden QA");
        App.DialogButton("PrimaryButton");
        App.Find("AlbumCard_Orden QA");
        Nav("Nav_All");
        WaitLibraryIdle();
        ClickAt(Center(InOrder()[0]));
        ClickAt(Center(InOrder()[3]), VirtualKeyShort.SHIFT);
        Command("Cmd_AddToAlbum");
        App.SelectComboIndex("AlbumPicker_Combo", App.Find("AlbumPicker_Combo").AsComboBox().Items.ToList().FindIndex(i => i.Name.Contains("Orden QA", StringComparison.Ordinal)));
        App.DialogButton("PrimaryButton");
        Nav("Nav_Albums");
        App.MouseClick(App.Find("AlbumCard_Orden QA"));
        App.WaitUntil(() => App.TextOf("PageTitle") == "Orden QA", "the album to open");
        WaitLibraryIdle();
        App.WaitUntil(() => TilesOnScreen().Count == 4, "the four photos of the album");
        Thread.Sleep(500);
        var before = InOrder();
        ClickAt(Center(before[0]));
        ClickAt(Center(before[1]), VirtualKeyShort.SHIFT);
        Expect(0, 1, "In the album, Shift + click");
        Press(Center(before[0]));
        DragTo(Center(before[0]), new Point(before[3].Bounds.Left + before[3].Bounds.Width - 8, Center(before[3]).Y), 900);
        Thread.Sleep(900);
        App.Screenshot("90_dragging");
        Release();
        Thread.Sleep(1200);
        var after = InOrder().Select(t => t.Name).ToList();
        qa.Evidence.Log("before: " + string.Join(", ", before.Select(t => t.Name)) + " | after: " + string.Join(", ", after));
        var (one, two) = (after.IndexOf(before[0].Name), after.IndexOf(before[1].Name));
        if (one < 1 || two != one + 1 || after.Count != 4) throw new InvalidOperationException("The two photos were not moved together: " + string.Join(", ", after));
        App.Screenshot("90_moved");
        Nav("Nav_Albums");
        App.MouseClick(App.Find("AlbumCard_Orden QA"));
        App.WaitUntil(() => TilesOnScreen().Count == 4, "the album again");
        Thread.Sleep(500);
        if (!InOrder().Select(t => t.Name).SequenceEqual(after)) throw new InvalidOperationException("The order was not saved: " + string.Join(", ", InOrder().Select(t => t.Name)));
        App.SetSlider("Library_Zoom", 180);
    });
}
