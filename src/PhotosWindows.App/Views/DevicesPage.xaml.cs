using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;
using PhotosWindows.Domain;

namespace PhotosWindows.App.Views;

/// <summary>Devices: browse and preview what a connected phone or camera exposes, and import a selection.</summary>
public sealed partial class DevicesPage : Page
{
    public DevicesPage()
    {
        ViewModel = App.Services.GetRequiredService<DevicesViewModel>();
        InitializeComponent();
        _marquee = new MarqueeSelector(ItemsGrid, SelectionBox, () => [ViewModel.Items.Count]);
        ViewModel.Items.CollectionChanged += (_, _) => _marquee.Stop();
        // Only once the drag ends: one selected photo opens the preview pane, which would resize the grid under the pointer.
        _marquee.SelectionUpdated += (_, _) => PublishSelection();
    }

    private readonly MarqueeSelector _marquee;
    private readonly Announcer _announcer = App.Services.GetRequiredService<Announcer>();

    public DevicesViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.RefreshAsync();

    protected override async void OnNavigatedFrom(NavigationEventArgs e) => await ViewModel.LeaveAsync();

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not DeviceItemViewModel item) return;
        AutomationProperties.SetName(args.ItemContainer, item.AutomationName);
        AutomationProperties.SetAutomationId(args.ItemContainer, "DeviceTile_" + item.Item.FolderId + "/" + item.Name);
        if (args.InRecycleQueue) item.Hide();
        else ViewModel.LoadThumbnailAsync(item).Forget();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => PublishSelection();

    private void PublishSelection()
    {
        var ranges = MarqueeSelector.Ranges(ItemsGrid);
        _announcer.SaySelection(IndexRanges.Count(ranges));
        if (_marquee.IsActive) ViewModel.ShowCount(IndexRanges.Count(ranges));
        else ViewModel.UpdateSelection(ranges.SelectMany(r => Enumerable.Range(r.First, r.Length)).Select(i => ViewModel.Items[i]).ToList());
    }
}
