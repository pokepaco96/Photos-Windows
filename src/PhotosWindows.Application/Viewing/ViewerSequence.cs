namespace PhotosWindows.Application.Viewing;

/// <summary>The photos the viewer goes through and which one is on screen, also when some are deleted from it and that is undone.</summary>
public sealed class ViewerSequence
{
    private readonly Stack<(long Id, int Index)> _deleted = new();
    private bool _forward = true;

    public ViewerSequence(IReadOnlyList<long> ids, int index)
    {
        Ids = ids;
        Index = Math.Clamp(index, 0, Math.Max(0, ids.Count - 1));
    }

    public static ViewerSequence Empty { get; } = new([], 0);

    public IReadOnlyList<long> Ids { get; private set; }

    public int Index { get; private set; }

    /// <summary>The photo on screen; null when none is left.</summary>
    public long? Current => Index < Ids.Count ? Ids[Index] : null;

    public bool HasPrevious => Index > 0;

    public bool HasNext => Index < Ids.Count - 1;

    /// <summary>The photo that will probably be seen next: the following one in the direction the user is going.</summary>
    public long? Expected => (_forward ? Index + 1 : Index - 1) is var next && next >= 0 && next < Ids.Count ? Ids[next] : null;

    /// <summary>Goes to the next photo or to the previous one. False when there is none.</summary>
    public bool Move(int step)
    {
        if (Index + step < 0 || Index + step >= Ids.Count) return false;
        _forward = step >= 0;
        Index += step;
        return true;
    }

    /// <summary>A photo was deleted. If it was the one on screen, the next one takes its place, or the previous one at the end.</summary>
    public void Remove(long id)
    {
        var at = 0;
        while (at < Ids.Count && Ids[at] != id) at++;
        if (at == Ids.Count) return;
        _deleted.Push((id, at));
        Ids = [.. Ids.Take(at), .. Ids.Skip(at + 1)];
        if (at < Index) Index--;
        Index = Math.Min(Index, Math.Max(0, Ids.Count - 1));
    }

    /// <summary>
    /// Deleting was undone: the last photo deleted from here goes back to where it was and is the one on screen. False when it
    /// is not one of <paramref name="restored"/>.
    /// </summary>
    public bool Restore(IReadOnlyCollection<long> restored)
    {
        if (!_deleted.TryPeek(out var last) || !restored.Contains(last.Id)) return false;
        _deleted.Pop();
        Index = Math.Min(last.Index, Ids.Count);
        Ids = [.. Ids.Take(Index), last.Id, .. Ids.Skip(Index)];
        return true;
    }
}
