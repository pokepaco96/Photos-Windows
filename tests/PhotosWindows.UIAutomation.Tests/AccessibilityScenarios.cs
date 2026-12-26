using System.Collections.Concurrent;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.WindowsAPI;

namespace PhotosWindows.UIAutomation.Tests;

/// <summary>The app without a mouse, and what a screen reader is told.</summary>
public sealed partial class EndToEndTests
{
    private static string Describe(AutomationElement e) =>
        $"{e.Properties.ControlType.ValueOrDefault} '{e.Properties.Name.ValueOrDefault}' [{e.Properties.AutomationId.ValueOrDefault}{e.Properties.ClassName.ValueOrDefault switch { { Length: > 0 } c => " " + c, _ => "" }}]";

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
        var order = new List<string>();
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
            order.Add(Describe(focused));
            if (string.IsNullOrWhiteSpace(focused.Properties.Name.ValueOrDefault)) nameless.Add(Describe(focused) + " after " + order.ElementAtOrDefault(order.Count - 2));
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
        if (missed.Count + nameless.Count > 0) qa.Evidence.Log("in this order: " + string.Join(" > ", order));
        return (missed, nameless, stops);
    }

    /// <summary>Size and mean colour of what is seen of the photo in the editor, whose background is nearly black.</summary>
    private (int Width, int Height, int Red, int Green, int Blue) EditorPicture()
    {
        App.MainWindow.SetForeground();
        Thread.Sleep(900);
        using var image = FlaUI.Core.Capturing.Capture.Rectangle(App.Find("Editor_Preview").BoundingRectangle);
        var bitmap = image.Bitmap;
        int left = int.MaxValue, top = int.MaxValue, right = -1, bottom = -1;
        long red = 0, green = 0, blue = 0, count = 0;
        for (var y = 0; y < bitmap.Height; y += 2)
        {
            for (var x = 0; x < bitmap.Width; x += 2)
            {
                var c = bitmap.GetPixel(x, y);
                if (Math.Max(c.R, Math.Max(c.G, c.B)) < 40) continue;
                (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x), Math.Max(bottom, y));
                (red, green, blue, count) = (red + c.R, green + c.G, blue + c.B, count + 1);
            }
        }

        if (count == 0) throw new InvalidOperationException("Nothing is seen of the photo in the editor.");
        var seen = (right - left + 2, bottom - top + 2, (int)(red / count), (int)(green / count), (int)(blue / count));
        qa.Evidence.Log($"picture of the editor: {seen}");
        return seen;
    }

    [Fact, Step(99)]
    public void S99_Editor_without_a_mouse() => Run(99, "Viewer and editor with the keyboard alone: turn, crop, straighten, compare and save, and what is seen of the photo follows", ["imported-copy"], null, () =>
    {
        void Walk(string where)
        {
            var (missed, nameless, stops) = WalkWithTab();
            qa.Evidence.Log($"{where}: {stops} stops of Tab; never reached: {string.Join(", ", missed)}; without a name: {string.Join(", ", nameless)}");
            if (stops >= 150 || missed.Count + nameless.Count > 0) throw new InvalidOperationException($"{where}: {stops} stops; not reached with Tab: {string.Join(", ", missed)}; without a name: {string.Join(", ", nameless)}");
        }

        void Press(string id)
        {
            App.Find(id).Focus();
            AppSession.Keys(VirtualKeyShort.SPACE);
        }

        static void Expect(bool right, string what)
        {
            if (!right) throw new InvalidOperationException(what);
        }

        static bool Near(double a, double b) => Math.Abs(a - b) < 0.03;

        Nav("Nav_All");
        WaitLibraryIdle();
        Tile("IMG_0003.jpg").Focus();
        AppSession.Keys(VirtualKeyShort.RETURN);
        App.WaitUntil(() => App.Exists("Viewer_FileName"), "Enter to open the photo");
        Thread.Sleep(1000);
        Walk("viewer");
        AppSession.Keys(VirtualKeyShort.KEY_E);
        App.Find("Edit_Exposure", TimeSpan.FromSeconds(30));
        Thread.Sleep(1000);
        Walk("editor");

        var whole = EditorPicture();
        Press("Edit_RotateRight");
        var turned = EditorPicture();
        Expect(whole.Width > whole.Height && Near((double)whole.Width / whole.Height, (double)turned.Height / turned.Width), $"A turned photo is seen {turned.Width}×{turned.Height}; it was {whole.Width}×{whole.Height}.");
        App.Screenshot("99_turned");
        App.Find("Edit_Exposure").Focus();
        AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_Z);
        Expect(EditorPicture() is var back && Near((double)back.Width / back.Height, (double)whole.Width / whole.Height), "Undoing the turn is not seen.");

        // The handles of the crop come one after the other; the arrows move the one with the focus.
        Press("Editor_Crop");
        Thread.Sleep(500);
        var handles = new List<string>();
        for (var i = 0; i < 80 && handles.Count < 5; i++)
        {
            AppSession.Keys(VirtualKeyShort.TAB);
            if (App.Automation.FocusedElement()?.Name is { } name && name.Contains("crop", StringComparison.OrdinalIgnoreCase) && !handles.Contains(name) && name is not ("Crop" or "Reset crop")) handles.Add(name);
        }

        qa.Evidence.Log("handles of the crop: " + string.Join(" > ", handles));
        Expect(handles.Count(h => h.Contains("corner", StringComparison.Ordinal)) == 4 && handles.Any(h => h.StartsWith("Crop area", StringComparison.Ordinal)), "Tab does not go through the crop area and its four corners: " + string.Join(", ", handles));
        for (var i = 0; i < 5 && App.Automation.FocusedElement()?.Name is not "Bottom right corner of the crop"; i++) AppSession.Keys(VirtualKeyShort.SHIFT, VirtualKeyShort.TAB);
        for (var i = 0; i < 10; i++) AppSession.ShiftArrow(VirtualKeyShort.LEFT);
        App.Screenshot("99_cropping");
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        var cropped = EditorPicture();
        Expect(App.Exists("Edit_Exposure") && Near((double)cropped.Width / cropped.Height, whole.Width * 0.5 / whole.Height), $"Half of the photo is seen {cropped.Width}×{cropped.Height}; the whole was {whole.Width}×{whole.Height}.");
        App.Screenshot("99_cropped");

        App.Find("Edit_Straighten").Focus();
        for (var i = 0; i < 5; i++) AppSession.Keys(VirtualKeyShort.RIGHT);
        Expect(App.SliderValue("Edit_Straighten") > 0, "The arrows do not straighten.");
        App.Find("Edit_Exposure").Focus();
        AppSession.Keys(VirtualKeyShort.END);
        var bright = EditorPicture();
        Expect(bright.Red + bright.Green + bright.Blue > cropped.Red + cropped.Green + cropped.Blue + 60, "The exposure is not seen.");
        Press("Editor_Compare");
        var original = EditorPicture();
        Expect(Near((double)original.Width / original.Height, (double)whole.Width / whole.Height) && Math.Abs(original.Red - whole.Red) <= 2 && Math.Abs(original.Green - whole.Green) <= 2, $"Before / after shows {original}; the photo was {whole}.");
        Press("Editor_Compare");
        Expect(Math.Abs(EditorPicture().Red - bright.Red) <= 2, "Going back from the comparison is not seen.");

        // Escape leaves the editor, and asks because there are changes.
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        App.DialogButton("CloseButton");
        Expect(App.Exists("Edit_Exposure"), "Saying no to leaving without saving left the editor.");
        AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_S);
        App.WaitUntil(() => App.Exists("Viewer_Compare"), "Ctrl+S to save and go back to the viewer", TimeSpan.FromSeconds(20));
        AppSession.Keys(VirtualKeyShort.KEY_E);
        App.Find("Edit_Exposure", TimeSpan.FromSeconds(30));
        var saved = EditorPicture();
        Expect(Math.Abs(saved.Red - bright.Red) <= 2 && Near((double)saved.Width / saved.Height, (double)bright.Width / bright.Height), $"The saved edit opens as {saved}; it was {bright}.");
        App.Find("Edit_Exposure").Focus();
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        App.WaitUntil(() => App.Exists("Viewer_FileName"), "Escape to leave the editor, with nothing to ask");
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        App.WaitUntil(() => App.Exists("AssetsGrid"), "Escape to go back to the library");
    });

    /// <summary>Faults found reading the whole code for version 0.3.0; each of these did something else before.</summary>
    [Fact, Step(100)]
    public void S100_Arrows_and_shapes() => Run(100, "Keyboard: the stars take the arrows, a crop of a fixed shape keeps it at the edges, an area of the map keeps the focus; only smart albums have rules", ["places-open", "imported-copy"], null, () =>
    {
        static void Expect(bool right, string what)
        {
            if (!right) throw new InvalidOperationException(what);
        }

        // In a narrow window, and with the one more button that an edited photo has, "Info" is in the "…" menu.
        void Info()
        {
            if (!App.Exists("Viewer_Info")) App.Click("MoreButton");
            App.Click("Viewer_Info");
        }

        // The arrows on the stars change the stars, not the photo.
        Nav("Nav_All");
        WaitLibraryIdle();
        OpenInViewer("IMG_0002.jpg");
        Info();
        App.Find("Info_Rating").Focus();
        for (var i = 0; i < 3; i++) AppSession.Keys(VirtualKeyShort.RIGHT);
        Thread.Sleep(400);
        Expect(App.TextOf("Viewer_FileName") == "IMG_0002.jpg", "The arrows on the stars went to another photo: " + App.TextOf("Viewer_FileName"));
        App.Screenshot("100_stars");
        App.Click("Info_Save");
        Thread.Sleep(600);
        Info();
        App.Find("Viewer_Edit").Focus();
        AppSession.Keys(VirtualKeyShort.RIGHT);
        App.WaitUntil(() => App.TextOf("Viewer_FileName") != "IMG_0002.jpg", "the arrow to go to the next photo from anywhere else");
        AppSession.Keys(VirtualKeyShort.LEFT);
        App.WaitUntil(() => App.TextOf("Viewer_FileName") == "IMG_0002.jpg", "the arrow to come back");

        // A square is a square also when its corner is taken past the edge of the photo.
        AppSession.Keys(VirtualKeyShort.KEY_E);
        App.Find("Edit_Exposure", TimeSpan.FromSeconds(30));
        Thread.Sleep(1000);
        // It went to "Back", where the space bar left the editor.
        Expect(App.Automation.FocusedElement()?.Name == "IMG_0002.jpg", "On opening the editor the focus is on " + (App.Automation.FocusedElement() is { } now ? Describe(now) : "nothing"));
        App.SelectComboIndex("Edit_Aspect", 2); // 1:1
        App.SetChecked("Editor_Crop", true);
        Thread.Sleep(500);
        App.Find("Editor_Crop").Focus();
        for (var i = 0; i < 80 && App.Automation.FocusedElement()?.Name is not "Bottom right corner of the crop"; i++) AppSession.Keys(VirtualKeyShort.TAB);
        Expect(App.Automation.FocusedElement()?.Name is "Bottom right corner of the crop", "Tab does not get to the corner of the crop.");
        for (var i = 0; i < 12; i++) AppSession.ShiftArrow(VirtualKeyShort.LEFT);
        for (var i = 0; i < 30; i++) AppSession.ShiftArrow(VirtualKeyShort.DOWN);
        App.Screenshot("100_square");
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        var square = EditorPicture();
        Expect(Math.Abs(square.Width - square.Height) <= 6, $"The square is seen {square.Width}×{square.Height}.");
        App.Find("Edit_Exposure").Focus();
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        App.DialogButton("PrimaryButton");
        App.WaitUntil(() => App.Exists("Viewer_FileName"), "to leave the editor without saving");
        BackToLibrary();

        // Entering an area of the map draws all of them again; the one that was entered goes on having the focus.
        OpenPlaces();
        EnsureMapMode();
        App.Click("Places_FitAll");
        Thread.Sleep(800);
        // The one with most photos: that of Reykjavik loses its location in scenario 47.
        var area = App.WaitFor(() => Clusters().MaxBy(c => ItemsIn(c.Name)), "an area of the map");
        var areaName = area.Name;
        area.Focus();
        AppSession.Keys(VirtualKeyShort.RETURN);
        App.WaitUntil(() => App.Exists("Places_TrayCount"), "Enter to open the area");
        Thread.Sleep(800);
        var focused = App.Automation.FocusedElement();
        Expect(focused?.Properties.AutomationId.ValueOrDefault == "Places_Cluster" && focused.Name == areaName, "After opening an area the focus is on " + (focused is null ? "nothing" : Describe(focused)));
        App.Click("Places_CloseTray");
        App.SetChecked("Places_ListToggle", true);
        App.WaitUntil(() => App.Exists("Places_List"), "the list of areas");
        Thread.Sleep(1200);
        App.Screenshot("100_places_list");
        App.SetChecked("Places_ListToggle", false);

        // Only an album made of rules offers to change them.
        Nav("Nav_Albums");
        void MenuOf(string album, bool rules)
        {
            App.Find("AlbumCard_" + album).Focus();
            AppSession.Keys(VirtualKeyShort.SHIFT, VirtualKeyShort.F10);
            App.Find("Common_RenameMenu");
            Thread.Sleep(300);
            Expect(App.Exists("Albums_EditRules") == rules, $"The menu of '{album}' {(rules ? "does not offer" : "offers")} to edit rules.");
            AppSession.Keys(VirtualKeyShort.ESCAPE);
            App.WaitUntil(() => !App.Exists("Common_RenameMenu"), "the menu to close");
        }

        App.Click("Albums_NewAlbumButton");
        App.SetText("PromptTextBox", "Sin reglas QA");
        App.DialogButton("PrimaryButton");
        App.Click("Albums_NewSmartButton");
        App.SetText("Smart_NameBox", "Con reglas QA");
        App.SelectComboIndex("Smart_Field_0", 3); // capture date
        App.SetText("Smart_Value_0", "2024-01-01");
        App.DialogButton("PrimaryButton");
        App.Find("AlbumCard_Con reglas QA");
        MenuOf("Sin reglas QA", rules: false);
        MenuOf("Con reglas QA", rules: true);
    });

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
