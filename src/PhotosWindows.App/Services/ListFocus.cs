using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace PhotosWindows.App.Services;

/// <summary>
/// Keeps the keyboard focus in a list that is filled again when something of it is deleted or renamed. Its rows are all new
/// then, and the focus went to the first button of the window.
/// </summary>
internal static class ListFocus
{
    public static void Keep(ListViewBase list, Page page)
    {
        var at = -1;
        var queued = false;
        list.GotFocus += (_, e) => at = e.OriginalSource is DependencyObject row && list.IndexFromContainer(row) is >= 0 and var index ? index : at;
        list.LosingFocus += (_, e) =>
        {
            if (e.NewFocusedElement is { } next && list.IndexFromContainer(next) < 0) at = -1;
        };
        list.Items.VectorChanged += (_, _) =>
        {
            if (at < 0 || queued) return;
            var row = at;
            queued = list.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                queued = false;
                // It stayed where it was, or the user has gone to something else meanwhile.
                if (list.XamlRoot is null) return;
                if (FocusManager.GetFocusedElement(list.XamlRoot) is DependencyObject focused && (focused is TextBox || list.IndexFromContainer(focused) >= 0)) return;
                if (list.Items.Count == 0)
                {
                    GoToStartOf(page);
                    return;
                }

                row = Math.Min(row, list.Items.Count - 1);
                list.ScrollIntoView(list.Items[row]);
                list.UpdateLayout();
                (list.ContainerFromIndex(row) as Control)?.Focus(FocusState.Programmatic);
            });
        };
    }

    /// <summary>Nothing is left in the list: the first thing of its page that can be used, instead of nowhere.</summary>
    public static void GoToStartOf(Page page) => (FocusManager.FindFirstFocusableElement(page) as Control)?.Focus(FocusState.Programmatic);
}
