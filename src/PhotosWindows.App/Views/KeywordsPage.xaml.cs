using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Navigation;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;
using Windows.System;

namespace PhotosWindows.App.Views;

public sealed partial class KeywordsPage : Page
{
    public KeywordsPage()
    {
        ViewModel = App.Services.GetRequiredService<KeywordsViewModel>();
        InitializeComponent();
        ListFocus.Keep(List, this);
        // Screen readers read the row, not the class of what it shows.
        List.ContainerContentChanging += (_, e) =>
        {
            if (e.Item is KeywordRow row) AutomationProperties.SetName(e.ItemContainer, row.AccessibleName);
        };
    }

    public KeywordsViewModel ViewModel { get; }

    protected override async void OnNavigatedTo(NavigationEventArgs e) => await ViewModel.LoadAsync();

    protected override void OnNavigatedFrom(NavigationEventArgs e) => ViewModel.Leave();

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ViewModel.Selected = List.SelectedItems.OfType<KeywordRow>().ToList();

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is KeywordRow) Run(ViewModel.OpenCommand);
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        var command = e.Key switch
        {
            VirtualKey.Enter => ViewModel.OpenCommand,
            VirtualKey.F2 => ViewModel.RenameCommand,
            VirtualKey.Delete => ViewModel.DeleteCommand,
            _ => (System.Windows.Input.ICommand?)null,
        };
        if (command is null) return;
        e.Handled = true;
        Run(command);
    }

    private static void Run(System.Windows.Input.ICommand command)
    {
        if (command.CanExecute(null)) command.Execute(null);
    }
}
