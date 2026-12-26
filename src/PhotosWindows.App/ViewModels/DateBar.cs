using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Library;

namespace PhotosWindows.App.ViewModels;

/// <summary>A year, or a month of the year on screen.</summary>
public sealed partial class DateBarItem(int year, int? month, int first, int count) : ObservableObject
{
    public int Year => year;
    public bool IsMonth => month is not null;

    /// <summary>Position in the grid of its first photo.</summary>
    public int First => first;

    public string Text { get; } = month is { } m ? CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedMonthName(m).TrimEnd('.') : year.ToString(CultureInfo.CurrentCulture);

    public string AccessibleName { get; } = (month is { } m ? new DateTime(year, m, 1).ToString("Y", CultureInfo.CurrentCulture) : year.ToString(CultureInfo.CurrentCulture)) + ", " + Loc.Count("Keywords_Photos", count);

    public string AutomationId => month is { } m ? $"Date_{year}_{m:00}" : $"Date_{year}";

    /// <summary>The photos at the top of the grid are from this year or month.</summary>
    [ObservableProperty] public partial bool IsCurrent { get; set; }

    public double Opacity => IsCurrent ? 1 : 0.6;

    partial void OnIsCurrentChanged(bool value) => OnPropertyChanged(nameof(Opacity));
}

/// <summary>
/// The years of a large library beside its grid, with the months of the one on screen: a click goes there. Finding a photo of
/// six years ago by scrolling through 50,000 is hopeless.
/// </summary>
public sealed partial class DateBar : ObservableObject
{
    /// <summary>Fewer photos than this are quicker to scroll.</summary>
    public const int MinPhotos = 200;

    private IReadOnlyList<YearMark> _years = [];
    private int _open = -1;
    private DateBarItem? _year;
    private DateBarItem? _month;

    public ObservableCollection<DateBarItem> Items { get; } = [];

    [ObservableProperty] public partial bool IsVisible { get; set; }

    /// <summary>The grid changed. An empty list hides the bar.</summary>
    public void Show(IReadOnlyList<YearMark> years)
    {
        // Marking a favourite changes the grid but not its dates: the bar keeps its place and the keyboard focus.
        if (years.Count == _years.Count && years.Zip(_years).All(p => p.First.First == p.Second.First && p.First.Year == p.Second.Year && p.First.Months.SequenceEqual(p.Second.Months))) return;

        _years = years;
        _open = -1;
        (_year, _month) = (null, null);
        Items.Clear();
        foreach (var y in years) Items.Add(new DateBarItem(y.Year, null, y.First, y.Count));
        IsVisible = years.Count > 0;
    }

    /// <summary>
    /// When the grid has gone to another year, marks it and closes the months of the one that was open, and returns true. Both
    /// at once, closing them and opening the others, stopped the window for twice as long.
    /// </summary>
    public bool CloseOther(int firstVisible)
    {
        if (_open < 0 || DateIndex.At(_years, firstVisible) is not { } at || at.Year == _open) return false;
        for (var i = _years[_open].Months.Count; i > 0; i--) Items.RemoveAt(_open + i);
        (_open, _month) = (-1, null);
        Mark(Items[at.Year]);
        return true;
    }

    private void Mark(DateBarItem year)
    {
        if (_year is not null) _year.IsCurrent = false;
        (_year = year).IsCurrent = true;
    }

    /// <summary>
    /// The grid shows the photos from this position on: marks their year and month, and opens the months of that year.
    /// Returns the month when it is another one than before.
    /// </summary>
    public DateBarItem? MoveTo(int firstVisible)
    {
        if (DateIndex.At(_years, firstVisible) is not { } at) return null;
        if (at.Year != _open)
        {
            CloseOther(firstVisible);
            _open = at.Year;
            var year = _years[_open];
            Mark(Items[_open]);
            for (var i = 0; i < year.Months.Count; i++) Items.Insert(_open + 1 + i, new DateBarItem(year.Year, year.Months[i].Month, year.Months[i].First, year.Months[i].Count));
        }

        var month = Items[_open + 1 + at.Month];
        if (month == _month) return null;
        if (_month is not null) _month.IsCurrent = false;
        (_month = month).IsCurrent = true;
        return month;
    }
}
