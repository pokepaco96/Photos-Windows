using System.Diagnostics;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PhotosWindows.UIAutomation.Tests;

/// <summary>What once closed the app, lost work or left a page saying something that was no longer true.</summary>
public sealed partial class EndToEndTests
{
    [Fact, Step(75)]
    public void S75_Devices_unplugged_while_thumbnails_load() => Run(75, "Devices: unplugging the device while its thumbnails load says so, instead of empty tiles", ["devices-ready"], null, () =>
    {
        var folder = qa.Inside(Path.Combine(SimReadOnly, "DCIM", "200APPLE"));
        var away = qa.Inside(SimReadOnly + "-unplugged");
        FillWithCopies(folder, 600);
        try
        {
            OpenDevices();
            SelectDevice("Simulated read-only device (QA)");
            if (!App.TextOf("Devices_Summary").Contains("602 photos", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected summary: " + App.TextOf("Devices_Summary"));
            // Nobody touches the page after this but the scroll: only the thumbnails read from the device.
            App.WaitUntil(() => TryMove(SimReadOnly, away), "the simulated device to be unplugged");
            try
            {
                App.Find("Devices_Items").Patterns.Scroll.Pattern.SetScrollPercent(-1, 60);
            }
            catch (InvalidOperationException) when (SaysDisconnected())
            {
                // The page noticed before the scroll arrived, and its list is empty already: nothing left to move.
            }

            App.WaitUntil(SaysDisconnected, "the page to say the device was disconnected", TimeSpan.FromSeconds(15));
            App.Screenshot("75_devices_unplugged");
        }
        finally
        {
            if (Directory.Exists(away)) Directory.Move(away, SimReadOnly);
            RemoveCopies(folder);
        }

        // Plugged in again, it works as before.
        OpenDevices();
        SelectDevice("Simulated read-only device (QA)");
        DeviceTile("IMG_2001.JPG");

        bool SaysDisconnected() => App.TextOf("Devices_Status").Contains("disconnected", StringComparison.Ordinal);
    });

    [Fact, Step(76)]
    public void S76_Devices_leave_during_an_import() => Run(76, "Devices: leaving the page during an import and coming back shows the same import, not a page ready to start another", ["devices-imported"], null, () =>
    {
        var folder = qa.Inside(Path.Combine(SimReadOnly, "DCIM", "200APPLE"));
        FillWithCopies(folder, 2500); // of photos already in the library: the import reads them all and adds nothing
        try
        {
            OpenDevices();
            SelectDevice("Simulated read-only device (QA)");
            App.Click("Devices_ImportAll");
            App.WaitUntil(() => App.Exists("Devices_Cancel"), "the import to start");
            Nav("Nav_Albums");
            Nav("Nav_Devices");
            App.WaitUntil(() => App.Exists("Devices_Cancel") || App.Exists("Devices_Result"), "the import that was going on");
            App.Screenshot("76_devices_import_after_coming_back");
            var result = DeviceResult();
            qa.Evidence.Log("import: " + result);
            if (!result.Contains("2502 already in the library", StringComparison.Ordinal) && !result.Contains("2,502 already in the library", StringComparison.Ordinal)) throw new InvalidOperationException("Unexpected result: " + result);
        }
        finally
        {
            RemoveCopies(folder);
        }

        App.Click("Devices_Refresh");
        App.WaitUntil(() => App.TextOf("Devices_Summary").Contains("2 photos", StringComparison.Ordinal), "the device as it was", TimeSpan.FromSeconds(20));
    });

    [Fact, Step(84)]
    public void S84_Drop_down_lists_and_coming_back_from_the_viewer() => Run(84, "The app does not close by itself when an accessibility client opens the \"Show\" list and photos are opened and closed", ["viewer"], null, () =>
    {
        // Until 0.3.0 the list opened in a window of its own. Going back from a photo WinUI removed that window from UI
        // Automation in the middle of a layout pass and the app closed (0xC000027B), 16 to 41 rounds after the first.
        Nav("Nav_All");
        var combo = App.Find("MediaFilterCombo").AsComboBox();
        combo.Expand();
        Thread.Sleep(400);
        var windows = App.Roots().Count();
        App.Screenshot("84_show_list");
        combo.Collapse();
        if (windows != 1) throw new InvalidOperationException($"With the list open the app has {windows} windows: the list is outside the main one.");

        for (var i = 0; i < 6; i++)
        {
            combo = App.Find("MediaFilterCombo").AsComboBox();
            combo.Expand();
            Thread.Sleep(150);
            _ = combo.Items.Length; // the client keeps elements of the list, as a screen reader does
            combo.Collapse();
            OpenInViewer("IMG_0001.jpg");
            BackToLibrary();
        }

        App.ThrowIfCrashed();
    });

    [Fact, Step(85)]
    public void S85_Smart_album_rules_that_are_not_valid() => Run(85, "Smart albums: a wrong date keeps the dialog open with everything typed, both creating and editing", ["library"], null, () =>
    {
        Nav("Nav_Albums");
        App.Click("Albums_NewSmartButton");
        App.SetText("Smart_NameBox", "Reglas QA");
        App.SelectComboIndex("Smart_Field_0", 3); // capture date
        App.SetText("Smart_Value_0", "31/12/2024");
        App.DialogButton("PrimaryButton");
        AssertRuleProblem("Reglas QA", "31/12/2024");
        App.Screenshot("85_smart_rule_problem");
        App.SetText("Smart_Value_0", "2024-12-31");
        App.DialogButton("PrimaryButton");
        var card = App.Find("AlbumCard_Reglas QA");

        Thread.Sleep(600);
        var box = card.BoundingRectangle;
        Mouse.Position = new System.Drawing.Point(box.X + box.Width / 2, box.Y + box.Height / 2);
        Thread.Sleep(100);
        Mouse.Click(MouseButton.Right);
        App.Click("Albums_EditRules");
        App.SetText("Smart_Value_0", "2024-99-99");
        App.DialogButton("PrimaryButton");
        AssertRuleProblem("Reglas QA", "2024-99-99");
        App.DialogButton("CloseButton");
        App.WaitUntil(() => !App.Exists("Smart_NameBox"), "the dialog to close");
        App.Find("AlbumCard_Reglas QA");
    });

    private void AssertRuleProblem(string name, string value)
    {
        App.WaitUntil(() => App.Exists("Smart_Problem"), "the explanation of what is wrong");
        var text = AppSession.AllText(App.Find("Smart_Problem"));
        if (!text.Contains("YYYY-MM-DD", StringComparison.Ordinal)) throw new InvalidOperationException("The message does not say how to write the date: " + text);
        if (App.TextOf("Smart_NameBox") != name || App.TextOf("Smart_Value_0") != value) throw new InvalidOperationException("What was typed in the dialog was lost.");
    }

    private void FillWithCopies(string folder, int count)
    {
        Directory.CreateDirectory(folder);
        var bytes = File.ReadAllBytes(Path.Combine(SimReadOnly, "DCIM", "100APPLE", "IMG_2001.JPG"));
        for (var i = 0; i < count; i++) File.WriteAllBytes(Path.Combine(folder, $"IMG_{3000 + i}.JPG"), bytes);
    }

    private void RemoveCopies(string folder)
    {
        var sw = Stopwatch.StartNew();
        foreach (var file in Directory.EnumerateFiles(qa.Inside(folder), "IMG_*.JPG").ToList())
        {
            while (true)
            {
                try
                {
                    File.Delete(file);
                    break;
                }
                catch (IOException) when (sw.Elapsed < TimeSpan.FromSeconds(20))
                {
                    Thread.Sleep(100); // the app is still reading it
                }
            }
        }

        Directory.Delete(folder);
    }

    private static bool TryMove(string from, string to)
    {
        try
        {
            Directory.Move(from, to);
            return true;
        }
        catch (IOException)
        {
            return false; // a thumbnail is being read
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
