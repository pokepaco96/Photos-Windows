using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;

namespace PhotosWindows.App.Services;

/// <summary>
/// The menu written in the template of a row belongs to its container. What has the focus is the container, so inside the
/// template it opened with the right button and never with the menu key or Shift+F10.
/// </summary>
internal static class RowMenu
{
    /// <summary>Call it when the container gets its content; the bindings of the menu go on following the row it shows.</summary>
    public static void MoveToContainer(SelectorItem container)
    {
        if (container.ContentTemplateRoot is not FrameworkElement { ContextFlyout: { } menu } template) return;
        template.ContextFlyout = null;
        container.ContextFlyout = menu;
    }
}
