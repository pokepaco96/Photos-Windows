using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.ViewModels;

namespace PhotosWindows.App.Views;

public sealed partial class EditorPage : Page
{
    public EditorPage()
    {
        ViewModel = App.Services.GetRequiredService<EditorViewModel>();
        InitializeComponent();
        ViewModel.Screen = Screen;
        Crop.Attach(ViewModel);
        ViewModel.CropChanged += (_, _) => UpdateCropLayout();
        // Releasing the mouse ends a slider gesture: the next drag becomes a new undo step.
        Adjustments.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => ViewModel.EndGesture()), handledEventsToo: true);
        // As in the viewer: the button that was pressed is gone, and the focus went to "Back", where the space bar left the editor.
        Loaded += (_, _) => Focus(FocusState.Programmatic);
    }

    /// <summary>With the focus in the page, a screen reader says which photo it is: a page has nothing to say by itself.</summary>
    protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);

    public EditorViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        if (e.Parameter is long id) await ViewModel.LoadAsync(id);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Leave();

    private void OnPreviewSizeChanged(object sender, SizeChangedEventArgs e) => UpdateCropLayout();

    private void UpdateCropLayout()
    {
        if (ViewModel.PreviewPixelWidth <= 0 || PreviewHost.ActualWidth <= 0) return;
        var scale = Math.Min(PreviewHost.ActualWidth / ViewModel.PreviewPixelWidth, PreviewHost.ActualHeight / ViewModel.PreviewPixelHeight);
        var w = ViewModel.PreviewPixelWidth * scale;
        var h = ViewModel.PreviewPixelHeight * scale;
        Crop.SetImageBounds(new Windows.Foundation.Rect((PreviewHost.ActualWidth - w) / 2, (PreviewHost.ActualHeight - h) / 2, w, h));
    }

    private void OnPresetClick(object sender, RoutedEventArgs e) => ViewModel.ApplyPresetCommand.Execute((sender as FrameworkElement)?.Tag as PresetItem);

    private void OnVersionsOpening(object? sender, object e)
    {
        var menu = (MenuFlyout)sender!;
        menu.Items.Clear();
        foreach (var version in ViewModel.Versions)
        {
            var item = new MenuFlyoutItem { Text = version.Text };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, version.AutomationId);
            if (version.Recipe == ViewModel.Current) item.Icon = new SymbolIcon(Symbol.Accept); // the one on screen
            item.Click += (_, _) => ViewModel.Recover(version);
            menu.Items.Add(item);
        }
    }

    private void OnCompareChecked(object sender, RoutedEventArgs e) => ViewModel.SetComparing(true);

    private void OnCompareUnchecked(object sender, RoutedEventArgs e) => ViewModel.SetComparing(false);

    private void OnUndo(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.UndoCommand.Execute(null);
        args.Handled = true;
    }

    private void OnRedo(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.RedoCommand.Execute(null);
        args.Handled = true;
    }

    /// <summary>Out of the crop first, and then out of the editor, which asks if there are changes.</summary>
    private void OnEscape(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (ViewModel.IsCropMode) ViewModel.ToggleCropCommand.Execute(null);
        else ViewModel.CancelCommand.Execute(null);
        args.Handled = true;
    }

    private void OnSave(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ViewModel.SaveCommand.Execute(null);
        args.Handled = true;
    }
}
