using System.Drawing;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;

namespace PhotosWindows.UIAutomation.Tests;

/// <summary>Selecting photos by dragging a rectangle, and keeping the user's place in the grid and in the viewer.</summary>
public sealed partial class EndToEndTests
{
    [DllImport("user32.dll", EntryPoint = "mouse_event")]
    private static extern void MouseEvent(uint flags, uint dx, uint dy, uint data, nuint extra);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    /// <summary>
    /// Real movement events. Mouse.MoveTo only places the cursor: WinUI raises no pointer events for that while a button
    /// is held down, so a drag made with it is seen as a press and a release.
    /// </summary>
    private static void DragTo(Point from, Point to, int milliseconds = 250)
    {
        var steps = Math.Max(3, milliseconds / 15);
        for (var i = 1; i <= steps; i++)
        {
            var x = from.X + (to.X - from.X) * i / steps - GetSystemMetrics(76);
            var y = from.Y + (to.Y - from.Y) * i / steps - GetSystemMetrics(77);
            MouseEvent(0xC001, (uint)Math.Round(x * 65536.0 / GetSystemMetrics(78) + 0.5), (uint)Math.Round(y * 65536.0 / GetSystemMetrics(79) + 0.5), 0, 0);
            Thread.Sleep(15);
        }

        Thread.Sleep(150);
    }

    private static void Press(Point at)
    {
        Mouse.Position = at;
        Thread.Sleep(120);
        Mouse.Down(MouseButton.Left);
        Thread.Sleep(50);
    }

    private static void Release()
    {
        Mouse.Up(MouseButton.Left);
        Thread.Sleep(300);
    }

    private List<(string Name, Rectangle Bounds, bool Selected)> TilesOnScreen(string gridId = "AssetsGrid", string prefix = "Tile_")
    {
        var grid = App.Find(gridId).BoundingRectangle;
        return App.FindAll(cf => cf.ByControlType(ControlType.ListItem))
            .Where(e => (e.Properties.AutomationId.ValueOrDefault ?? string.Empty).StartsWith(prefix, StringComparison.Ordinal))
            .Select(e => (e.AutomationId, e.BoundingRectangle, e.Patterns.SelectionItem.PatternOrDefault?.IsSelected.ValueOrDefault == true))
            .Where(t => !t.BoundingRectangle.IsEmpty && t.BoundingRectangle.Bottom > grid.Top && t.BoundingRectangle.Top < grid.Bottom)
            .ToList();
    }

    private int SelectedCount(string id = "SelectionText") => App.TryFindById(id) is { } e && Regex.Match(e.Properties.Name.ValueOrDefault ?? string.Empty, @"[\d,.]+") is { Success: true } m
        ? int.Parse(m.Value, NumberStyles.AllowThousands, CultureInfo.InvariantCulture) : 0;

    private double GridPosition(string gridId = "AssetsGrid") => App.Find(gridId).Patterns.Scroll.Pattern.VerticalScrollPercent.Value;

    private void AssertSelectionMatches(Rectangle dragged, string when) => AssertSelectionMatches(TilesOnScreen(), SelectedCount(), dragged, when);

    private void AssertSelectionMatches(List<(string Name, Rectangle Bounds, bool Selected)> tiles, int count, Rectangle dragged, string when)
    {
        var wrong = tiles.Where(t => t.Selected != t.Bounds.IntersectsWith(dragged)).Select(t => $"{t.Name} {t.Bounds} selected={t.Selected}").ToList();
        qa.Evidence.Log($"{when}: {tiles.Count(t => t.Selected)} of {tiles.Count} tiles on screen selected, text says {count}");
        if (tiles.Count == 0 || wrong.Count > 0) throw new InvalidOperationException($"{when}: the selection does not match the rectangle {dragged}: {string.Join("; ", wrong.Take(4))}");
    }

    [Fact, Step(81)]
    public void S81_Select_by_dragging_a_rectangle() => Run(81, "Library: drag a rectangle to select photos (replace, Ctrl, Shift, Escape, edge scrolling)", ["library"], null, () =>
    {
        Nav("Nav_All");
        App.Find("AssetsGrid").Patterns.Scroll.PatternOrDefault?.SetScrollPercent(-1, 0);
        Thread.Sleep(500);
        var tiles = TilesOnScreen();
        var first = tiles.OrderBy(t => t.Bounds.Top).ThenBy(t => t.Bounds.Left).First().Bounds;
        var from = new Point(first.Left + first.Width / 2, first.Top + first.Height / 2);
        var to = new Point(from.X + first.Width, from.Y + first.Height);
        var box = Rectangle.FromLTRB(from.X, from.Y, to.X, to.Y);
        try
        {
            Press(from);
            DragTo(from, to);
            App.Screenshot("81_dragging");
            AssertSelectionMatches(box, "while dragging");
            Release();
            AssertSelectionMatches(box, "after releasing");
            var count = SelectedCount();

            // Escape puts back the previous selection, also with the button still down.
            Press(from);
            DragTo(from, new Point(from.X + 20, from.Y + 20));
            if (SelectedCount() != 1) throw new InvalidOperationException($"A new drag should replace the selection; {SelectedCount()} selected.");
            AppSession.Keys(VirtualKeyShort.ESCAPE);
            App.WaitUntil(() => SelectedCount() == count, "Escape to restore the selection", TimeSpan.FromSeconds(3));
            Release();
            if (SelectedCount() != count) throw new InvalidOperationException("Releasing the button after Escape changed the selection.");

            // Ctrl inverts what the rectangle touches: the first tile leaves the selection.
            using (Keyboard.Pressing(VirtualKeyShort.CONTROL))
            {
                Press(from);
                DragTo(from, new Point(from.X + 20, from.Y + 20));
                Release();
            }

            if (SelectedCount() != count - 1) throw new InvalidOperationException($"Ctrl should remove 1 of {count}; {SelectedCount()} selected.");
            using (Keyboard.Pressing(VirtualKeyShort.SHIFT))
            {
                Press(from);
                DragTo(from, new Point(from.X + 20, from.Y + 20));
                Release();
            }

            if (SelectedCount() != count) throw new InvalidOperationException($"Shift should add it back; {SelectedCount()} of {count} selected.");

            // Below the grid it scrolls by itself: far more photos than fit on the screen end up selected.
            if (qa.Dataset.HasBulk && App.Find("AssetsGrid").Patterns.Scroll.Pattern.VerticallyScrollable)
            {
                var grid = App.Find("AssetsGrid").BoundingRectangle;
                Press(from);
                var below = new Point(from.X + first.Width, grid.Bottom + 40);
                DragTo(from, below);
                App.WaitUntil(() => GridPosition() > 60, "the grid to scroll while dragging below it", TimeSpan.FromSeconds(20));
                var inside = new Point(below.X, grid.Bottom - 200);
                DragTo(below, inside);
                Thread.Sleep(400);
                App.Screenshot("81_after_scrolling");
                AssertSelectionMatches(Rectangle.FromLTRB(from.X, grid.Top - 100_000, inside.X, inside.Y), "after scrolling");
                if (SelectedCount() <= TilesOnScreen().Count(t => t.Selected)) throw new InvalidOperationException("Only the photos on screen were selected.");
                Release();
            }
        }
        finally
        {
            Mouse.Up(MouseButton.Left);
        }
    });

    [Fact, Step(82)]
    public void S82_Marking_favourites_keeps_the_place() => Run(82, "Library: marking favourites in the middle of the grid keeps the position, the selection and the thumbnails", ["library"], null, () =>
    {
        Nav("Nav_All");
        var scroll = App.Find("AssetsGrid").Patterns.Scroll.Pattern;
        if (scroll.VerticallyScrollable) scroll.SetScrollPercent(-1, 50);
        Thread.Sleep(700);
        var grid = App.Find("AssetsGrid").BoundingRectangle;
        var tile = TilesOnScreen().First(t => t.Bounds.Top > grid.Top + 10 && t.Bounds.Bottom < grid.Bottom);
        var center = new Point(tile.Bounds.Left + tile.Bounds.Width / 2, tile.Bounds.Top + tile.Bounds.Height / 2);
        Press(center);
        DragTo(center, new Point(center.X + tile.Bounds.Width, center.Y + 5));
        Release();
        var (selected, position) = (SelectedCount(), GridPosition());
        foreach (var command in new[] { "Cmd_Favorite", "Cmd_Unfavorite" })
        {
            Command(command);
            WaitLibraryIdle();
            Thread.Sleep(600);
            App.Screenshot("82_" + command);
            if (Math.Abs(GridPosition() - position) > 0.5) throw new InvalidOperationException($"{command} moved the grid from {position:0.0} % to {GridPosition():0.0} %.");
            if (SelectedCount() != selected) throw new InvalidOperationException($"{command} changed the selection from {selected} to {SelectedCount()} photos.");
            var name = App.Find(tile.Name).Name;
            if (name.Contains("favorite", StringComparison.OrdinalIgnoreCase) != (command == "Cmd_Favorite")) throw new InvalidOperationException($"After {command} the tile is announced as '{name}'.");
        }
    });

    [Fact, Step(83)]
    public void S83_The_viewer_returns_to_the_photo_that_was_edited() => Run(83, "Viewer: after moving to another photo and opening the editor, going back shows that photo, not the first one", ["viewer"], null, () =>
    {
        Nav("Nav_All");
        OpenInViewer("IMG_0001.jpg");
        var first = App.TextOf("Viewer_FileName");
        // To the next photo that can be edited (a video cannot).
        for (var i = 0; i < 8 && (App.TextOf("Viewer_FileName") == first || !App.Exists("Viewer_Edit")); i++)
        {
            AppSession.Keys(VirtualKeyShort.RIGHT);
            Thread.Sleep(700);
        }

        if (App.TextOf("Viewer_FileName") == first)
        {
            AppSession.Keys(VirtualKeyShort.LEFT); // it was the last one
            Thread.Sleep(700);
        }

        var shown = App.TextOf("Viewer_FileName");
        if (shown == first) throw new InvalidOperationException("There is no other photo to move to.");
        App.Click("Viewer_Edit");
        App.Find("Edit_Exposure", TimeSpan.FromSeconds(30));
        Thread.Sleep(1000);
        App.Click("Editor_Cancel");
        App.WaitUntil(() => App.Exists("Viewer_FileName"), "the viewer after leaving the editor", TimeSpan.FromSeconds(20));
        Thread.Sleep(1000);
        var back = App.TextOf("Viewer_FileName");
        BackToLibrary();
        if (back != shown) throw new InvalidOperationException($"Edited {shown}, but the viewer came back to {back}.");
    });
}
