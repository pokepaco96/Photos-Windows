using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml.Media;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Editing;
using PhotosWindows.Domain;

namespace PhotosWindows.App.ViewModels;

public sealed record PresetItem(string Name, string DisplayName)
{
    public string AutomationId => "Preset_" + Name;
}

/// <summary>An edit saved before: when, and what it changed.</summary>
public sealed record VersionItem(int Version, string Text, EditRecipe Recipe)
{
    public string AutomationId => $"Editor_Version_{Version}";
}

public sealed record AspectItem(string Key, string DisplayName, double? Ratio);

/// <summary>Where the editor shows its preview.</summary>
public interface IEditorScreen
{
    /// <summary>
    /// Shows a photo, already turned and cropped, with these colours. False when it cannot be done here (there is no graphics
    /// card): the pixels have to be worked out and given as an image.
    /// </summary>
    Task<bool> TryShowAsync(RasterImage photo, EditRecipe colours);

    void Close();
}

/// <summary>
/// Non-destructive editor. The original is decoded once at preview resolution, and turned and cropped only when that changes;
/// every other change re-runs only the colours. Saving stores the recipe in the catalog; the original file is never written.
/// </summary>
public sealed partial class EditorViewModel(EditingService editing, IAssetRepository assets, NavigationService navigation, DialogService dialogs) : ObservableObject
{
    private const int PreviewSize = 1600;
    private EditSession? _session;
    private RasterImage? _source;
    private (EditRecipe Recipe, RasterImage Photo)? _shaped;
    private Task _rendering = Task.CompletedTask;
    private bool _renderWanted;
    private bool _syncing;
    private readonly LatestLoad _load = new();

    public IReadOnlyList<PresetItem> Presets { get; } = EditPresets.All.Select(p => new PresetItem(p.Name, Loc.Get("Preset_" + p.Name))).ToList();

    public IReadOnlyList<AspectItem> Aspects { get; } =
    [
        new("free", Loc.Get("Aspect_Free"), null),
        new("original", Loc.Get("Aspect_Original"), null),
        new("1:1", "1:1", 1),
        new("4:3", "4:3", 4.0 / 3),
        new("3:2", "3:2", 3.0 / 2),
        new("16:9", "16:9", 16.0 / 9),
        new("4:5", "4:5", 4.0 / 5),
    ];

    /// <summary>Every edit saved for this photo, newest first.</summary>
    [ObservableProperty] public partial IReadOnlyList<VersionItem> Versions { get; set; } = [];

    [ObservableProperty] public partial bool HasVersions { get; set; }

    [ObservableProperty] public partial ImageSource? Preview { get; set; }
    [ObservableProperty] public partial bool IsLoading { get; set; }
    [ObservableProperty] public partial bool IsComparing { get; set; }
    [ObservableProperty] public partial bool IsCropMode { get; set; }
    [ObservableProperty] public partial bool CanUndo { get; set; }
    [ObservableProperty] public partial bool CanRedo { get; set; }
    [ObservableProperty] public partial bool IsDirty { get; set; }
    [ObservableProperty] public partial string FileName { get; set; } = string.Empty;
    [ObservableProperty] public partial string ErrorMessage { get; set; } = string.Empty;
    [ObservableProperty] public partial bool HasError { get; set; }
    [ObservableProperty] public partial int PreviewPixelWidth { get; set; }
    [ObservableProperty] public partial int PreviewPixelHeight { get; set; }

    // Slider values (UI units: -100..100 or 0..100, exposure -3..3)
    [ObservableProperty] public partial double Exposure { get; set; }
    [ObservableProperty] public partial double Brightness { get; set; }
    [ObservableProperty] public partial double Contrast { get; set; }
    [ObservableProperty] public partial double Highlights { get; set; }
    [ObservableProperty] public partial double Shadows { get; set; }
    [ObservableProperty] public partial double Saturation { get; set; }
    [ObservableProperty] public partial double Vibrance { get; set; }
    [ObservableProperty] public partial double Temperature { get; set; }
    [ObservableProperty] public partial double Tint { get; set; }
    [ObservableProperty] public partial double BlackAndWhite { get; set; }
    [ObservableProperty] public partial double Vignette { get; set; }
    [ObservableProperty] public partial double Sharpness { get; set; }
    [ObservableProperty] public partial double Straighten { get; set; }
    [ObservableProperty] public partial AspectItem? SelectedAspect { get; set; }

    /// <summary>Untyped mirror of <see cref="SelectedAspect"/> for the ComboBox two-way binding.</summary>
    public object? SelectedAspectItem
    {
        get => SelectedAspect;
        set => SelectedAspect = value as AspectItem;
    }

    public IEditorScreen? Screen { get; set; }

    public long AssetId => _session?.AssetId ?? 0;

    public EditRecipe Current => _session?.Current ?? EditRecipe.Identity;

    /// <summary>Raised when the crop rectangle changes so the overlay can redraw.</summary>
    public event EventHandler? CropChanged;

    public async Task LoadAsync(long assetId)
    {
        var ct = _load.Start();
        IsLoading = true;
        try
        {
            var asset = await assets.GetAsync(assetId, ct);
            FileName = asset?.FileName ?? string.Empty;
            var session = await editing.StartSessionAsync(assetId, ct);
            Versions = Describe(await editing.GetHistoryAsync(assetId, ct));
            HasVersions = Versions.Count > 0;
            var source = await editing.LoadPreviewSourceAsync(assetId, PreviewSize, ct);
            if (ct.IsCancellationRequested) return; // the page was left: do not keep the decoded photo
            _session = session;
            _source = source;
            if (_source is null)
            {
                HasError = true;
                ErrorMessage = Loc.Get("Viewer_Unavailable");
                return;
            }

            SyncFromRecipe();
            await RenderAsync();
        }
        catch (OperationCanceledException)
        {
            // The page was left.
        }
        catch (Exception ex) when (IsImageError(ex))
        {
            ShowError(ex);
        }
        finally
        {
            IsLoading = false;
        }
    }

    private static List<VersionItem> Describe(IReadOnlyList<StoredRecipe> history) => history.Select((version, i) =>
    {
        var before = i + 1 < history.Count ? history[i + 1].Recipe : EditRecipe.Identity;
        var changed = version.Recipe.IsIdentity ? Loc.Get("Editor_VersionNone") : string.Join(", ", version.Recipe.DifferencesFrom(before).Select(NameOf));
        return new VersionItem(version.Version, $"{version.UpdatedUtc.ToLocalTime():g} · {changed}", version.Recipe);
    }).ToList();

    private static string NameOf(string adjustment) => Loc.Get(adjustment switch
    {
        nameof(EditRecipe.Crop) => "Editor_Crop/Label",
        nameof(EditRecipe.StraightenDegrees) => "Edit_Straighten/Header",
        "Geometry" => "Edit_Turned",
        _ => $"Edit_{adjustment}/Header",
    });

    /// <summary>Puts the photo as it was in an earlier edit. Like any other change, it can be undone and is kept only when saved.</summary>
    public void Recover(VersionItem version)
    {
        Apply(version.Recipe, null);
        SyncFromRecipe();
    }

    private static bool IsImageError(Exception ex) =>
        ex is MediaDecodeException or IOException or UnauthorizedAccessException or OutOfMemoryException or System.Runtime.InteropServices.ExternalException;

    private void ShowError(Exception ex)
    {
        ErrorMessage = ex is MediaDecodeException ? ErrorText.For(ex) : Loc.Get(ex is OutOfMemoryException ? "Viewer_OutOfMemory" : "Viewer_LoadFailed");
        HasError = true;
    }

    /// <summary>The page was left: stop rendering and release the decoded photo.</summary>
    public void Leave()
    {
        _load.Cancel();
        (_source, _shaped) = (null, null);
        ShowPreview(null);
        Screen?.Close();
    }

    private void SyncFromRecipe()
    {
        var r = Current;
        _syncing = true;
        Exposure = r.Exposure;
        Brightness = r.Brightness * 100;
        Contrast = r.Contrast * 100;
        Highlights = r.Highlights * 100;
        Shadows = r.Shadows * 100;
        Saturation = r.Saturation * 100;
        Vibrance = r.Vibrance * 100;
        Temperature = r.Temperature * 100;
        Tint = r.Tint * 100;
        BlackAndWhite = r.BlackAndWhite * 100;
        Vignette = r.Vignette * 100;
        Sharpness = r.Sharpness * 100;
        Straighten = r.StraightenDegrees;
        SelectedAspect = Aspects.FirstOrDefault(a => a.Key == r.AspectRatio) ?? Aspects[0];
        _syncing = false;
        CanUndo = _session?.CanUndo == true;
        CanRedo = _session?.CanRedo == true;
        IsDirty = _session?.IsDirty == true;
        CropChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Apply(EditRecipe next, string? gesture)
    {
        if (_session is null || _syncing) return;
        _session.Apply(next, gesture);
        CanUndo = _session.CanUndo;
        CanRedo = _session.CanRedo;
        IsDirty = _session.IsDirty;
        RenderAsync().OrTellUser();
    }

    partial void OnExposureChanged(double value) => Apply(Current with { Exposure = value }, nameof(Exposure));
    partial void OnBrightnessChanged(double value) => Apply(Current with { Brightness = value / 100 }, nameof(Brightness));
    partial void OnContrastChanged(double value) => Apply(Current with { Contrast = value / 100 }, nameof(Contrast));
    partial void OnHighlightsChanged(double value) => Apply(Current with { Highlights = value / 100 }, nameof(Highlights));
    partial void OnShadowsChanged(double value) => Apply(Current with { Shadows = value / 100 }, nameof(Shadows));
    partial void OnSaturationChanged(double value) => Apply(Current with { Saturation = value / 100 }, nameof(Saturation));
    partial void OnVibranceChanged(double value) => Apply(Current with { Vibrance = value / 100 }, nameof(Vibrance));
    partial void OnTemperatureChanged(double value) => Apply(Current with { Temperature = value / 100 }, nameof(Temperature));
    partial void OnTintChanged(double value) => Apply(Current with { Tint = value / 100 }, nameof(Tint));
    partial void OnBlackAndWhiteChanged(double value) => Apply(Current with { BlackAndWhite = value / 100 }, nameof(BlackAndWhite));
    partial void OnVignetteChanged(double value) => Apply(Current with { Vignette = value / 100 }, nameof(Vignette));
    partial void OnSharpnessChanged(double value) => Apply(Current with { Sharpness = value / 100 }, nameof(Sharpness));
    partial void OnStraightenChanged(double value) => Apply(Current with { StraightenDegrees = value }, nameof(Straighten));

    partial void OnSelectedAspectChanged(AspectItem? value)
    {
        OnPropertyChanged(nameof(SelectedAspectItem));
        if (value is null || _syncing || _source is null) return;
        var crop = Current.Crop;
        var ratio = value.Key == "original" ? OrientedAspect(Current, keepOriginal: true) : value.Ratio;
        if (ratio is { } target)
        {
            crop = FitAspect(crop, target, OrientedAspect(Current, keepOriginal: false) ?? 1);
        }

        Apply(Current with { AspectRatio = value.Key, Crop = crop }, null);
        CropChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called by the crop overlay while dragging (normalised rectangle).</summary>
    public void SetCrop(NormalizedRect crop, bool endOfGesture)
    {
        Apply(Current with { Crop = crop.Clamp() }, "Crop");
        if (endOfGesture) _session?.EndGesture();
    }

    public void EndGesture() => _session?.EndGesture();

    /// <summary>Aspect (w/h) of the oriented image; with keepOriginal the source aspect regardless of quarter turns.</summary>
    public double? OrientedAspect(EditRecipe recipe, bool keepOriginal)
    {
        if (_source is null) return null;
        double w = _source.Width, h = _source.Height;
        if (!keepOriginal && recipe.QuarterTurns % 2 == 1) (w, h) = (h, w);
        return w / h;
    }

    /// <summary>Largest centred rectangle with the requested pixel aspect inside the current crop.</summary>
    public static NormalizedRect FitAspect(NormalizedRect crop, double targetAspect, double imageAspect)
    {
        // Convert to pixel-proportional units where the image is imageAspect × 1.
        var w = crop.Width * imageAspect;
        var h = crop.Height;
        if (w / h > targetAspect) w = h * targetAspect;
        else h = w / targetAspect;
        var nw = w / imageAspect;
        var cx = crop.X + crop.Width / 2;
        var cy = crop.Y + crop.Height / 2;
        return new NormalizedRect(cx - nw / 2, cy - h / 2, nw, h).Clamp();
    }

    /// <summary>
    /// Shows the current recipe. Changes that arrive while one is being shown are joined into the next one. Before, each
    /// change waited 25 ms and cancelled the previous one, so the picture stood still while a slider kept moving.
    /// </summary>
    private Task RenderAsync()
    {
        _renderWanted = true;
        return _rendering.IsCompleted ? _rendering = RenderLatestAsync() : _rendering;
    }

    /// <summary>Everything but the rendering itself runs on the UI thread, one change after another.</summary>
    private async Task RenderLatestAsync()
    {
        while (_renderWanted && _source is { } source)
        {
            _renderWanted = false;
            var recipe = IsComparing ? EditRecipe.Identity : Current;
            if (IsCropMode && !IsComparing) recipe = recipe with { Crop = NormalizedRect.Full }; // show the whole frame while cropping
            try
            {
                var photo = await ShapeAsync(source, recipe.ShapeOnly());
                if (_source != source) continue; // the page was left
                if (Screen is not null && await Screen.TryShowAsync(photo, recipe.ColoursOnly()))
                {
                    if (_source != source) continue;
                    ShowPreview(null);
                }
                else
                {
                    // With transparency, both things at once: the colours of what is nearly transparent do not survive two steps.
                    var picture = photo.IsOpaque
                        ? await editing.RenderPreviewAsync(photo, recipe.ColoursOnly(), PreviewSize, CancellationToken.None)
                        : await editing.RenderPreviewAsync(source, recipe, PreviewSize, CancellationToken.None);
                    if (_source != source) continue;
                    var preview = await ImageLoader.UpdateAsync(Preview, picture);
                    if (_source != source)
                    {
                        (preview as IDisposable)?.Dispose();
                        continue;
                    }

                    ShowPreview(preview);
                }

                PreviewPixelWidth = photo.Width;
                PreviewPixelHeight = photo.Height;
                HasError = false;
                CropChanged?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception ex) when (IsImageError(ex))
            {
                // On the page, not in a dialog: a slider asks for many renders in a row.
                if (_source == source) ShowError(ex);
            }
        }
    }

    /// <summary>The photo turned and cropped. It is kept, because most changes in a row are of the colours only.</summary>
    private async Task<RasterImage> ShapeAsync(RasterImage source, EditRecipe shape)
    {
        if (!shape.HasGeometry && source is { IsOpaque: true, Orientation: 1 } && Math.Max(source.Width, source.Height) <= PreviewSize) return source;
        if (_shaped is { } kept && kept.Recipe == shape) return kept.Photo;
        var photo = await editing.RenderPreviewAsync(source, shape, PreviewSize, CancellationToken.None);
        if (_source == source) _shaped = (shape, photo);
        return photo;
    }

    private void ShowPreview(ImageSource? preview)
    {
        var old = Preview;
        Preview = preview;
        if (old != preview) (old as IDisposable)?.Dispose();
    }

    public void SetComparing(bool comparing)
    {
        if (IsComparing == comparing) return;
        IsComparing = comparing;
        RenderAsync().OrTellUser();
    }

    [RelayCommand]
    private void ToggleCrop()
    {
        IsCropMode = !IsCropMode;
        RenderAsync().OrTellUser();
    }

    [RelayCommand]
    private void ApplyPreset(PresetItem? preset)
    {
        var p = EditPresets.All.FirstOrDefault(x => x.Name == preset?.Name);
        if (p.Apply is null) return;
        Apply(p.Apply(Current), null);
        SyncFromRecipe();
    }

    [RelayCommand] private void RotateLeft() { Apply(Current.RotateCounterClockwise(), null); SyncFromRecipe(); }
    [RelayCommand] private void RotateRight() { Apply(Current.RotateClockwise(), null); SyncFromRecipe(); }
    [RelayCommand] private void FlipHorizontal() { Apply(Current.ToggleFlipHorizontal(), null); SyncFromRecipe(); }
    [RelayCommand] private void FlipVertical() { Apply(Current.ToggleFlipVertical(), null); SyncFromRecipe(); }

    [RelayCommand]
    private void ResetAdjustment(string? name)
    {
        if (string.IsNullOrEmpty(name)) return;
        Apply(Current.Reset(name), null);
        SyncFromRecipe();
    }

    [RelayCommand]
    private void ResetAll()
    {
        Apply(EditRecipe.Identity, null);
        SyncFromRecipe();
    }

    [RelayCommand]
    private void Undo()
    {
        if (_session?.Undo() != true) return;
        SyncFromRecipe();
        RenderAsync().OrTellUser();
    }

    [RelayCommand]
    private void Redo()
    {
        if (_session?.Redo() != true) return;
        SyncFromRecipe();
        RenderAsync().OrTellUser();
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        if (_session is null) return;
        await editing.SaveAsync(_session.AssetId, _session.Current, CancellationToken.None);
        navigation.GoBack();
    }

    [RelayCommand]
    private async Task CancelAsync()
    {
        if (_session?.IsDirty == true &&
            !await dialogs.ConfirmAsync(Loc.Get("Editor_DiscardTitle"), Loc.Get("Editor_DiscardMessage"), Loc.Get("Editor_Discard"), destructive: true))
        {
            return;
        }

        navigation.GoBack();
    }

    [RelayCommand]
    private async Task RevertToOriginalAsync()
    {
        if (_session is null) return;
        if (!await dialogs.ConfirmAsync(Loc.Get("Editor_RevertTitle"), Loc.Get("Editor_RevertMessage"), Loc.Get("Editor_Revert"))) return;
        await editing.RevertToOriginalAsync(_session.AssetId, CancellationToken.None);
        navigation.GoBack();
    }
}
