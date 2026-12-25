using System.Globalization;
using PhotosWindows.Application.Abstractions;

namespace PhotosWindows.Application.Library;

public enum GroupingMode
{
    Days = 0,
    Months = 1,
    Years = 2,
    None = 3,
}

/// <summary>A titled run of consecutive rows of the grid's query.</summary>
public readonly record struct TimelineGroup(string Title, int Start, int Count);

/// <summary>Splits the rows of a grid into day, month or year groups.</summary>
public static class GridTimeline
{
    /// <summary>
    /// Rows come sorted, so a group is a run of rows of the same period. The title is formatted once per group: formatting
    /// the date of every photo to compare the texts was most of the time spent grouping a large library.
    /// </summary>
    public static IReadOnlyList<TimelineGroup> Split(IReadOnlyList<AssetSummary> rows, GroupingMode mode, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (mode == GroupingMode.None) return [new TimelineGroup(string.Empty, 0, rows.Count)];
        var groups = new List<TimelineGroup>();
        for (var start = 0; start < rows.Count;)
        {
            var key = Period(rows[start].CaptureLocal, mode);
            var end = start + 1;
            while (end < rows.Count && Period(rows[end].CaptureLocal, mode) == key) end++;
            groups.Add(new TimelineGroup(Title(rows[start].CaptureLocal, mode, culture), start, end - start));
            start = end;
        }

        return groups;
    }

    private static int Period(DateTime d, GroupingMode mode) => mode switch
    {
        GroupingMode.Years => d.Year,
        GroupingMode.Months => d.Year * 12 + d.Month,
        _ => (int)(d.Ticks / TimeSpan.TicksPerDay),
    };

    private static string Title(DateTime d, GroupingMode mode, CultureInfo culture) => mode switch
    {
        GroupingMode.Years => d.ToString("yyyy", culture),
        GroupingMode.Months => Capitalized(d.ToString("Y", culture), culture),
        _ => Capitalized(d.ToString("D", culture), culture),
    };

    /// <summary>Only the first letter: "Martes, 14 de noviembre", not "Martes, 14 De Noviembre".</summary>
    private static string Capitalized(string text, CultureInfo culture) => text.Length == 0 ? text : char.ToUpper(text[0], culture) + text[1..];
}

/// <summary>Title and photos of a group as shown on screen.</summary>
public sealed record GridGroupShape(string Title, IReadOnlyList<long> Ids);

public enum GridChangeKind
{
    RemoveGroup,
    RemoveItem,

    /// <summary>Insert the new group with the same position.</summary>
    InsertGroup,
    InsertItem,
}

/// <summary>One step from the grid on screen to the new one; positions are those at the moment the step is applied.</summary>
public readonly record struct GridChange(GridChangeKind Kind, int Group, int Item = 0);

/// <summary>
/// Finds the few changes between the grid on screen and a new query. Replacing the whole grid sends it back to the top,
/// forgets the selection and loads every visible thumbnail again; marking one favourite in the middle of thousands of
/// photos did exactly that.
/// </summary>
public static class GridDiff
{
    /// <summary>
    /// Steps to apply in order (none when both are equal), or null when replacing everything is better: too many photos that
    /// come or go, or photos that stay but in another order or group.
    /// </summary>
    public static IReadOnlyList<GridChange>? Plan(IReadOnlyList<GridGroupShape> current, IReadOnlyList<GridGroupShape> target, int maxPhotos)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(target);
        var wanted = target.SelectMany(g => g.Ids).ToHashSet();
        var present = current.SelectMany(g => g.Ids).ToHashSet();
        var changes = new List<GridChange>();
        var photos = 0; // the grid is told of each photo, also of those of a whole group

        // Removals from the end, so the positions still to visit do not move.
        var groups = current.ToList();
        for (var g = groups.Count - 1; g >= 0; g--)
        {
            var ids = groups[g].Ids;
            var kept = new List<long>(ids.Count);
            foreach (var id in ids) if (wanted.Contains(id)) kept.Add(id);
            if (kept.Count == ids.Count && kept.Count > 0) continue;
            photos += ids.Count - kept.Count;
            if (photos > maxPhotos) return null;
            if (kept.Count == 0 && current.Count > 1)
            {
                changes.Add(new GridChange(GridChangeKind.RemoveGroup, g));
                groups.RemoveAt(g);
            }
            else
            {
                for (var i = ids.Count - 1; i >= 0; i--) if (!wanted.Contains(ids[i])) changes.Add(new GridChange(GridChangeKind.RemoveItem, g, i));
                groups[g] = new GridGroupShape(groups[g].Title, kept);
            }
        }

        for (var g = 0; g < target.Count; g++)
        {
            var next = target[g];
            var before = changes.Count;
            if (g < groups.Count && groups[g].Title == next.Title && Follows(groups[g].Ids, next.Ids, present))
            {
                for (int i = 0, old = 0; i < next.Ids.Count; i++)
                {
                    if (old < groups[g].Ids.Count && groups[g].Ids[old] == next.Ids[i]) old++;
                    else changes.Add(new GridChange(GridChangeKind.InsertItem, g, i));
                }

                photos += changes.Count - before;
            }
            else
            {
                if (next.Ids.Any(present.Contains)) return null;
                changes.Add(new GridChange(GridChangeKind.InsertGroup, g));
                groups.Insert(g, next);
                photos += next.Ids.Count;
            }

            if (photos > maxPhotos) return null;
        }

        return groups.Count == target.Count ? changes : null;
    }

    /// <summary>True when <paramref name="next"/> is <paramref name="old"/> with only new photos added among them.</summary>
    private static bool Follows(IReadOnlyList<long> old, IReadOnlyList<long> next, HashSet<long> present)
    {
        var i = 0;
        foreach (var id in next)
        {
            if (i < old.Count && old[i] == id) i++;
            else if (present.Contains(id)) return false;
        }

        return i == old.Count;
    }
}
