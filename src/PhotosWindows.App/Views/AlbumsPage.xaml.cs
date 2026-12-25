using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;

namespace PhotosWindows.App.Views;

public sealed partial class AlbumsPage : Page
{
    public AlbumsPage()
    {
        ViewModel = App.Services.GetRequiredService<AlbumsViewModel>();
        InitializeComponent();
        ListFocus.Keep(Cards, this);
    }

    public AlbumsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.LoadAsync();

    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Leave();

    private async void OnItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AlbumCardViewModel card) await ViewModel.OpenAsync(card);
    }

    /// <summary>Accessible name/id on each card container (a StackPanel template has no automation peer of its own).</summary>
    private void OnCardContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not AlbumCardViewModel card) return;
        if (args.InRecycleQueue)
        {
            card.Cover.Hide();
            if (_named.Remove(args.ItemContainer, out var old)) card.PropertyChanged -= old;
            return;
        }

        var container = args.ItemContainer;
        RowMenu.MoveToContainer(container);
        void Name() => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(container, $"{card.Name}, {card.Subtitle}");
        Name();
        if (!_named.ContainsKey(container)) card.PropertyChanged += _named[container] = (_, _) => Name(); // how many photos a smart album has is known later
        card.Cover.Show();
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(args.ItemContainer, "AlbumCard_" + card.Name);
    }

    private readonly Dictionary<Microsoft.UI.Xaml.Controls.Primitives.SelectorItem, System.ComponentModel.PropertyChangedEventHandler> _named = [];

    private static AlbumCardViewModel? CardOf(object sender) => (sender as FrameworkElement)?.Tag as AlbumCardViewModel;

    private void OnRename(object sender, RoutedEventArgs e) => ViewModel.RenameCommand.Execute(CardOf(sender));

    private void OnEditRules(object sender, RoutedEventArgs e) => ViewModel.EditSmartCommand.Execute(CardOf(sender));

    private void OnMove(object sender, RoutedEventArgs e) => ViewModel.MoveCommand.Execute(CardOf(sender));

    private void OnDelete(object sender, RoutedEventArgs e) => ViewModel.DeleteCommand.Execute(CardOf(sender));
}
