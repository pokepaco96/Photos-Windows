using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.ViewModels;

namespace PhotosWindows.App.Views;

public sealed partial class DuplicatesPage : Page
{
    public DuplicatesPage()
    {
        ViewModel = App.Services.GetRequiredService<DuplicatesViewModel>();
        InitializeComponent();
    }

    public DuplicatesViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.LoadAsync();

    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Leave();

    private void OnCandidatePrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (sender.ItemsSourceView?.GetAt(args.Index) is not DuplicateCandidateViewModel candidate || args.Element is not FrameworkElement element) return;
        element.Tag = candidate; // the event of leaving the screen does not say which one it was
        candidate.Picture.Show();
    }

    private void OnCandidateClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if ((args.Element as FrameworkElement)?.Tag is DuplicateCandidateViewModel candidate) candidate.Picture.Hide();
    }

    private void OnKeep(object sender, RoutedEventArgs e) => ViewModel.KeepCommand.Execute((sender as FrameworkElement)?.Tag as DuplicateCandidateViewModel);

    private void OnDismiss(object sender, RoutedEventArgs e) => ViewModel.DismissCommand.Execute((sender as FrameworkElement)?.Tag as DuplicateGroupViewModel);
}
