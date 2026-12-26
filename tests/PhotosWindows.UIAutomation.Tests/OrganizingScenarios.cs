using System.Globalization;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PhotosWindows.UIAutomation.Tests;

/// <summary>Correcting dates, managing keywords, going to a date, search suggestions and earlier edits.</summary>
public sealed partial class EndToEndTests
{
    [Fact, Step(91)]
    public void S91_Change_the_date() => Run(91, "Change the date: two photos moved by two hours keep their distance; one gets its right day; Ctrl+Z undoes both", ["imported-copy"], null, () =>
    {
        void ExpectInViewer(string photo, string time)
        {
            OpenInViewer(photo);
            if (!App.Exists("Info_Title")) App.Click("Viewer_Info");
            App.Find("Info_ChangeDate");
            App.WaitUntil(() => App.FindAll(cf => cf.ByControlType(ControlType.Text)).Any(t => t.Properties.Name.ValueOrDefault?.Contains(time, StringComparison.Ordinal) == true), $"the photo taken at {time} in its information");
            App.Screenshot("91_info");
            App.Click("Viewer_Info");
            BackToLibrary();
        }

        const string first = "IMG_0003.jpg", second = "GPS_Madrid.jpg"; // taken 2020-03-01 09:15 and 2024-05-02 12:00
        Nav("Nav_All");
        SelectTiles(first, second);
        Command("Cmd_Date");
        App.Find("Date_ShiftRadio");
        SetNumber("Date_Hours", "-2");
        App.WaitUntil(() => App.TextOf("Date_Result").Contains("7:15", StringComparison.Ordinal) && App.TextOf("Date_Result").Contains("10:00", StringComparison.Ordinal), "the dialog to say how the dates will be");
        App.Screenshot("91_shift");
        App.DialogButton("PrimaryButton");
        WaitUndoNotice("date");
        ExpectInViewer(first, "7:15");
        Nav("Nav_All");
        CtrlZ();
        WaitUndoNotice("undone");
        ExpectInViewer(first, "9:15");

        // One photo: its right day. It goes to the group of that day.
        SelectTiles(first);
        Command("Cmd_Date");
        App.Find("Date_SetRadio");
        App.SetChecked("Date_ShiftRadio", true);
        SetNumber("Date_Days", "400");
        App.WaitUntil(() => App.TextOf("Date_Result").Contains("2021", StringComparison.Ordinal), "the dialog to say the new day");
        SetNumber("Date_Days", "100000");
        App.WaitUntil(() => !App.Find("PrimaryButton").IsEnabled, "an impossible date to be refused");
        App.Screenshot("91_impossible");
        SetNumber("Date_Days", "400");
        App.WaitUntil(() => App.Find("PrimaryButton").IsEnabled, "a possible date to be accepted");
        App.DialogButton("PrimaryButton");
        WaitUndoNotice("date");
        App.WaitUntil(() => Headers().Any(h => h.Contains("April 5, 2021", StringComparison.Ordinal)), "the photo in its new day");
        App.Screenshot("91_new_day");
        CtrlZ();
        App.WaitUntil(() => !Headers().Any(h => h.Contains("April 5, 2021", StringComparison.Ordinal)), "the photo back in its old day");
    });

    private List<string> Headers()
    {
        var scroll = App.Find("AssetsGrid").Patterns.Scroll.PatternOrDefault;
        var found = new List<string>();
        for (var percent = 0d; percent <= 100; percent += scroll?.VerticallyScrollable.ValueOrDefault == true ? 25 : 200)
        {
            if (scroll?.VerticallyScrollable.ValueOrDefault == true) scroll.SetScrollPercent(-1, percent);
            Thread.Sleep(250);
            found.AddRange(App.FindAll(cf => cf.ByAutomationId("Library_GroupHeader")).Select(h => h.Properties.Name.ValueOrDefault ?? string.Empty));
        }

        return found;
    }

    private void SetNumber(string id, string value)
    {
        var box = App.Find(id);
        var edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
        edit.Focus();
        edit.Patterns.Value.Pattern.SetValue(value);
        AppSession.Keys(VirtualKeyShort.TAB);
        Thread.Sleep(200);
    }

    [Fact, Step(92)]
    public void S92_Keywords() => Run(92, "Keywords: see the photos of one, rename it, merge two and delete one; the photos stay", ["imported-copy"], null, () =>
    {
        ListBoxItem Row(string name) => App.WaitFor(() => Rows().FirstOrDefault(r => r.Name.StartsWith(name + ",", StringComparison.Ordinal)), $"the keyword '{name}'").AsListBoxItem();
        IReadOnlyList<AutomationElement> Rows() => App.Find("Keywords_List").FindAllChildren(cf => cf.ByControlType(ControlType.ListItem));
        string Names() => string.Join(" | ", Rows().Select(r => r.Name));

        Nav("Nav_All");
        SelectTiles("IMG_0003.jpg", "Dibujo.png");
        Command("Cmd_Keywords");
        App.SetText("PromptTextBox", "qa uno, qa dos");
        App.DialogButton("PrimaryButton");
        SelectTiles("Dibujo.png");
        Command("Cmd_Keywords");
        App.SetText("PromptTextBox", "qa tres");
        App.DialogButton("PrimaryButton");

        Nav("Nav_Keywords");
        AssertNavSelected("Nav_Keywords");
        Row("qa uno");
        qa.Evidence.Log(Names());
        if (!Row("qa uno").Name.Contains("2 items", StringComparison.Ordinal) || !Row("qa tres").Name.Contains("1 item", StringComparison.Ordinal)) throw new InvalidOperationException("Wrong number of photos: " + Names());
        App.Screenshot("92_keywords");

        Row("qa tres").Select();
        App.Click("Keywords_Rename");
        App.SetText("PromptTextBox", "qa solo");
        App.DialogButton("PrimaryButton");
        Row("qa solo");

        // Renamed as another one: it asks, and they become one.
        Row("qa solo").Select();
        AppSession.Keys(VirtualKeyShort.F2);
        App.SetText("PromptTextBox", "QA DOS");
        App.DialogButton("PrimaryButton");
        App.WaitUntil(() => App.DialogMessage().Contains("already exists", StringComparison.Ordinal), "the question before merging");
        App.Screenshot("92_merge_question");
        App.DialogButton("PrimaryButton");
        App.WaitUntil(() => !Names().Contains("qa solo", StringComparison.Ordinal), "the two keywords to become one");

        Row("qa uno").Select();
        Rows().First(r => r.Name.StartsWith("qa dos,", StringComparison.OrdinalIgnoreCase)).Patterns.SelectionItem.Pattern.AddToSelection();
        App.Click("Keywords_Merge");
        App.SetText("PromptTextBox", "qa junta");
        App.DialogButton("PrimaryButton");
        if (!Row("qa junta").Name.Contains("2 items", StringComparison.Ordinal)) throw new InvalidOperationException("After merging: " + Names());
        Row("qa junta").Select();
        App.Click("Keywords_Open");
        App.WaitUntil(() => App.TextOf("PageTitle") == "qa junta", "the photos of the keyword");
        AssertNavSelected("Nav_Keywords");
        WaitLibraryIdle();
        App.WaitUntil(() => VisibleTiles().Order().SequenceEqual(["Dibujo.png", "IMG_0003.jpg"]), "its two photos");
        App.Screenshot("92_photos_of_a_keyword");

        Nav("Nav_Keywords");
        Row("qa junta").Select();
        App.Click("Keywords_Delete");
        App.DialogButton("PrimaryButton");
        App.WaitUntil(() => !Names().Contains("qa junta", StringComparison.Ordinal), "the keyword to be deleted");
        Nav("Nav_All");
        if (!TileExists("Dibujo.png") || !TileExists("IMG_0003.jpg")) throw new InvalidOperationException("Deleting a keyword took photos away.");
    });

    [Fact, Step(93)]
    public void S93_Smart_album_card_and_suggestions() => Run(93, "A smart album says how many photos it has; the search box suggests albums, keywords, years and cameras and goes to them", ["library", "imported-copy"], null, () =>
    {
        Nav("Nav_Albums");
        App.Click("Albums_NewSmartButton");
        App.SetText("Smart_NameBox", "Sugerida QA");
        App.SelectComboIndex("Smart_Field_0", 3); // capture date
        App.SetText("Smart_Value_0", "2024-01-01");
        App.DialogButton("PrimaryButton");
        App.WaitUntil(() => App.Find("AlbumCard_Sugerida QA").Name.EndsWith("item", StringComparison.Ordinal) || App.Find("AlbumCard_Sugerida QA").Name.EndsWith("items", StringComparison.Ordinal), "the card to say how many photos it has");
        qa.Evidence.Log(App.Find("AlbumCard_Sugerida QA").Name);
        Thread.Sleep(600);
        App.Screenshot("93_smart_album_card");

        void Suggested(string typed, string wanted, string title)
        {
            var box = App.Find("SearchBox");
            var edit = box.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? box;
            edit.Focus();
            edit.Patterns.Value.Pattern.SetValue(string.Empty);
            Keyboard.Type(typed);
            AutomationElement? List() => App.TryFindById("SuggestionsList");
            var item = App.WaitFor(() => List()?.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem)).FirstOrDefault(i => i.Name.Contains(wanted, StringComparison.Ordinal)), $"'{wanted}' among the suggestions for '{typed}'");
            qa.Evidence.Log($"suggestions for '{typed}': " + string.Join(" | ", List()!.FindAllChildren(cf => cf.ByControlType(ControlType.ListItem)).Select(i => i.Name)));
            Thread.Sleep(300);
            App.Screenshot("93_suggestions_" + typed);
            App.MouseClick(item);
            App.WaitUntil(() => App.Exists("PageTitle") && App.TextOf("PageTitle") == title, $"'{title}' to open");
            WaitLibraryIdle();
        }

        Suggested("suger", "Sugerida QA", "Sugerida QA");
        App.WaitUntil(() => TileExists("GPS_Madrid.jpg"), "the photos of the album");
        Suggested("BEA", "beach", "beach");
        App.WaitUntil(() => TileExists("IMG_0001.jpg") && !TileExists("IMG_0002.jpg"), "the photos with that keyword");
        Suggested("qa cam", "QA Cam 1", "QA Labs QA Cam 1");
        if (App.Find("Nav_Keywords").Patterns.SelectionItem.Pattern.IsSelected.Value) throw new InvalidOperationException("The sidebar still marks Keywords while it shows a camera.");
        App.WaitUntil(() => TileExists("IMG_0002.jpg"), "the photos of that camera");

        // The keyboard: down goes to the first suggestion and Enter opens it.
        var search = App.Find("SearchBox");
        (search.FindFirstDescendant(cf => cf.ByControlType(ControlType.Edit)) ?? search).Focus();
        AppSession.Keys(VirtualKeyShort.CONTROL, VirtualKeyShort.KEY_A);
        Keyboard.Type("2020");
        App.Find("SuggestionsList");
        Thread.Sleep(300);
        AppSession.Keys(VirtualKeyShort.DOWN);
        AppSession.Keys(VirtualKeyShort.RETURN);
        App.WaitUntil(() => App.TextOf("PageTitle").Contains("2020", StringComparison.Ordinal), "the year from the keyboard");
    });

    [Fact, Step(94)]
    public void S94_Earlier_edits() => Run(94, "Editor: the earlier edits of a photo are listed with their date and what they changed, and one can be recovered and undone", ["edited-saved"], null, () =>
    {
        const string photo = "IMG_0002.jpg";
        void Edit()
        {
            App.Click("Viewer_Edit");
            App.Find("Edit_Exposure", TimeSpan.FromSeconds(30));
            Thread.Sleep(1000);
        }

        void Save()
        {
            App.Click("Editor_Done");
            App.WaitUntil(() => App.Exists("Viewer_FileName"), "the viewer after saving", TimeSpan.FromSeconds(20));
            Thread.Sleep(700);
        }

        Nav("Nav_All");
        OpenInViewer(photo);
        Edit();
        if (App.Find("Editor_Versions").IsEnabled) throw new InvalidOperationException("A photo never edited offers earlier edits.");
        App.SetSlider("Edit_Exposure", 1.0);
        Save();
        Edit();
        App.SetSlider("Edit_Exposure", 0.0);
        App.SetSlider("Edit_Contrast", 40);
        Save();

        Edit();
        App.Click("Editor_Versions");
        var first = App.Find("Editor_Version_1").Name;
        var second = App.Find("Editor_Version_2").Name;
        qa.Evidence.Log($"versions: {second} | {first}");
        App.Screenshot("94_versions");
        if (!first.EndsWith("Exposure", StringComparison.Ordinal) || !second.EndsWith("Exposure, Contrast", StringComparison.Ordinal)) throw new InvalidOperationException($"The list does not say what changed: '{first}', '{second}'.");
        App.Click("Editor_Version_1");
        App.WaitUntil(() => Math.Abs(App.SliderValue("Edit_Exposure") - 1.0) < 0.01 && Math.Abs(App.SliderValue("Edit_Contrast")) < 0.5, "the first edit to come back");
        App.Click("Editor_Undo");
        App.WaitUntil(() => Math.Abs(App.SliderValue("Edit_Contrast") - 40) < 0.5, "undo to go back to the last edit");
        App.Click("Editor_Redo");
        App.WaitUntil(() => Math.Abs(App.SliderValue("Edit_Exposure") - 1.0) < 0.01, "redo to bring the first edit back");
        Save();
        Edit();
        if (Math.Abs(App.SliderValue("Edit_Exposure") - 1.0) > 0.01) throw new InvalidOperationException("The recovered edit was not saved.");
        App.Click("Editor_Versions");
        App.Find("Editor_Version_3");
        AppSession.Keys(VirtualKeyShort.ESCAPE);
        App.Click("Editor_Cancel");
        App.Find("Viewer_FileName");
        BackToLibrary();
    });

    [Fact, Step(95)]
    public void S95_Go_to_a_date() => Run(95, "Library: with many photos, the years are beside the grid; a click goes there and the months of that year open", ["library"], null, () =>
    {
        var folder = qa.Inside(Path.Combine(qa.Dataset.Root, "dates"));
        Directory.CreateDirectory(folder);
        // Three a day from 2012 to 2015.
        Parallel.For(0, 240, i => QaDataset.Jpeg(Path.Combine(folder, $"DATE_{i:000}.jpg"), 1000 + i, new DateTime(2012, 1, 10, 12, 0, 0).AddDays(i / 3 * 18).AddMinutes(i), null, null, null, [], 320, 214));
        if (App.Exists("Library_Dates")) throw new InvalidOperationException("The years are shown with a few photos.");
        ImportFolder(folder, copy: false);
        var imported = ParseImportSummary(WaitActivity());
        if (imported.New != 240) throw new InvalidOperationException($"{imported.New} photos were imported instead of 240.");
        DismissActivity();
        Nav("Nav_All");
        App.Find("Library_Dates");
        App.Screenshot("95_dates");

        App.MouseClick(App.Find("Date_2013"));
        App.WaitUntil(() => App.TryFindById("Date_2013_12") is not null, "the months of 2013");
        Thread.Sleep(700);
        var top = Topmost();
        qa.Evidence.Log("after 2013: " + top);
        App.Screenshot("95_2013");
        if (!top.Contains("2013", StringComparison.Ordinal)) throw new InvalidOperationException("The grid does not start with 2013 but with: " + top);
        App.MouseClick(App.Find("Date_2013_06"));
        Thread.Sleep(900);
        top = Topmost();
        if (!top.Contains("June", StringComparison.Ordinal) || !top.Contains("2013", StringComparison.Ordinal)) throw new InvalidOperationException("The grid does not start with June 2013 but with: " + top);

        // The bar follows the grid.
        App.Find("AssetsGrid").Patterns.Scroll.Pattern.SetScrollPercent(-1, 100);
        App.WaitUntil(() => App.TryFindById("Date_2012_01") is not null || App.TryFindById("Date_2012_02") is not null, "the months of 2012 after scrolling to the end");
        App.Screenshot("95_end");

        // With the arrows the focus goes to what is around the button of a day, and the grid uses it again for other days.
        var around = App.Automation.TreeWalkerFactory.GetRawViewWalker();
        var said = 0;
        foreach (var percent in new[] { 0, 60, 20, 100 })
        {
            App.Find("AssetsGrid").Patterns.Scroll.Pattern.SetScrollPercent(-1, percent);
            Thread.Sleep(900);
            foreach (var button in App.FindAll(cf => cf.ByAutomationId("Library_GroupHeader")))
            {
                var (day, name) = (button.Properties.Name.ValueOrDefault, around.GetParent(button)?.Properties.Name.ValueOrDefault);
                if (day != name) throw new InvalidOperationException($"At {percent} %, a screen reader says '{name}' on the header of '{day}'.");
                said++;
            }
        }

        qa.Evidence.Log($"{said} headers say their day");
        if (said < 8) throw new InvalidOperationException($"Only {said} headers were found.");

        // From the keyboard.
        App.Find("Date_2015").Focus();
        AppSession.Keys(VirtualKeyShort.RETURN);
        App.WaitUntil(() => Topmost().Contains("2015", StringComparison.Ordinal), "Enter on 2015 to go there");

        string Topmost()
        {
            var grid = App.Find("AssetsGrid").BoundingRectangle;
            return App.FindAll(cf => cf.ByAutomationId("Library_GroupHeader")).Where(h => !h.Properties.IsOffscreen.ValueOrDefault && h.BoundingRectangle.Bottom > grid.Top).OrderBy(h => h.BoundingRectangle.Top).FirstOrDefault()?.Name ?? string.Empty;
        }
    });
}
