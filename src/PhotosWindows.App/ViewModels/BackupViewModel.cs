using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Backup;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;

namespace PhotosWindows.App.ViewModels;

/// <summary>
/// Backup page. Two clearly separate things: the originals backup (plain YEAR/MONTH folders with every original
/// file) and the restorable library backup that lives in Settings.
/// </summary>
public sealed partial class BackupViewModel(
    OriginalsBackupService backup,
    ISettingsStore settings,
    WindowContext window,
    NavigationService navigation,
    ILibraryContext context,
    ILogger<BackupViewModel> logger) : ObservableObject
{
    private CancellationTokenSource? _cts;
    private OriginalsPreflight? _preflight;
    private string? _unfinished;
    private OriginalsUpdatePreview? _update;
    private string? _lastFolder;
    private readonly LatestLoad _analysis = new();

    public ObservableCollection<string> History { get; } = [];
    public ObservableCollection<string> Problems { get; } = [];

    [ObservableProperty] public partial string Destination { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasDestination { get; set; }
    [ObservableProperty] public partial string Analysis { get; set; } = string.Empty;
    [ObservableProperty] public partial string SpaceText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool IsAnalyzing { get; set; }
    [ObservableProperty] public partial bool HasWarning { get; set; }
    [ObservableProperty] public partial string Warning { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasBlocker { get; set; }
    [ObservableProperty] public partial string Blocker { get; set; } = string.Empty;
    /// <summary>Shown only when some originals are unavailable: the user must tick it to export without them.</summary>
    [ObservableProperty] public partial bool CanAcceptIncomplete { get; set; }
    [ObservableProperty] public partial bool AcceptIncomplete { get; set; }
    [ObservableProperty] public partial bool CanStart { get; set; }
    [ObservableProperty] public partial bool CanResume { get; set; }
    /// <summary>A finished backup of this library exists in the destination: it can be brought up to date.</summary>
    [ObservableProperty] public partial bool HasExisting { get; set; }
    [ObservableProperty] public partial string ExistingText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool CanUpdate { get; set; }
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsIdle { get; set; } = true;
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string ProgressText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasResult { get; set; }
    [ObservableProperty] public partial string ResultTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string ResultMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial Microsoft.UI.Xaml.Controls.InfoBarSeverity ResultSeverity { get; set; }
    [ObservableProperty] public partial bool CanOpenFolder { get; set; }
    [ObservableProperty] public partial bool HasProblems { get; set; }
    [ObservableProperty] public partial bool HasHistory { get; set; }

    partial void OnAcceptIncompleteChanged(bool value) => UpdateCanStart();

    partial void OnIsRunningChanged(bool value)
    {
        IsIdle = !value;
        UpdateCanStart();
    }

    public async Task LoadAsync()
    {
        if (IsRunning) return;
        // A result belongs to the moment it was produced: coming back to the page starts from a fresh analysis.
        HasResult = false;
        var s = settings.Load();
        Destination = s.OriginalsBackupDestination ?? string.Empty;
        HasDestination = Destination.Length > 0;
        LoadHistory(s);
        await AnalyzeAsync();
    }

    private void LoadHistory(AppSettings s)
    {
        History.Clear();
        foreach (var h in s.OriginalsBackupHistory)
        {
            History.Add(Loc.Format("Backup_HistoryLine", h.Utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), Loc.Get("Backup_Status_" + h.Status), h.Files, SelectionActions.FormatBytes(h.Bytes), Path.GetFileName(h.Folder)));
        }

        HasHistory = History.Count > 0;
    }

    [RelayCommand]
    private async Task ChooseDestinationAsync()
    {
        var folder = await window.PickFolderAsync();
        if (folder is null) return;
        Destination = folder;
        HasDestination = true;
        settings.Update(s => s with { OriginalsBackupDestination = folder });
        await AnalyzeAsync();
    }

    /// <summary>What the disk and the catalogue say about a destination. Null where there is no destination now.</summary>
    private sealed record Examined(string? Destination, OriginalsPreflight Preflight, string? Unfinished, OriginalsUpdatePreview? Update);

    [RelayCommand]
    private Task AnalyzeAsync() => AnalyzeAsync(keepProblems: false);

    /// <param name="keepProblems">The list on screen says what went wrong in the backup that has just ended: it stays.</param>
    private async Task AnalyzeAsync(bool keepProblems)
    {
        // Choosing another destination during the analysis of the first showed the result of whichever ended last.
        var ct = _analysis.Start();
        if (context.Current is null)
        {
            // No library open: the page shows nothing to analyse.
            (_preflight, Analysis, IsAnalyzing) = (null, string.Empty, false);
            UpdateCanStart();
            return;
        }

        IsAnalyzing = true;
        try
        {
            var wanted = HasDestination ? Destination : null;
            // Away from the window: a disk that is asleep takes seconds, and one of a PC that is off half a minute.
            var found = await Task.Run(() => ExamineAsync(wanted, ct), CancellationToken.None);
            if (ct.IsCancellationRequested) return;
            var p = found.Preflight;
            _preflight = p;
            _destinationFound = found.Destination is not null;
            Analysis = Loc.Format("Backup_Analysis", p.PhotoCount, p.VideoCount, p.FileCount, SelectionActions.FormatBytes(p.TotalBytes));
            if (p.UndatedAssets > 0) Analysis += " " + Loc.Format("Backup_AnalysisUndated", p.UndatedAssets);
            SpaceText = wanted is null ? Loc.Get("Backup_NoDestination")
                : !_destinationFound ? Loc.Get("Backup_DestinationMissing")
                : p.FreeBytes is { } free ? Loc.Format("Backup_Space", SelectionActions.FormatBytes(free), SelectionActions.FormatBytes(p.RequiredBytes))
                : Loc.Get("Backup_SpaceUnknown");

            var missing = p.Unavailable.Count + p.TooLarge.Count;
            HasWarning = missing > 0;
            CanAcceptIncomplete = missing > 0;
            if (missing == 0) AcceptIncomplete = false;
            Warning = missing == 0 ? string.Empty
                : (p.Unavailable.Count > 0 ? Loc.Format("Backup_Unavailable", p.Unavailable.Count) + " " : string.Empty)
                  + (p.TooLarge.Count > 0 ? Loc.Format("Backup_TooLarge", p.TooLarge.Count) : string.Empty);
            if (!keepProblems)
            {
                Problems.Clear();
                foreach (var i in p.Unavailable.Concat(p.TooLarge).Take(200)) Problems.Add(i.OriginalName);
                HasProblems = Problems.Count > 0;
            }

            Blocker = p.DestinationProblem is not null ? Loc.Get("Backup_BadDestination")
                : _destinationFound && !p.EnoughSpace ? Loc.Get("Backup_NotEnoughSpace")
                : p.FileCount == 0 ? Loc.Get("Backup_NothingToCopy")
                : string.Empty;
            HasBlocker = Blocker.Length > 0;
            _unfinished = found.Unfinished;
            CanResume = _unfinished is not null && !IsRunning;
            ShowExisting(found.Update);
            UpdateCanStart();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Data.Common.DbException)
        {
            if (ct.IsCancellationRequested) return;
            logger.LogWarning(ex, "The destination of the backup could not be examined");
            (_preflight, Analysis) = (null, string.Empty);
            Blocker = ErrorText.For(ex);
            HasBlocker = true;
            UpdateCanStart();
        }
        finally
        {
            if (!ct.IsCancellationRequested) IsAnalyzing = false;
        }
    }

    private async Task<Examined> ExamineAsync(string? wanted, CancellationToken ct)
    {
        var destination = wanted is not null && Directory.Exists(wanted) ? wanted : null;
        var preflight = await backup.AnalyzeAsync(destination, ct).ConfigureAwait(false);
        if (destination is null) return new Examined(null, preflight, null, null);
        OriginalsUpdatePreview? update = null;
        try
        {
            // The most recent finished backup in the destination and how many new files it is missing.
            if (backup.FindExisting(destination).FirstOrDefault() is { } existing) update = await backup.AnalyzeUpdateAsync(existing, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
        {
            logger.LogInformation(ex, "An earlier backup in the destination could not be read");
        }

        return new Examined(destination, preflight, backup.FindUnfinished(destination).FirstOrDefault(), update);
    }

    private void ShowExisting(OriginalsUpdatePreview? update)
    {
        _update = update;
        HasExisting = update is not null;
        ExistingText = string.Empty;
        if (update is not { } u) return;
        var when = (u.UpdatedUtc ?? u.CreatedUtc).ToLocalTime().ToString("g", CultureInfo.CurrentCulture);
        var state = u.UpToDate ? Loc.Get("Backup_ExistingUpToDate")
            : u.NewFiles > 0 ? Loc.Format("Backup_ExistingNew", u.NewFiles, SelectionActions.FormatBytes(u.NewBytes))
            : Loc.Get("Backup_ExistingOnlyUnavailable");
        ExistingText = Loc.Format("Backup_Existing", Path.GetFileName(u.Folder), when, u.FilesInBackup) + " " + state;
        if (u.NewFiles > 0 && !u.Preflight.EnoughSpace) ExistingText += " " + Loc.Get("Backup_NotEnoughSpace");
    }

    /// <summary>The destination was there when it was examined.</summary>
    private bool _destinationFound;

    private void UpdateCanStart()
    {
        CanStart = !IsRunning && HasDestination && _preflight is { } p && _destinationFound && p.CanStart && (p.CanBeComplete || AcceptIncomplete);
        CanUpdate = !IsRunning && _update is { } u && u.CanStart && u.NewFiles > 0 && (u.Preflight.CanBeComplete || AcceptIncomplete);
    }

    [RelayCommand]
    private Task UpdateExistingAsync() => _update is not { } u ? Task.CompletedTask : RunAsync((progress, ct) => backup.UpdateAsync(u.Folder, AcceptIncomplete, progress, ct));

    [RelayCommand]
    private Task StartAsync() => RunAsync((progress, ct) => backup.CreateAsync(Destination, AcceptIncomplete, progress, ct));

    [RelayCommand]
    private Task ResumeAsync() => _unfinished is null ? Task.CompletedTask : RunAsync((progress, ct) => backup.ResumeAsync(_unfinished, AcceptIncomplete, progress, ct));

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    private async Task RunAsync(Func<IProgress<OriginalsProgress>, CancellationToken, Task<OriginalsBackupResult>> work)
    {
        var ran = await WhileRunningAsync("Backup_Preparing", "Backup_ResultFailedTitle", async (progress, ct) =>
        {
            try
            {
                ShowResult(await Task.Run(() => work(progress, ct), CancellationToken.None));
            }
            catch (OriginalsBackupBlockedException)
            {
                // The library or the destination changed between the analysis and the start: analyse again and explain.
                await AnalyzeAsync();
                Show(Loc.Get("Backup_ResultBlockedTitle"), HasBlocker ? Blocker : Warning, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning, null);
            }
        });
        // The files that could not be copied are still listed: the analysis put its own list in their place at once.
        if (ran) await AnalyzeAsync(keepProblems: HasResult && HasProblems);
    }

    /// <summary>Does something long with its progress and Cancel on the page. False when something else is under way.</summary>
    private async Task<bool> WhileRunningAsync(string startingText, string failedTitle, Func<IProgress<OriginalsProgress>, CancellationToken, Task> work)
    {
        if (IsRunning) return false;
        IsRunning = true;
        HasResult = false;
        Progress = 0;
        ProgressText = Loc.Get(startingText);
        var cts = _cts = new CancellationTokenSource();
        try
        {
            await work(Reports(), cts.Token);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            Show(Loc.Get("Activity_CancelledShort"), string.Empty, Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational, null);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "The backup, or its check, failed");
            Show(Loc.Get(failedTitle), ErrorText.For(ex), Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, null);
        }
        finally
        {
            _cts = null;
            cts.Dispose();
            IsRunning = false;
        }

        return true;
    }

    private LatestProgress<OriginalsProgress> Reports()
    {
        var started = DateTime.UtcNow;
        var ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        return new LatestProgress<OriginalsProgress>(show => ui.TryEnqueue(() => show()), p =>
        {
            Progress = p.BytesTotal > 0 ? Math.Min(100, 100.0 * p.BytesDone / p.BytesTotal) : 0;
            var seconds = Math.Max(1, (DateTime.UtcNow - started).TotalSeconds);
            var rate = p.BytesDone / seconds;
            var text = Loc.Format("Backup_Progress", p.FilesDone, p.FilesTotal, SelectionActions.FormatBytes(p.BytesDone), SelectionActions.FormatBytes(p.BytesTotal),
                SelectionActions.FormatBytes((long)rate));
            // An estimate only after a few seconds of copying, so the first file does not decide it.
            if (seconds >= 3 && rate > 0 && p.BytesDone < p.BytesTotal)
            {
                text += " · " + Loc.Format("Backup_Remaining", FormatDuration(TimeSpan.FromSeconds((p.BytesTotal - p.BytesDone) / rate)));
            }

            ProgressText = text;
        }, TimeSpan.FromMilliseconds(120));
    }

    /// <summary>"1 h 05 min", "12 min", "40 s": rounded, as an estimate should be.</summary>
    internal static string FormatDuration(TimeSpan t) =>
        t.TotalHours >= 1 ? string.Create(CultureInfo.CurrentCulture, $"{(int)t.TotalHours} h {t.Minutes:00} min")
        : t.TotalMinutes >= 1 ? string.Create(CultureInfo.CurrentCulture, $"{Math.Ceiling(t.TotalMinutes):0} min")
        : string.Create(CultureInfo.CurrentCulture, $"{Math.Max(5, Math.Ceiling(t.TotalSeconds / 5) * 5):0} s");

    private void ShowResult(OriginalsBackupResult r)
    {
        var counts = Loc.Format("Backup_ResultCounts", r.FilesCopied + r.FilesAlreadyPresent, SelectionActions.FormatBytes(r.Bytes), r.Issues.Count, r.Folder);
        var (title, severity) = r.Status switch
        {
            OriginalsBackupStatus.Complete => (Loc.Get("Backup_ResultComplete"), Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success),
            OriginalsBackupStatus.PartialAccepted => (Loc.Get("Backup_ResultPartial"), Microsoft.UI.Xaml.Controls.InfoBarSeverity.Warning),
            OriginalsBackupStatus.Cancelled => (Loc.Get("Backup_ResultCancelled"), Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational),
            _ => (Loc.Get("Backup_ResultIncomplete"), Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error),
        };
        var message = r.Error is null ? counts : Loc.Get(r.Error.Contains("space", StringComparison.Ordinal) ? "Backup_ErrorSpace" : "Backup_ErrorDestination") + " " + counts;
        Show(title, message, severity, Directory.Exists(r.Folder) ? r.Folder : null);
        Problems.Clear();
        foreach (var i in r.Issues.Take(200)) Problems.Add($"{i.OriginalName} — {Loc.Get("Backup_Issue_" + i.Kind)}");
        HasProblems = Problems.Count > 0;

        var entry = new OriginalsBackupHistoryEntry(DateTime.UtcNow, r.Folder, r.FilesCopied + r.FilesAlreadyPresent, r.Bytes, r.Status.ToString());
        settings.Update(s => s with { OriginalsBackupHistory = s.OriginalsBackupHistory.Prepend(entry).Take(10).ToList() });
        LoadHistory(settings.Load());
    }

    private void Show(string title, string message, Microsoft.UI.Xaml.Controls.InfoBarSeverity severity, string? folder)
    {
        ResultTitle = title;
        ResultMessage = message;
        ResultSeverity = severity;
        _lastFolder = folder;
        CanOpenFolder = folder is not null;
        HasResult = true;
    }

    [RelayCommand]
    private async Task OpenFolderAsync()
    {
        if (_lastFolder is not null && Directory.Exists(_lastFolder)) await Windows.System.Launcher.LaunchFolderPathAsync(_lastFolder);
    }

    [RelayCommand]
    private async Task VerifyExistingAsync()
    {
        var folder = await window.PickFolderAsync();
        if (folder is null) return;
        await WhileRunningAsync("Backup_Verifying", "Backup_VerifyFailedTitle", async (progress, ct) =>
        {
            var v = await Task.Run(() => backup.VerifyAsync(folder, progress, ct), CancellationToken.None);
            Problems.Clear();
            foreach (var p in v.Problems.Take(200)) Problems.Add(ErrorText.ForBackup(p));
            HasProblems = Problems.Count > 0;
            Show(Loc.Get(v.IsValid ? "Backup_VerifyOk" : "Backup_VerifyBad"),
                v.Manifest is null ? Loc.Get("Backup_VerifyNotABackup") : Loc.Format("Backup_VerifyCounts", v.FilesChecked, v.Manifest.FileCount, v.Problems.Count),
                v.IsValid ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Error, folder);
        });
    }

    /// <summary>
    /// WinUI keeps an open InfoBar with the colours of the theme it was opened in; re-applying its severity makes it
    /// pick up the new theme (seen in UI run #43: light banner with white text after switching to dark).
    /// </summary>
    public void RefreshThemeDependentState()
    {
        if (!HasResult) return;
        var severity = ResultSeverity;
        ResultSeverity = severity == Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational ? Microsoft.UI.Xaml.Controls.InfoBarSeverity.Success : Microsoft.UI.Xaml.Controls.InfoBarSeverity.Informational;
        ResultSeverity = severity;
    }

    [RelayCommand]
    private void OpenLibraryBackup() => navigation.ToSettings();
}
