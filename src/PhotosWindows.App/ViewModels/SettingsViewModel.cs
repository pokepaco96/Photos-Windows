using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Backup;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Maintenance;
using PhotosWindows.Domain;

namespace PhotosWindows.App.ViewModels;

public sealed partial class SettingsViewModel(
    LibraryManager libraries,
    ILibraryContext context,
    BackupService backup,
    LibraryMaintenanceService maintenance,
    ThemeService theme,
    ActivityCenter activity,
    DialogService dialogs,
    WindowContext window,
    NavigationService navigation,
    IAppPaths paths,
    PeopleCoordinator people,
    ISettingsStore settings,
    PhotosWindows.Application.Import.ImportService import,
    OriginalsBackupService originals,
    PhotosWindows.Application.Devices.PhoneImportCoordinator phone,
    PhotosWindows.Application.Organization.OrganizationService organization) : ObservableObject
{
    /// <summary>The orders offered, in the order they are listed.</summary>
    private static readonly AssetSort[] Orders = [AssetSort.CaptureDateDescending, AssetSort.CaptureDateAscending, AssetSort.ImportDateDescending, AssetSort.FileNameAscending];

    private bool _loading;

    private VerificationReport? _lastReport;

    public ObservableCollection<InfoRow> Storage { get; } = [];

    [ObservableProperty] public partial int ThemeIndex { get; set; }
    [ObservableProperty] public partial string LibraryName { get; set; } = string.Empty;
    [ObservableProperty] public partial string LibraryPath { get; set; } = string.Empty;
    [ObservableProperty] public partial string CachePath { get; set; } = string.Empty;
    [ObservableProperty] public partial string VerificationSummary { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasMissing { get; set; }
    [ObservableProperty] public partial bool HasOrphans { get; set; }
    [ObservableProperty] public partial bool HasChanged { get; set; }
    [ObservableProperty] public partial bool HasPartials { get; set; }
    [ObservableProperty] public partial bool? IncludeOriginalsInBackup { get; set; } = true;
    [ObservableProperty] public partial bool? VerifyHashes { get; set; } = false;

    /// <summary>People data (biometric) is left out of backups unless the user ticks this.</summary>
    [ObservableProperty] public partial bool? IncludeFaceDataInBackup { get; set; } = false;

    [ObservableProperty] public partial bool PeopleModelsInstalled { get; set; }
    [ObservableProperty] public partial string PeopleModelsStatus { get; set; } = string.Empty;
    [ObservableProperty] public partial bool PeopleEnabled { get; set; }
    [ObservableProperty] public partial bool PeopleCanEnable { get; set; }
    [ObservableProperty] public partial string PeopleStats { get; set; } = string.Empty;

    public string Version => typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>Order of the photos in the library: one of <see cref="Orders"/>.</summary>
    [ObservableProperty] public partial int OrderIndex { get; set; }

    [ObservableProperty] public partial double SlideshowSeconds { get; set; }

    /// <summary>Work in the background: 0 all the PC can give, 1 half of it, 2 the least.</summary>
    [ObservableProperty] public partial int BackgroundWorkIndex { get; set; }

    partial void OnThemeIndexChanged(int value)
    {
        if (!_loading && value >= 0) theme.Set((AppTheme)value);
    }

    partial void OnOrderIndexChanged(int value)
    {
        if (!_loading && value >= 0) settings.Update(s => s with { DefaultSort = Orders[value] });
    }

    partial void OnSlideshowSecondsChanged(double value)
    {
        if (!_loading && value is >= 1 and <= 60) settings.Update(s => s with { SlideshowSeconds = (int)Math.Round(value) });
    }

    partial void OnBackgroundWorkIndexChanged(int value)
    {
        if (!_loading && value >= 0) settings.Update(s => s with { MaxBackgroundWorkers = WorkersFor(value) });
    }

    private static int WorkersFor(int index) => index switch
    {
        0 => AppSettings.UsualBackgroundWorkers,
        1 => Math.Max(1, AppSettings.UsualBackgroundWorkers / 2),
        _ => 1,
    };

    private void LoadPreferences()
    {
        _loading = true;
        var saved = settings.Load();
        ThemeIndex = (int)saved.Theme;
        OrderIndex = Math.Max(0, Array.IndexOf(Orders, saved.DefaultSort));
        SlideshowSeconds = Math.Clamp(saved.SlideshowSeconds, 1, 60);
        BackgroundWorkIndex = saved.MaxBackgroundWorkers >= WorkersFor(0) ? 0 : saved.MaxBackgroundWorkers >= WorkersFor(1) && WorkersFor(1) > 1 ? 1 : 2;
        _loading = false;
    }

    public async Task LoadAsync()
    {
        LoadPreferences();
        await LoadPeopleAsync();
        if (context.Current is not { } library) return;
        LibraryName = library.Name;
        LibraryPath = library.RootPath;
        CachePath = library.CachePath;
        var report = await libraries.GetStorageReportAsync(CancellationToken.None);
        Storage.Clear();
        var c = report.Catalog;
        Storage.Add(new InfoRow(Loc.Get("Settings_Photos"), c.PhotoCount.ToString("N0", CultureInfo.CurrentCulture)));
        Storage.Add(new InfoRow(Loc.Get("Settings_Videos"), c.VideoCount.ToString("N0", CultureInfo.CurrentCulture)));
        Storage.Add(new InfoRow(Loc.Get("Settings_Albums"), c.AlbumCount.ToString("N0", CultureInfo.CurrentCulture)));
        Storage.Add(new InfoRow(Loc.Get("Settings_ManagedSize"), SelectionActions.FormatBytes(c.ManagedBytes)));
        Storage.Add(new InfoRow(Loc.Get("Settings_ReferencedSize"), SelectionActions.FormatBytes(c.ReferencedBytes)));
        Storage.Add(new InfoRow(Loc.Get("Settings_CatalogSize"), SelectionActions.FormatBytes(report.DatabaseBytes)));
        Storage.Add(new InfoRow(Loc.Get("Settings_CacheSize"), SelectionActions.FormatBytes(report.CacheBytes)));
        if (c.UnavailableFiles > 0) Storage.Add(new InfoRow(Loc.Get("Settings_Unavailable"), c.UnavailableFiles.ToString(CultureInfo.CurrentCulture)));
        if (c.PendingThumbnails > 0) Storage.Add(new InfoRow(Loc.Get("Settings_PendingThumbs"), c.PendingThumbnails.ToString(CultureInfo.CurrentCulture)));
    }

    [RelayCommand]
    private async Task SwitchLibraryAsync()
    {
        if (await IsInUseAsync()) return;
        libraries.Close();
        navigation.ToWelcome();
    }

    /// <summary>Says so when an import or a backup is using this library: it is finished or cancelled first.</summary>
    private async Task<bool> IsInUseAsync()
    {
        if (!activity.IsBusy && !import.IsRunning && !originals.IsRunning && !phone.IsRunning) return false;
        await dialogs.ShowMessageAsync(Loc.Get("Settings_SwitchBusyTitle"), Loc.Get("Settings_SwitchBusyMessage"));
        return true;
    }

    [RelayCommand]
    private Task OpenLibraryFolderAsync() => LaunchFolderAsync(LibraryPath);

    [RelayCommand]
    private Task OpenLogsFolderAsync() => LaunchFolderAsync(paths.LogsPath);

    private static async Task LaunchFolderAsync(string path)
    {
        if (Directory.Exists(path)) await Windows.System.Launcher.LaunchFolderPathAsync(path);
    }

    [RelayCommand]
    private async Task ChangeCacheAsync()
    {
        var folder = await window.PickFolderAsync();
        if (folder is null) return;
        await ChangeAsync("Settings_CacheFailed", () => libraries.SetCacheLocationAsync(folder, CancellationToken.None));
    }

    /// <summary>A change that may fail for reasons the user can put right (no permission, disk full, a wrong folder): it says which.</summary>
    private async Task ChangeAsync(string failedTitle, Func<Task> change)
    {
        try
        {
            await change();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Data.Common.DbException)
        {
            await dialogs.ShowErrorAsync(Loc.Get(failedTitle), ex);
        }

        await LoadAsync();
    }

    [RelayCommand]
    private Task ResetCacheLocationAsync() => ChangeAsync("Settings_CacheFailed", () => libraries.SetCacheLocationAsync(null, CancellationToken.None));

    private async Task LoadPeopleAsync()
    {
        var status = people.Models.GetStatus();
        PeopleModelsInstalled = status.All(m => m.State == ModelState.Installed);
        PeopleModelsStatus = PeopleModelsInstalled
            ? Loc.Format("People_ModelsInstalled", string.Join(", ", status.Select(m => $"{m.Model.DisplayName} ({m.Model.License})")))
            : status.Any(m => m.State == ModelState.Invalid) ? Loc.Get("People_ModelsInvalid") : Loc.Get("People_ModelsMissing");
        PeopleEnabled = context.Current is not null && await people.People.IsEnabledAsync(CancellationToken.None);
        PeopleCanEnable = context.Current is not null && PeopleModelsInstalled && !PeopleEnabled;
        PeopleStats = PeopleEnabled && PeopleModelsInstalled ? PeopleText.Stats(await people.People.GetStatsAsync(CancellationToken.None)) : string.Empty;
    }

    [RelayCommand]
    private async Task DownloadFaceModelsAsync()
    {
        await people.DownloadModelsAsync();
        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task InstallFaceModelsFromFilesAsync()
    {
        await people.InstallModelsFromFilesAsync();
        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task RemoveFaceModelsAsync()
    {
        if (!await dialogs.ConfirmAsync(Loc.Get("People_RemoveModelsTitle"), Loc.Get("People_RemoveModelsMessage"), Loc.Get("People_RemoveModelsButton"))) return;
        people.Models.Uninstall();
        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task EnablePeopleAsync()
    {
        if (await people.EnableAsync() && await dialogs.ConfirmAsync(Loc.Get("People_AnalyzeNowTitle"), Loc.Get("People_AnalyzeNowMessage"), Loc.Get("People_AnalyzeNowButton")))
        {
            people.AnalyzeAsync().OrTellUser();
        }

        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task DisablePeopleAsync()
    {
        if (!await dialogs.ConfirmAsync(Loc.Get("People_DisableTitle"), Loc.Get("People_DisableMessage"), Loc.Get("People_DisableButton"))) return;
        await people.People.DisableAsync(CancellationToken.None);
        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task AnalyzePeopleAsync()
    {
        await people.AnalyzeAsync();
        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task ReanalyzePeopleAsync()
    {
        if (!await dialogs.ConfirmAsync(Loc.Get("People_ReanalyzeTitle"), Loc.Get("People_ReanalyzeMessage"), Loc.Get("People_ReanalyzeButton"))) return;
        await people.People.ResetAnalysisAsync(null, CancellationToken.None);
        await people.AnalyzeAsync();
        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task DeletePeopleDataAsync()
    {
        await people.DeleteAllAsync();
        await LoadPeopleAsync();
    }

    [RelayCommand]
    private async Task ClearCacheAsync()
    {
        if (!await dialogs.ConfirmAsync(Loc.Get("Settings_ClearCache"), Loc.Get("Settings_ClearCacheMessage"), Loc.Get("Settings_ClearCache"))) return;
        await ChangeAsync("Settings_CacheFailed", () => libraries.ClearCacheAsync(CancellationToken.None));
    }

    [RelayCommand]
    private async Task CreateBackupAsync()
    {
        var folder = await window.PickFolderAsync();
        if (folder is null) return;
        var includeOriginals = IncludeOriginalsInBackup == true;
        var includeFaceData = IncludeFaceDataInBackup == true;
        await activity.RunAsync(Loc.Get("Backup_Activity"), async (progress, ct) =>
        {
            var path = await backup.CreateBackupAsync(folder, includeOriginals, StageProgress(progress), ct, includeFaceData);
            return new ActivityOutcome(Loc.Format("Backup_Done", path), InfoBarSeverity.Success, Loc.Get("Export_OpenFolder"), () => LaunchFolderAsync(path).OrTellUser());
        });
    }

    private static InlineProgress<BackupProgress> StageProgress(IProgress<ActivityProgress> progress) => new(b =>
        progress.Report(new ActivityProgress(b.Total > 1 ? (double)b.Done / b.Total : null,
            Loc.Get("BackupStage_" + b.Stage) + (b.Total > 1 ? " " + Loc.Format("Verify_Progress", b.Done, b.Total) : string.Empty))));

    [RelayCommand]
    private async Task VerifyBackupAsync()
    {
        var folder = await window.PickFolderAsync();
        if (folder is null) return;
        // In the activity bar: re-reading a whole backup takes minutes, and it can be cancelled.
        BackupVerification? result = null;
        await activity.RunAsync(Loc.Get("Backup_VerifyTitle"), async (progress, ct) =>
        {
            result = await backup.VerifyAsync(folder, StageProgress(progress), ct);
            return new ActivityOutcome(Loc.Get(result.IsValid ? "Backup_ValidShort" : "Backup_Invalid"), result.IsValid ? InfoBarSeverity.Success : InfoBarSeverity.Error);
        });
        if (result is null) return;
        await dialogs.ShowMessageAsync(Loc.Get("Backup_VerifyTitle"), result.IsValid
            ? Loc.Format("Backup_Valid", result.Manifest!.CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), result.Manifest.AssetCount, result.Manifest.Files.Count)
            : Loc.Get("Backup_Invalid") + Environment.NewLine + string.Join(Environment.NewLine, result.Problems.Take(8).Select(ErrorText.ForBackup)));
    }

    [RelayCommand]
    private async Task RestoreAsNewAsync()
    {
        if (await IsInUseAsync()) return;
        await dialogs.ShowMessageAsync(Loc.Get("Restore_Title"), Loc.Get("Restore_PickBackup"));
        var source = await window.PickFolderAsync();
        if (source is null) return;
        await dialogs.ShowMessageAsync(Loc.Get("Restore_Title"), Loc.Get("Restore_PickDestination"));
        var destination = await window.PickFolderAsync();
        if (destination is null) return;
        LibraryInfo? restored = null;
        await activity.RunAsync(Loc.Get("Restore_Title"), async (progress, ct) =>
        {
            var info = restored = await backup.RestoreAsNewLibraryAsync(source, destination, StageProgress(progress), ct);
            return new ActivityOutcome(Loc.Format("Restore_Done", info.RootPath), InfoBarSeverity.Success);
        });
        if (restored is not null)
        {
            navigation.ToLibrary(LibraryNavigation.AllPhotos);
            navigation.ClearHistory();
        }
    }

    [RelayCommand]
    private async Task RestoreCatalogAsync()
    {
        // Photos that a phone is adding would be left out of the catalog that comes back.
        if (await IsInUseAsync()) return;
        if (!await dialogs.ConfirmAsync(Loc.Get("Restore_CatalogTitle"), Loc.Get("Restore_CatalogMessage"), Loc.Get("Restore_Catalog"))) return;
        var source = await window.PickFolderAsync();
        if (source is null) return;
        var done = false;
        await activity.RunAsync(Loc.Get("Restore_CatalogTitle"), async (progress, ct) =>
        {
            await backup.RestoreCatalogInPlaceAsync(source, StageProgress(progress), ct);
            done = true;
            return new ActivityOutcome(Loc.Get("Restore_CatalogDone"), InfoBarSeverity.Success);
        });
        if (!done) return;
        navigation.ToLibrary(LibraryNavigation.AllPhotos);
        navigation.ClearHistory();
    }

    [RelayCommand]
    private async Task VerifyLibraryAsync()
    {
        var hashes = VerifyHashes == true;
        await activity.RunAsync(Loc.Get("Verify_Activity"), async (progress, ct) =>
        {
            var p = new InlineProgress<VerificationProgress>(v => progress.Report(new ActivityProgress((double)v.Done / Math.Max(1, v.Total), Loc.Format("Verify_Progress", v.Done, v.Total))));
            var report = await maintenance.VerifyAsync(hashes, p, ct);
            _lastReport = report;
            return new ActivityOutcome(Summary(report), report.IsHealthy ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        });
        if (_lastReport is { } r)
        {
            VerificationSummary = Summary(r);
            HasMissing = r.MissingFiles.Count > 0;
            HasOrphans = r.OrphanManagedFiles.Count > 0;
            HasChanged = r.ChangedFiles.Count > 0;
            HasPartials = r.PartialFiles.Count > 0;
        }
    }

    private static string Summary(VerificationReport r) => r.IsHealthy
        ? Loc.Format("Verify_Healthy", r.CheckedFiles)
        : Loc.Format("Verify_Problems", r.CheckedFiles, r.MissingFiles.Count, r.ChangedFiles.Count, r.OrphanManagedFiles.Count, r.PartialFiles.Count, r.CatalogProblems.Count)
            + (r.UnreadableFiles.Count > 0 ? " " + Loc.Format("Verify_Unreadable", r.UnreadableFiles.Count) : string.Empty);

    [RelayCommand]
    private async Task RelinkAsync()
    {
        if (_lastReport is null) return;
        var folder = await window.PickFolderAsync();
        if (folder is null) return;
        var missing = _lastReport.MissingFiles;
        var finished = false;
        await activity.RunAsync(Loc.Get("Verify_Relink"), async (progress, ct) =>
        {
            var p = new InlineProgress<RelinkProgress>(r => progress.Report(new ActivityProgress(r.Checked == 0 ? null : (double)r.Checked / Math.Max(1, r.Total), Loc.Format("Verify_RelinkProgress", r.Examined, r.Relinked, r.Total))));
            var relinked = await maintenance.RelinkMissingAsync(missing, folder, p, ct);
            finished = true;
            return new ActivityOutcome(Loc.Format("Verify_Relinked", relinked, missing.Count), relinked > 0 ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        });
        if (!finished) return;
        organization.NotifyChanged(); // the photos that are back are shown again
        await VerifyLibraryAsync();
    }

    /// <summary>Originals edited with another program: read them again and make their thumbnails again.</summary>
    [RelayCommand]
    private async Task RefreshChangedAsync()
    {
        if (_lastReport is null) return;
        var changed = _lastReport.ChangedFiles;
        var finished = false;
        await activity.RunAsync(Loc.Get("Verify_RefreshChanged"), async (progress, ct) =>
        {
            var p = new InlineProgress<VerificationProgress>(v => progress.Report(new ActivityProgress((double)v.Done / Math.Max(1, v.Total), Loc.Format("Verify_Progress", v.Done, v.Total))));
            var refreshed = await maintenance.RefreshChangedAsync(changed, p, ct);
            finished = true;
            return new ActivityOutcome(Loc.Format("Verify_Refreshed", refreshed, changed.Count), refreshed == changed.Count ? InfoBarSeverity.Success : InfoBarSeverity.Warning);
        });
        if (!finished) return;
        organization.NotifyChanged();
        await VerifyLibraryAsync();
    }

    [RelayCommand]
    private async Task AdoptOrphansAsync()
    {
        if (_lastReport is null || await IsImportingAsync()) return;
        var report = _lastReport;
        var left = true;
        await activity.RunAsync(Loc.Get("Verify_Adopt"), async (_, ct) =>
        {
            var result = await maintenance.AdoptOrphansAsync(report, null, ct);
            left = result.Failed > 0 || result.Status != ImportJobStatus.Completed;
            return new ActivityOutcome(Loc.Format("Import_Summary", result.NewAssetIds.Count, result.Duplicates, result.Skipped, result.Failed), left ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
        });
        organization.NotifyChanged();
        if (!left) HasOrphans = false; // it also went away when nothing had been added, and there was no way to try again
    }

    private async Task<bool> IsImportingAsync()
    {
        if (!activity.IsBusy && !import.IsRunning && !phone.IsRunning) return false;
        await dialogs.ShowMessageAsync(Loc.Get("Settings_SwitchBusyTitle"), Loc.Get("Import_AlreadyRunning"));
        return true;
    }

    [RelayCommand]
    private async Task CleanPartialsAsync()
    {
        // An import is writing copies that are not finished yet: one of those in the report could be in use again.
        if (_lastReport is not { } report || await IsImportingAsync()) return;
        var removed = await Task.Run(() => maintenance.CleanPartialFiles(report));
        HasPartials = false;
        await dialogs.ShowMessageAsync(Loc.Get("Verify_CleanPartials"), Loc.Format("Verify_PartialsRemoved", removed));
    }

    [RelayCommand]
    private async Task RebuildIndexAsync()
    {
        await activity.RunAsync(Loc.Get("Verify_RebuildIndex"), async (_, ct) =>
        {
            await maintenance.RebuildSearchIndexAsync(ct);
            return new ActivityOutcome(Loc.Get("Verify_IndexRebuilt"), InfoBarSeverity.Success);
        });
    }
}
