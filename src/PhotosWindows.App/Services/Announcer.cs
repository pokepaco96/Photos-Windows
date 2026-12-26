using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;

namespace PhotosWindows.App.Services;

/// <summary>Tells screen readers about things that happen without the focus moving: a change made, a task that ends, an error.</summary>
public sealed class Announcer
{
    private AutomationPeer? _peer;

    /// <summary><paramref name="element"/> is always in the window; what is announced does not depend on it.</summary>
    public void Attach(FrameworkElement element) => _peer = FrameworkElementAutomationPeer.FromElement(element) ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);

    /// <summary>
    /// Call it on the UI thread. <paramref name="about"/> groups the announcements of one thing: only the last one of each is
    /// read when several arrive together. An <paramref name="important"/> one interrupts what is being read.
    /// </summary>
    public void Say(string text, string about, bool important = false)
    {
        if (_peer is null || string.IsNullOrWhiteSpace(text)) return;
        _peer.RaiseNotificationEvent(
            important ? AutomationNotificationKind.ActionAborted : AutomationNotificationKind.ActionCompleted,
            important ? AutomationNotificationProcessing.ImportantMostRecent : AutomationNotificationProcessing.MostRecent,
            text, about);
    }

    /// <summary>
    /// The number of selected photos changed: read once it stops changing. Not when it goes to a single photo, which the
    /// screen reader already reads when the focus arrives there.
    /// </summary>
    public void SaySelection(int selected)
    {
        _selected = selected;
        _settled ??= CreateTimer();
        _settled.Stop();
        _settled.Start();
    }

    private int _selected;
    private int _said;
    private DispatcherTimer? _settled;

    private DispatcherTimer CreateTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var before = _said;
            _said = _selected;
            if (_said == before || (_said <= 1 && before <= 1)) return;
            Say(_said == 0 ? Loc.Get("Selection_None") : Loc.Format("Selection_Count", _said), "selection");
        };
        return timer;
    }
}
