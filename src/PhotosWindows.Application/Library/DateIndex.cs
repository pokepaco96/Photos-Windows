using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Application.Library;

/// <summary>Photos of a month in a grid sorted by date: position of the first one, and how many.</summary>
public sealed record MonthMark(int Month, int First, int Count);

/// <summary>Photos of a year in a grid sorted by date.</summary>
public sealed record YearMark(int Year, int First, int Count, IReadOnlyList<MonthMark> Months);

/// <summary>Where each year and month of a grid starts, to go straight to a date.</summary>
public static class DateIndex
{
    /// <summary><paramref name="rows"/> come sorted by capture date, in either direction.</summary>
    public static IReadOnlyList<YearMark> Build(IReadOnlyList<AssetSummary> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var years = new List<YearMark>();
        for (var start = 0; start < rows.Count;)
        {
            var year = rows[start].CaptureLocal.Year;
            var months = new List<MonthMark>();
            var end = start;
            while (end < rows.Count && rows[end].CaptureLocal.Year == year)
            {
                var (first, month) = (end, rows[end].CaptureLocal.Month);
                while (end < rows.Count && rows[end].CaptureLocal is var date && date.Month == month && date.Year == year) end++;
                months.Add(new MonthMark(month, first, end - first));
            }

            years.Add(new YearMark(year, start, end - start, months));
            start = end;
        }

        return years;
    }

    /// <summary>Position in <paramref name="years"/>, and in its months, of the photo at <paramref name="index"/>; null when there are none.</summary>
    public static (int Year, int Month)? At(IReadOnlyList<YearMark> years, int index)
    {
        ArgumentNullException.ThrowIfNull(years);
        if (years.Count == 0 || index < 0) return null;
        var year = Last(years, y => y.First <= index);
        return (year, Last(years[year].Months, m => m.First <= index));
    }

    /// <summary>The last one that starts at or before a position, by halves.</summary>
    private static int Last<T>(IReadOnlyList<T> marks, Func<T, bool> startsBefore)
    {
        var (low, high) = (0, marks.Count - 1);
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (startsBefore(marks[middle])) low = middle;
            else high = middle - 1;
        }

        return low;
    }
}
