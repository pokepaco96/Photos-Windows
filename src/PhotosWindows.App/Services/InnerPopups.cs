using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace PhotosWindows.App.Services;

/// <summary>
/// Makes drop-down lists and "More" menus open inside the app's window instead of in a small window of their own.
/// <para>
/// With windows of their own the app closed by itself (0xC000027B) for people using Narrator or any other UI Automation
/// client: open the "Show" list of the library, open a photo and go back, and within 16 to 41 times (in 5 of 6 runs) WinUI
/// removed that window from UI Automation in the middle of a layout pass. That is a call to another process which handles
/// messages while it waits, so XAML ran inside its own layout and failed fast. A dump showed it: Popup measured under the
/// library's header, UiaDisconnectProvider, message loop, XAML. Inside the window there is nothing to disconnect.
/// </para>
/// Set by the styles of ComboBox, CommandBar and AutoSuggestBox in AppStyles.xaml, so it covers every one in the app.
/// </summary>
public static class InnerPopups
{
    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached("Enabled", typeof(bool), typeof(InnerPopups), new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject element) => (bool)element.GetValue(EnabledProperty);

    public static void SetEnabled(DependencyObject element, bool value) => element.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement control || e.NewValue is not true) return;
        control.Loaded += OnLoaded;
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        var control = (FrameworkElement)sender;
        if (KeepInside(control)) return;
        // A hidden control has no template yet: it gets one, and a size, when it is shown.
        control.SizeChanged -= OnFirstSize;
        control.SizeChanged += OnFirstSize;
    }

    private static void OnFirstSize(object sender, SizeChangedEventArgs e)
    {
        var control = (FrameworkElement)sender;
        if (KeepInside(control)) control.SizeChanged -= OnFirstSize;
    }

    /// <summary>False when the control has no popup (yet).</summary>
    private static bool KeepInside(DependencyObject control)
    {
        // Nearest first: the popup is close to the root of the template, before the buttons and texts.
        var pending = new Queue<DependencyObject>([control]);
        while (pending.TryDequeue(out var element))
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
            {
                var child = VisualTreeHelper.GetChild(element, i);
                if (child is Popup popup)
                {
                    popup.ShouldConstrainToRootBounds = true;
                    return true;
                }

                pending.Enqueue(child);
            }
        }

        return false;
    }
}
