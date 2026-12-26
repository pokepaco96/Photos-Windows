using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Devices;
using PhotosWindows.Domain;

namespace PhotosWindows.App.ViewModels;

public sealed partial class DeviceItemViewModel(DeviceMediaItem item) : ObservableObject
{
    public DeviceMediaItem Item { get; } = item;
    public string Name => Item.Name;
    public bool IsVideo => Item.MediaType == MediaType.Video;
    public string Details => string.Join(" · ", new[]
    {
        Item.Created?.ToString("g", CultureInfo.CurrentCulture),
        Item.Size is { } s ? SelectionActions.FormatBytes(s) : null,
    }.Where(p => p is not null));
    public string AutomationName => $"{Name}, {Loc.Get(IsVideo ? "Tile_Video" : "Tile_Photo")}, {Details}";

    [ObservableProperty] public partial ImageSource? Thumbnail { get; set; }

    /// <summary>The grid has a tile for it.</summary>
    public bool IsShown { get; set; }

    /// <summary>The preview as the device gave it, a few kilobytes: scrolling back does not ask the device again.</summary>
    public byte[]? Encoded { get; set; }

    /// <summary>The tile left the screen. A phone has thousands of photos: only the bitmaps of the visible ones are kept.</summary>
    public void Hide()
    {
        IsShown = false;
        Thumbnail = null;
    }
}

public sealed record DeviceOption(PortableDevice Device)
{
    public override string ToString() => Device.Name;
}

/// <summary>
/// Devices page: browse a connected phone or camera without importing, preview, and import a selection.
/// Browsing and "import only" never write to the device. "Import and delete" is offered only when the session
/// reports verified delete support, after an explicit confirmation.
/// </summary>
public sealed partial class DevicesViewModel(
    IPortableMediaDeviceProvider provider,
    PhoneImportCoordinator coordinator,
    ILibraryContext library,
    Announcer announcer,
    DialogService dialogs) : ObservableObject
{
    private IPortableDeviceSession? _session;
    private IReadOnlyList<DeviceMediaItem> _all = [];
    private CancellationTokenSource? _cts;

    /// <summary>From choosing a device until another one is chosen, it goes away or the page is left.</summary>
    private readonly LatestLoad _load = new();
    private CancellationToken _open;
    private readonly LatestLoad _preview = new();

    /// <summary>A phone answers one thing at a time: more requests at once only delay the ones for what is on screen now.</summary>
    private readonly SemaphoreSlim _deviceReads = new(2);
    private bool _choosing;
    private bool _left;

    public ObservableCollection<DeviceOption> Devices { get; } = [];
    public SelectableCollection<DeviceItemViewModel> Items { get; } = [];
    public ObservableCollection<string> ResultLines { get; } = [];

    [ObservableProperty] public partial DeviceOption? SelectedDevice { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial string Status { get; set; } = string.Empty;
    [ObservableProperty] public partial bool ShowHelp { get; set; } = true;
    [ObservableProperty] public partial bool HasItems { get; set; }
    [ObservableProperty] public partial string Summary { get; set; } = string.Empty;
    [ObservableProperty] public partial int TypeIndex { get; set; }
    [ObservableProperty] public partial int SortIndex { get; set; }
    [ObservableProperty] public partial int SelectedCount { get; set; }
    [ObservableProperty] public partial string SelectionText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool CanImportSelection { get; set; }
    [ObservableProperty] public partial bool CanImportAll { get; set; }
    /// <summary>False = keep on the device (default); true = delete after a verified copy.</summary>
    [ObservableProperty] public partial bool DeleteAfterImport { get; set; }
    [ObservableProperty] public partial bool DeleteAvailable { get; set; }
    [ObservableProperty] public partial bool DeleteUnavailable { get; set; } = true;
    [ObservableProperty] public partial bool IsImporting { get; set; }
    [ObservableProperty] public partial bool IsIdle { get; set; } = true;
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string ProgressText { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasResult { get; set; }
    [ObservableProperty] public partial string ResultTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string ResultMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial InfoBarSeverity ResultSeverity { get; set; }
    [ObservableProperty] public partial bool HasResultLines { get; set; }
    [ObservableProperty] public partial ImageSource? Preview { get; set; }
    [ObservableProperty] public partial string PreviewTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string PreviewNote { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasPreview { get; set; }

    partial void OnSelectedDeviceChanged(DeviceOption? value)
    {
        if (!_choosing) OpenDeviceAsync(value).OrTellUser();
    }

    partial void OnTypeIndexChanged(int value) => ApplyView();
    partial void OnSortIndexChanged(int value) => ApplyView();

    partial void OnIsImportingChanged(bool value)
    {
        IsIdle = !value;
        UpdateCommands();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        _left = false;
        if (IsImporting) return; // the page was left while importing: it is still there, with its progress and Cancel
        IsLoading = true;
        IReadOnlyList<PortableDevice> devices;
        try
        {
            devices = provider.IsSupported ? await Task.Run(() => provider.GetDevicesAsync(CancellationToken.None)) : [];
        }
        catch
        {
            IsLoading = false;
            throw;
        }

        if (_left || IsImporting) return;
        var previous = SelectedDevice?.Device.Id;
        // Filling the list changes the selection several times: the device is opened once, at the end.
        _choosing = true;
        try
        {
            Devices.Clear();
            foreach (var d in devices) Devices.Add(new DeviceOption(d));
            SelectedDevice = Devices.FirstOrDefault(d => d.Device.Id == previous) ?? Devices.FirstOrDefault();
        }
        finally
        {
            _choosing = false;
        }

        await OpenDeviceAsync(SelectedDevice);
        if (Devices.Count > 0) return;
        Status = Loc.Get(provider.IsSupported ? "Devices_None" : "Devices_Unsupported");
        ShowHelp = true;
    }

    private async Task OpenDeviceAsync(DeviceOption? option)
    {
        var ct = _load.Start();
        await CloseSessionAsync();
        if (ct.IsCancellationRequested) return;
        IsLoading = option is not null;
        if (option is null) return;
        IPortableDeviceSession? opened = null;
        try
        {
            if (option.Device.Access == DeviceAccess.NoAccess)
            {
                Status = Loc.Format("Devices_NoAccess", option.Device.Name);
                ShowHelp = true;
                return;
            }

            var session = opened = await Task.Run(() => provider.OpenAsync(option.Device.Id, ct), ct);
            var items = await Task.Run(() => session.ListMediaAsync(null, ct), ct);
            if (ct.IsCancellationRequested) return;
            _session = session;
            opened = null;
            _open = ct;
            _all = items;
            DeleteAvailable = session.CanDelete;
            DeleteUnavailable = !session.CanDelete;
            if (!session.CanDelete) DeleteAfterImport = false;
            ShowHelp = items.Count == 0;
            Status = items.Count == 0 ? Loc.Format("Devices_Empty", option.Device.Name) : Loc.Format("Devices_Connected", option.Device.Name);
            ApplyView();
        }
        catch (OperationCanceledException)
        {
            // Another device was chosen, or the page was left.
        }
        catch (DeviceUnavailableException)
        {
            // Only if it is still the chosen one: a phone unplugged before used to close the device chosen after it.
            if (!ct.IsCancellationRequested) await DeviceLostAsync();
        }
        finally
        {
            if (!ct.IsCancellationRequested) IsLoading = false;
            if (opened is not null) await opened.DisposeAsync();
        }
    }

    private void ApplyView()
    {
        IEnumerable<DeviceMediaItem> view = TypeIndex switch
        {
            1 => _all.Where(i => i.MediaType == MediaType.Photo),
            2 => _all.Where(i => i.MediaType == MediaType.Video),
            _ => _all,
        };
        view = SortIndex switch
        {
            1 => view.OrderBy(i => i.Created ?? DateTime.MaxValue).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
            2 => view.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.FolderId, StringComparer.Ordinal),
            _ => view.OrderByDescending(i => i.Created ?? DateTime.MinValue).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase),
        };
        Items.ReplaceAll(view.Select(i => new DeviceItemViewModel(i))); // one change, not one per photo of the phone
        HasItems = Items.Count > 0;
        Summary = _all.Count == 0 ? string.Empty : Loc.Format("Devices_Summary", _all.Count(i => i.MediaType == MediaType.Photo), _all.Count(i => i.MediaType == MediaType.Video));
        UpdateSelection([]);
    }

    public void UpdateSelection(IReadOnlyList<DeviceItemViewModel> selected)
    {
        _selection = selected;
        SelectedCount = selected.Count;
        ShowCount(selected.Count);
        UpdateCommands();
        ShowPreviewAsync(selected.Count == 1 ? selected[0] : null).Forget();
    }

    /// <summary>Only the text: while a rectangle is being dragged the number changes with it, and nothing else.</summary>
    public void ShowCount(int selected) => SelectionText = selected == 0 ? string.Empty : Loc.Format("Selection_Count", selected);

    private IReadOnlyList<DeviceItemViewModel> _selection = [];

    private void UpdateCommands()
    {
        var ready = !IsImporting && _session is not null && library.Current is not null;
        CanImportSelection = ready && SelectedCount > 0;
        CanImportAll = ready && _all.Count > 0;
    }

    public async Task LoadThumbnailAsync(DeviceItemViewModel item)
    {
        item.IsShown = true;
        if (item.Thumbnail is not null || _session is not { } session) return;
        var ct = _open;
        try
        {
            var bytes = item.Encoded;
            if (bytes is null)
            {
                await _deviceReads.WaitAsync(ct);
                try
                {
                    if (!item.IsShown || item.Encoded is not null) return; // scrolled past while it waited, or asked for twice
                    bytes = await Task.Run(() => session.GetThumbnailAsync(item.Item.ObjectId, 256, ct), ct);
                }
                finally
                {
                    _deviceReads.Release();
                }

                if (bytes is null) return;
                if (bytes.Length <= MaxKeptPreviewBytes) item.Encoded = bytes;
            }

            if (!item.IsShown || ct.IsCancellationRequested) return;
            var bitmap = await ImageLoader.FromBytesAsync(bytes, 256);
            if (item.IsShown && !ct.IsCancellationRequested) item.Thumbnail = bitmap;
        }
        catch (OperationCanceledException)
        {
            // The device or the page is no longer there.
        }
        catch (DeviceUnavailableException)
        {
            // Unplugged while its thumbnails loaded. The page went on saying "connected" over empty tiles.
            await SessionLostAsync(session);
        }
        catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // No preview for this item: the tile keeps its placeholder.
        }
    }

    private const int MaxKeptPreviewBytes = 64 * 1024;

    /// <summary>
    /// A read found the device gone. During an import nothing is closed: the import finds out too, stops and says what was
    /// copied; closing its session first would report the rest as missing photos instead of a disconnected phone.
    /// </summary>
    private Task SessionLostAsync(IPortableDeviceSession session) =>
        ReferenceEquals(session, _session) && !IsImporting ? DeviceLostAsync() : Task.CompletedTask;

    /// <summary>Preview of one item read straight from the device. Nothing is written to the library or the device.</summary>
    private async Task ShowPreviewAsync(DeviceItemViewModel? item)
    {
        var ct = _preview.Start();
        Preview = null;
        HasPreview = item is not null;
        if (item is null || _session is not { } session) return;
        PreviewTitle = item.Name;
        PreviewNote = item.IsVideo ? Loc.Get("Devices_PreviewVideoNote") : string.Empty;
        Preview = item.Thumbnail;
        if (item.IsVideo || item.Item.Size is > 80L * 1024 * 1024) return;
        try
        {
            var bytes = await Task.Run(async () =>
            {
                await using var stream = await session.OpenReadAsync(item.Item.ObjectId, ct);
                using var memory = new MemoryStream();
                await stream.CopyToAsync(memory, ct);
                return memory.ToArray();
            }, ct);
            if (ct.IsCancellationRequested) return;
            var bitmap = await ImageLoader.FromBytesAsync(bytes, 1600);
            if (!ct.IsCancellationRequested) Preview = bitmap;
        }
        catch (OperationCanceledException)
        {
            // Another photo was selected: reading the whole of the previous one from the phone stops.
        }
        catch (DeviceUnavailableException)
        {
            await SessionLostAsync(session);
        }
        catch (Exception ex) when (ex is IOException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            // The format cannot be shown here (e.g. HEIC without the Windows extension): say so, keep the thumbnail.
            if (!ct.IsCancellationRequested) PreviewNote = Loc.Get("Devices_PreviewUnavailable");
        }
    }

    [RelayCommand]
    private Task ImportSelectionAsync() => ImportAsync(_selection.Select(i => i.Item).ToList());

    [RelayCommand]
    private Task ImportAllAsync() => ImportAsync(_all);

    [RelayCommand]
    private void CancelImport() => _cts?.Cancel();

    private async Task ImportAsync(IReadOnlyList<DeviceMediaItem> selection)
    {
        if (IsImporting || _session is not { } session || selection.Count == 0) return;
        var withCompanions = PhoneImportCoordinator.WithCompanions(selection, _all);
        var mode = DeleteAfterImport && session.CanDelete ? PhoneImportMode.DeleteAfterVerifiedCopy : PhoneImportMode.KeepOnDevice;
        DeviceDeleteConsent? consent = null;
        if (mode == PhoneImportMode.DeleteAfterVerifiedCopy)
        {
            // The destructive mode needs an explicit, informed confirmation for exactly this selection.
            if (!await dialogs.ConfirmAsync(Loc.Get("Devices_DeleteTitle"), Loc.Format("Devices_DeleteMessage", withCompanions.Count, session.Device.Name), Loc.Get("Devices_DeleteConfirm"), destructive: true)) return;
            consent = new DeviceDeleteConsent(withCompanions.Count, DateTime.UtcNow);
        }

        IsImporting = true;
        HasResult = false;
        Progress = 0;
        _cts = new CancellationTokenSource();
        var ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        var progress = new LatestProgress<PhoneImportProgress>(show => ui.TryEnqueue(() => show()), p =>
        {
            Progress = p.Total > 0 ? 100.0 * p.Done / p.Total : 0;
            ProgressText = Loc.Format("Devices_Stage_" + p.Stage, p.Done, p.Total, p.CurrentName);
        });
        try
        {
            var token = _cts.Token;
            PhoneImportResult result;
            try
            {
                result = await Task.Run(() => coordinator.ImportAsync(session, selection, _all, mode, consent, progress, token));
            }
            catch (InsufficientSpaceException ex) when (ex.RequiredBytes > 0)
            {
                if (!await dialogs.ConfirmAsync(Loc.Get("Space_Title"), Loc.Format("Space_ImportMessage", SelectionActions.FormatBytes(ex.RequiredBytes), SelectionActions.FormatBytes(ex.AvailableBytes)), Loc.Get("Space_Continue"), destructive: true)) throw;
                result = await Task.Run(() => coordinator.ImportAsync(session, selection, _all, mode, consent, progress, token, allowLowSpace: true));
            }

            ShowResult(result, mode);
            if (result.DeviceLost) await DeviceLostAsync(keepResult: true);
            else if (result.Deleted > 0 && !_left) await OpenDeviceAsync(SelectedDevice); // the device content changed
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Data.Common.DbException)
        {
            ResultTitle = Loc.Get("Devices_ResultFailed");
            ResultMessage = ErrorText.For(ex);
            ResultSeverity = InfoBarSeverity.Error;
            HasResult = true;
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            IsImporting = false;
            if (_left) await CloseSessionAsync(); // the page was left meanwhile: the device was only kept for the import
        }
    }

    private void ShowResult(PhoneImportResult r, PhoneImportMode mode)
    {
        ResultTitle = Loc.Get(r.DiskFull ? "Devices_ResultDiskFull" : r.Cancelled ? "Devices_ResultCancelled" : r.DeviceLost ? "Devices_ResultLost" : "Devices_ResultDone");
        ResultMessage = Loc.Format("Devices_ResultCounts", r.Imported, r.AlreadyInLibrary, r.Failed, r.Unavailable)
            + (mode == PhoneImportMode.DeleteAfterVerifiedCopy ? " " + Loc.Format("Devices_ResultDeleted", r.Deleted, r.Items.Count(i => i is { Verified: true, DeletedFromDevice: false })) : " " + Loc.Get("Devices_ResultKept"))
            + (r.Converted > 0 ? " " + Loc.Format("Devices_ResultConverted", r.Converted) : string.Empty);
        ResultSeverity = r.DiskFull || r.Cancelled || r.DeviceLost || r.Failed > 0 || r.Unavailable > 0 || r.Converted > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
        ResultLines.Clear();
        foreach (var i in r.Items.Where(i => i.Status is PhoneItemStatus.Failed or PhoneItemStatus.Unavailable || i.FormatMismatch || i.KeptReason is not null || i.DeletedFromDevice).Take(300))
        {
            var what = i.DeletedFromDevice ? Loc.Get("Devices_Line_Deleted")
                : i.Status == PhoneItemStatus.Failed ? Loc.Get("Devices_Line_Failed")
                : i.Status == PhoneItemStatus.Unavailable ? Loc.Get("Devices_Line_Unavailable")
                : i.KeptReason is { } reason ? Loc.Get("Devices_Kept_" + reason.Replace("-", string.Empty, StringComparison.Ordinal))
                : Loc.Get("Devices_Line_Converted");
            ResultLines.Add($"{i.Item.Name} — {what}");
        }

        HasResultLines = ResultLines.Count > 0;
        HasResult = true;
    }

    private async Task DeviceLostAsync(bool keepResult = false)
    {
        _load.Cancel();
        IsLoading = false;
        await CloseSessionAsync();
        Status = Loc.Get("Devices_Lost");
        announcer.Say(Status, "device", important: true);
        ShowHelp = true;
        if (!keepResult) HasResult = false;
    }

    private async Task CloseSessionAsync()
    {
        var session = _session;
        _session = null;
        _all = [];
        Items.Clear();
        HasItems = false;
        Summary = string.Empty;
        Preview = null;
        HasPreview = false;
        DeleteAvailable = false;
        DeleteUnavailable = true;
        UpdateSelection([]);
        if (session is not null) await session.DisposeAsync();
    }

    /// <summary>
    /// The page was left: what it was reading stops and the device is released, unless an import is going on. The page
    /// itself is kept (NavigationCacheMode), so coming back shows the import with its progress and Cancel; it used to be a
    /// new page, with no trace of the import and ready to start another one.
    /// </summary>
    public async Task LeaveAsync()
    {
        _left = true;
        if (IsImporting) return;
        _load.Cancel();
        await CloseSessionAsync();
        DeleteAfterImport = false; // the destructive choice is made again every time
        HasResult = false;
    }
}
