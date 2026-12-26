using Microsoft.UI;
using Microsoft.UI.Windowing;
using PhotosWindows.Application.Library;
using Windows.Graphics;

namespace PhotosWindows.App.Services;

/// <summary>Opens the window where it was closed, and remembers where that is.</summary>
public sealed class WindowMemory(ISettingsStore settings)
{
    private ScreenRect _normal;
    private bool _maximized;

    /// <summary>Call it before the window is shown.</summary>
    public void Restore(AppWindow window)
    {
        var saved = settings.Load().Window;
        var main = Area(DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Primary));
        _normal = WindowPlacement.Restore(saved, WorkAreas(main), main);
        window.MoveAndResize(new RectInt32(_normal.X, _normal.Y, _normal.Width, _normal.Height));
        LimitSize(window); // after moving it: the scale is that of the monitor where it is now
        _maximized = saved?.Maximized == true;
        if (_maximized && window.Presenter is OverlappedPresenter presenter) presenter.Maximize();
        window.Changed += OnChanged;
    }

    /// <summary>Smaller than this, buttons and texts would be left out. Call it again when the scale of the monitor changes.</summary>
    public static void LimitSize(AppWindow window)
    {
        if (window.Presenter is not OverlappedPresenter presenter) return;
        var scale = Math.Max(96, NativeMethods.GetDpiForWindow(Win32Interop.GetWindowFromWindowId(window.Id))) / 96.0;
        var (width, height) = WindowPlacement.Smallest(scale, Area(DisplayArea.GetFromWindowId(window.Id, DisplayAreaFallback.Nearest)));
        presenter.PreferredMinimumWidth = width;
        presenter.PreferredMinimumHeight = height;
        // The limit only counts when the window is resized, and it may have been saved smaller.
        if (presenter.State == OverlappedPresenterState.Restored && (window.Size.Width < width || window.Size.Height < height)) window.Resize(new SizeInt32(Math.Max(width, window.Size.Width), Math.Max(height, window.Size.Height)));
    }

    /// <summary>Call it when the window closes.</summary>
    public void Save()
    {
        if (_normal.Width > 0) settings.Update(s => s with { Window = new SavedWindow(_normal.X, _normal.Y, _normal.Width, _normal.Height, _maximized) });
    }

    /// <summary>
    /// The place it has when it is neither maximised, minimised nor in full screen is what counts, and that is only known while
    /// it is there: closing it maximised would forget it.
    /// </summary>
    private void OnChanged(AppWindow window, AppWindowChangedEventArgs args)
    {
        if (window.Presenter is not OverlappedPresenter presenter) return;
        switch (presenter.State)
        {
            case OverlappedPresenterState.Maximized:
                _maximized = true;
                break;
            case OverlappedPresenterState.Restored:
                _maximized = false;
                _normal = new ScreenRect(window.Position.X, window.Position.Y, window.Size.Width, window.Size.Height);
                break;
        }
    }

    private static List<ScreenRect> WorkAreas(ScreenRect main)
    {
        // By index: the list that FindAll returns cannot be enumerated from .NET (it throws InvalidCastException).
        var areas = new List<ScreenRect> { main };
        var all = DisplayArea.FindAll();
        for (var i = 0; i < all.Count; i++) areas.Add(Area(all[i]));
        return areas;
    }

    private static ScreenRect Area(DisplayArea display) => new(display.WorkArea.X, display.WorkArea.Y, display.WorkArea.Width, display.WorkArea.Height);
}
