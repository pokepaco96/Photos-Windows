using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotosWindows.Application.Organization;

namespace PhotosWindows.App.Services;

/// <summary>The brief notice after a change ("3 items hidden") with a button to undo it. Ctrl+Z does the same at any time.</summary>
public sealed partial class UndoNotice : ObservableObject
{
    private static readonly TimeSpan Shown = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan ShownWithoutButton = TimeSpan.FromSeconds(4);

    private readonly UndoHistory _history;
    private readonly DialogService _dialogs;
    private readonly Announcer _announcer;
    private CancellationTokenSource? _hide;

    public UndoNotice(UndoHistory history, DialogService dialogs, Announcer announcer, UiThread ui)
    {
        _history = history;
        _dialogs = dialogs;
        _announcer = announcer;
        history.Added += (_, change) => ui.Post(() => Show(Describe(change), canUndo: true));
        history.Undone += (_, result) => ui.Post(() => Show(result.Count > 0 ? Loc.Format("Undo_Done", Describe(result.Change)) : Loc.Get("Undo_NoLongerPossible"), canUndo: false));
    }

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial string Text { get; set; } = string.Empty;
    [ObservableProperty] public partial bool CanUndo { get; set; }

    /// <summary>The user is on the notice (pointer or keyboard focus): it stays.</summary>
    public bool IsHeld
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            if (value) _hide?.Cancel();
            else if (IsOpen) HideLaterAsync(ShownWithoutButton).Forget();
        }
    }

    [RelayCommand(AllowConcurrentExecutions = true)] // Ctrl+Z several times in a row: each one counts
    private async Task UndoAsync()
    {
        try
        {
            if (await _history.UndoAsync(CancellationToken.None) is null) Show(Loc.Get("Undo_Empty"), canUndo: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
        {
            await _dialogs.ShowErrorAsync(Loc.Get("Undo_Failed"), ex);
        }
    }

    [RelayCommand]
    private void Close()
    {
        IsOpen = false;
        IsHeld = false; // closed with the pointer on it: the next notices would have stayed for ever
        _hide?.Cancel();
    }

    private void Show(string text, bool canUndo)
    {
        Text = text;
        CanUndo = canUndo;
        IsOpen = true;
        _announcer.Say(text, "undo");
        if (!IsHeld) HideLaterAsync(canUndo ? Shown : ShownWithoutButton).Forget();
    }

    private async Task HideLaterAsync(TimeSpan after)
    {
        _hide?.Cancel();
        var cts = _hide = new CancellationTokenSource();
        try
        {
            await Task.Delay(after, cts.Token);
        }
        catch (OperationCanceledException)
        {
            return; // another change, or the user is on it
        }

        IsOpen = false;
    }

    private static string Describe(UndoableChange change) => change.Kind == UndoableKind.ReorderAlbum
        ? Loc.Get("Undo_ReorderAlbum")
        : Loc.Count("Undo_" + change.Kind, change.Ids.Count);
}
