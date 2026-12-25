using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml.Controls;
using PhotosWindows.Application.Common;

namespace PhotosWindows.App.Services;

public readonly record struct ActivityProgress(double? Fraction, string Message);

public sealed record ActivityOutcome(string Message, InfoBarSeverity Severity, string? ActionText = null, Action? Action = null);

/// <summary>
/// Forwards reports synchronously on the reporting thread. Unlike <see cref="Progress{T}"/> created off the UI
/// thread, it does not hop through the thread pool, so reports keep their order.
/// </summary>
public sealed class InlineProgress<T>(Action<T> handler) : IProgress<T>
{
    public void Report(T value) => handler(value);
}

/// <summary>
/// Shows one long-running operation (import, export, backup, verification) in the shell's status bar with real
/// progress and a Cancel button. Operations run off the UI thread; progress is marshalled back.
/// </summary>
public sealed partial class ActivityCenter(UiThread ui, Announcer announcer, DialogService dialogs, ILogger<ActivityCenter> logger) : ObservableObject
{
    private CancellationTokenSource? _cts;
    private Action? _action;
    private int _run;

    [ObservableProperty] public partial bool IsOpen { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial string Title { get; set; } = string.Empty;
    [ObservableProperty] public partial string Message { get; set; } = string.Empty;
    [ObservableProperty] public partial double Percent { get; set; }
    [ObservableProperty] public partial bool IsIndeterminate { get; set; }
    [ObservableProperty] public partial InfoBarSeverity Severity { get; set; }
    [ObservableProperty] public partial string? ActionText { get; set; }
    [ObservableProperty] public partial bool HasAction { get; set; }

    public event EventHandler? Completed;

    /// <summary>
    /// Runs <paramref name="work"/> unless another activity is running: then it says which one and returns false. Exporting or
    /// checking the library during an import did nothing, without a word.
    /// </summary>
    public async Task<bool> RunAsync(string title, Func<IProgress<ActivityProgress>, CancellationToken, Task<ActivityOutcome>> work)
    {
        if (IsBusy)
        {
            await dialogs.ShowMessageAsync(Loc.Get("Settings_SwitchBusyTitle"), Loc.Format("Activity_Busy", Title));
            return false;
        }

        _cts = new CancellationTokenSource();
        IsBusy = true;
        Title = title;
        Message = Loc.Get("Activity_Starting");
        IsIndeterminate = true;
        Percent = 0;
        Severity = InfoBarSeverity.Informational;
        HasAction = false;
        IsOpen = true; // last: a screen reader reads the bar when it opens, and that was the result of the previous task
        var run = ++_run;
        var progress = new LatestProgress<ActivityProgress>(ui.Post, p =>
        {
            // A report can be delivered after the run finished; it must not overwrite the outcome (UI run #10).
            if (run != _run || !IsBusy) return;
            Message = p.Message;
            IsIndeterminate = p.Fraction is null;
            Percent = (p.Fraction ?? 0) * 100;
        });

        ActivityOutcome outcome;
        var token = _cts.Token;
        try
        {
            outcome = await Task.Run(() => work(progress, token), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            outcome = new ActivityOutcome(Loc.Get("Activity_Cancelled"), InfoBarSeverity.Warning);
        }
        catch (Exception ex)
        {
            // Whatever it is. With one that was not on a list (no network while downloading the models) the bar stayed busy, and
            // nothing could be imported, exported or checked until the app was started again.
            logger.LogWarning(ex, "Activity {Title} failed", title);
            outcome = new ActivityOutcome(Loc.Format("Activity_Failed", ErrorText.For(ex)), InfoBarSeverity.Error);
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
        }

        ui.Post(() =>
        {
            IsBusy = false;
            IsIndeterminate = false;
            Percent = 100;
            Message = outcome.Message;
            Severity = outcome.Severity;
            _action = outcome.Action;
            ActionText = outcome.ActionText;
            HasAction = outcome.Action is not null;
            announcer.Say($"{title}: {outcome.Message}", "activity", outcome.Severity == InfoBarSeverity.Error); // the bar only speaks when it opens
            Completed?.Invoke(this, EventArgs.Empty);
        });
        return true;
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    [RelayCommand]
    private void Dismiss()
    {
        if (!IsBusy) IsOpen = false;
    }

    [RelayCommand]
    private void InvokeAction()
    {
        IsOpen = false;
        _action?.Invoke();
    }
}
