namespace PhotosWindows.App.Services;

/// <summary>
/// How many pages of each kind are still in memory, for the log. After hundreds of navigations there must be one or two of
/// each: a number that keeps growing is a page something still holds (an event never unsubscribed, a timer).
/// </summary>
public sealed class LivePages
{
    private readonly Lock _lock = new();
    private readonly List<WeakReference> _pages = [];

    public void Add(object page)
    {
        lock (_lock)
        {
            _pages.RemoveAll(p => p.Target is null || ReferenceEquals(p.Target, page));
            _pages.Add(new WeakReference(page));
        }
    }

    public override string ToString()
    {
        lock (_lock)
        {
            return string.Join(' ', _pages.Select(p => p.Target?.GetType().Name).OfType<string>().CountBy(n => n).OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}:{p.Value}"));
        }
    }
}
