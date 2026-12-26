using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Domain;
using PhotosWindows.Imaging.Gpu;

namespace PhotosWindows.App.Views;

/// <summary>
/// The picture of the editor. With a graphics card its preview goes to the screen without waiting for the page to be drawn
/// again (ADR-0020); otherwise it is an ordinary image, whose pixels the view model works out.
/// </summary>
public sealed partial class EditorScreen : UserControl, IEditorScreen
{
    private static readonly Guid SwapChainPanelNative2 = new("88fd8248-10da-4810-bb4c-010dd27faea9");
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly Viewbox _frame = new() { Stretch = Stretch.Uniform };
    /// <summary>Asked for as soon as the editor opens: it is ready before the photo is decoded.</summary>
    private readonly Task<GpuPreview?> _gpu = Task.Run(static () => Environment.GetEnvironmentVariable("PHOTOSWINDOWS_NO_GPU") == "1" ? null : GpuPreview.TryCreate());
    private GpuPicture? _picture;
    private SwapChainPanel? _panel;
    private RasterImage? _loaded;
    private bool _unavailable, _closed;

    public EditorScreen() => Content = new Grid { Children = { _image, _frame } };

    /// <summary>What is shown when the graphics card is not used.</summary>
    public ImageSource? Source
    {
        get => _image.Source;
        set => _image.Source = value;
    }

    /// <summary>For screen readers it is what it looks like: one picture.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    public async Task<bool> TryShowAsync(RasterImage photo, EditRecipe colours)
    {
        if (_closed) return true;
        if (_unavailable || await _gpu is not { } gpu) return false;
        if (!photo.IsOpaque)
        {
            LeavePicture();
            return _closed;
        }

        var (picture, loaded) = (_picture, _loaded);
        try
        {
            await Task.Run(() =>
            {
                if (picture is null || (picture.Width, picture.Height) != (photo.Width, photo.Height)) (picture, loaded) = (gpu.CreatePicture(photo.Width, photo.Height), null);
                if (loaded != photo) picture.Load(photo);
                picture.Draw(colours);
            });
        }
        catch (Exception ex) when (_closed || GpuPreview.IsGpuError(ex))
        {
            // Its driver was updated, or it was disconnected: from here on, the processor. Or the page was left halfway.
            if (picture != _picture) picture?.Dispose();
            _unavailable = true;
            LeavePicture();
            return _closed;
        }

        if (_closed)
        {
            // The page was left in the meantime.
            picture!.Dispose();
            return true;
        }

        _loaded = photo;
        if (picture == _picture) return true;
        try
        {
            // Another size is another panel: the old one stays until the page draws the new one, never a stretched picture.
            var panel = new SwapChainPanel { Width = picture!.Width, Height = picture.Height };
            Attach(panel, picture.ScreenHandle);
            var (oldPanel, oldPicture) = (_panel, _picture);
            (_panel, _picture) = (panel, picture);
            _frame.Child = panel;
            Source = null;
            if (oldPanel is not null) Attach(oldPanel, 0);
            oldPicture?.Dispose();
            return true;
        }
        catch (Exception ex) when (GpuPreview.IsGpuError(ex))
        {
            if (picture != _picture) picture!.Dispose();
            _unavailable = true;
            LeavePicture();
            return false;
        }
    }

    /// <summary>The page was left: the memory of the graphics card and that of its driver are given back.</summary>
    public void Close()
    {
        _closed = true;
        LeavePicture();
        Source = null;
        _gpu.ContinueWith(static gpu => gpu.Result?.Dispose(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void LeavePicture()
    {
        if (_panel is not null)
        {
            _frame.Child = null;
            Attach(_panel, 0);
        }

        var picture = _picture;
        (_picture, _panel, _loaded) = (null, null, null);
        if (picture is not null) Task.Run(picture.Dispose); // it waits for a preview that is still being drawn
    }

    private static unsafe void Attach(SwapChainPanel panel, nint screen)
    {
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(((WinRT.IWinRTObject)panel).NativeObject.ThisPtr, in SwapChainPanelNative2, out var native));
        try
        {
            var setSwapChainHandle = (delegate* unmanaged[Stdcall]<nint, nint, int>)(*(void***)native)[4];
            Marshal.ThrowExceptionForHR(setSwapChainHandle(native, screen));
        }
        finally
        {
            Marshal.Release(native);
        }
    }

    private sealed partial class Peer(EditorScreen owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Image;

        protected override string GetClassNameCore() => nameof(Image);

        protected override IList<AutomationPeer> GetChildrenCore() => [];
    }
}
