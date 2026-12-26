using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;

namespace PhotosWindows.App.Services;

/// <summary>
/// Asks when some photos were really taken: the right date (of the first one, when there are several) or how much to move them
/// (the clock of the camera was in another time zone). The answer is always how much to move all of them.
/// </summary>
internal static class CaptureDateDialog
{
    public static async Task<TimeSpan?> AskAsync(DialogService dialogs, CaptureSpan span)
    {
        var several = span.Count > 1;
        // A photo without a date has an impossible one: the calendar opens today.
        var start = CaptureDate.IsPossible(span.First, TimeSpan.Zero) ? span.First : DateTime.Today;
        var set = new RadioButton { Content = Loc.Get(several ? "Date_SetFirst" : "Date_Set"), GroupName = "how", IsChecked = !several };
        var shift = new RadioButton { Content = Loc.Get("Date_Shift"), GroupName = "how", IsChecked = several };
        var date = new CalendarDatePicker
        {
            Header = Loc.Get("Date_Day"),
            MinDate = new DateTimeOffset(CaptureDate.First),
            MaxDate = new DateTimeOffset(CaptureDate.Last),
            Date = new DateTimeOffset(start.Date),
            MinWidth = 180,
        };
        var time = new TimePicker { Header = Loc.Get("Date_Time"), Time = new TimeSpan(start.Hour, start.Minute, 0) };
        var days = Number("Date_Days", 100_000);
        var hours = Number("Date_Hours", 1_000);
        var minutes = Number("Date_Minutes", 1_000);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        foreach (var (control, id) in new (DependencyObject, string)[] { (set, "Date_SetRadio"), (shift, "Date_ShiftRadio"), (date, "Date_Day"), (time, "Date_Time"), (days, "Date_Days"), (hours, "Date_Hours"), (minutes, "Date_Minutes"), (result, "Date_Result") })
        {
            AutomationProperties.SetAutomationId(control, id);
        }

        var dateRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(28, 0, 0, 0), Children = { date, time } };
        var shiftRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(28, 0, 0, 0), Children = { days, hours, minutes } };
        var panel = new StackPanel { Spacing = 10, MinWidth = 420 };
        panel.Children.Add(new TextBlock { Text = Describe(span.First, span.Last, several ? "Date_CurrentMany" : "Date_CurrentOne"), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(set);
        panel.Children.Add(dateRow);
        panel.Children.Add(shift);
        panel.Children.Add(shiftRow);
        panel.Children.Add(result);
        panel.Children.Add(new TextBlock { Text = Loc.Get("Date_OnlyCatalog"), TextWrapping = TextWrapping.Wrap, FontSize = 12, Opacity = 0.7 });
        var dialog = new ContentDialog
        {
            Title = Loc.Count("Date_Title", span.Count),
            Content = new ScrollViewer { Content = panel },
            PrimaryButtonText = Loc.Get("Date_Apply"),
            CloseButtonText = Loc.Get("Common_Cancel"),
            DefaultButton = ContentDialogButton.Primary,
        };

        TimeSpan Wanted() => set.IsChecked == true
            // The pickers have no seconds: those of the photo stay.
            ? date.Date is { } day ? day.Date + time.Time + (start.TimeOfDay - new TimeSpan(start.Hour, start.Minute, 0)) - span.First : TimeSpan.Zero
            : TimeSpan.FromDays(Value(days)) + TimeSpan.FromHours(Value(hours)) + TimeSpan.FromMinutes(Value(minutes));

        void Refresh()
        {
            var isSet = set.IsChecked == true;
            date.IsEnabled = time.IsEnabled = isSet;
            days.IsEnabled = hours.IsEnabled = minutes.IsEnabled = !isSet;
            var by = Wanted();
            var possible = CaptureDate.IsPossible(span.First, by) && CaptureDate.IsPossible(span.Last, by);
            dialog.IsPrimaryButtonEnabled = possible && by != TimeSpan.Zero;
            result.Text = !possible ? Loc.Get("Date_Impossible")
                : by == TimeSpan.Zero ? string.Empty
                : Describe(span.First + by, span.Last + by, several ? "Date_ResultMany" : "Date_ResultOne");
        }

        set.Checked += (_, _) => Refresh();
        shift.Checked += (_, _) => Refresh();
        date.DateChanged += (_, _) => Refresh();
        time.TimeChanged += (_, _) => Refresh();
        foreach (var number in new[] { days, hours, minutes }) number.ValueChanged += (_, _) => Refresh();
        Refresh();
        return await dialogs.ShowAsync(dialog) == ContentDialogResult.Primary ? Wanted() : null;
    }

    private static NumberBox Number(string text, double limit) => new()
    {
        Header = Loc.Get(text),
        Value = 0,
        Minimum = -limit,
        Maximum = limit,
        SmallChange = 1,
        MinWidth = 120,
        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
    };

    /// <summary>An empty box is 0.</summary>
    private static double Value(NumberBox box) => double.IsNaN(box.Value) ? 0 : Math.Truncate(box.Value);

    private static string Describe(DateTime first, DateTime last, string key) => Loc.Format(key, Text(first), Text(last));

    private static string Text(DateTime date) => CaptureDate.IsPossible(date, TimeSpan.Zero) ? date.ToString("f", System.Globalization.CultureInfo.CurrentCulture) : Loc.Get("Date_None");
}
