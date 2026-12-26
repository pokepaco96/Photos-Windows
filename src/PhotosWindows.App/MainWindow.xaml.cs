using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using PhotosWindows.App.Services;
using PhotosWindows.App.ViewModels;
using PhotosWindows.App.Views;
using PhotosWindows.Application.Library;
using PhotosWindows.Domain;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace PhotosWindows.App;

public sealed partial class MainWindow : Window
{
    /// <summary>In a narrower window the pane shrinks to its icons, and opens over the page: it took the room of the photos.</summary>
    private const double RoomForPane = 1000;

    private readonly NavigationService _navigation;

    public MainWindow()
    {
        ViewModel = App.Services.GetRequiredService<ShellViewModel>();
        _navigation = App.Services.GetRequiredService<NavigationService>();
        InitializeComponent();
        StartupClock.Mark("xaml");
        // The view gives the pane its default width (320) until its first layout ends, and then lays out everything again.
        NavView.TemplateSettings.SetValue(NavigationViewTemplateSettings.OpenPaneLengthProperty, NavView.OpenPaneLength);
        RootGrid.SizeChanged += (_, e) => NavView.PaneDisplayMode = e.NewSize.Width < RoomForPane ? NavigationViewPaneDisplayMode.LeftCompact : NavigationViewPaneDisplayMode.Left;
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (Content is FrameworkElement root)
        {
            // The system draws the caption buttons with the OS theme; follow the app theme instead (UI run #10).
            root.ActualThemeChanged += (sender, _) => ApplyCaptionButtonColors(sender.ActualTheme);
            ApplyCaptionButtonColors(root.ActualTheme);
        }

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        var memory = App.Services.GetRequiredService<WindowMemory>();
        memory.Restore(AppWindow);
        if (Content is FrameworkElement content)
        {
            content.Loaded += (_, _) =>
            {
                WindowMemory.LimitSize(AppWindow);
                var scale = content.XamlRoot.RasterizationScale;
                content.XamlRoot.Changed += (root, _) =>
                {
                    if (root.RasterizationScale.Equals(scale)) return;
                    scale = root.RasterizationScale;
                    WindowMemory.LimitSize(AppWindow);
                };
            };
        }

        Closed += (_, _) =>
        {
            Program.Instance?.Closing();
            try
            {
                memory.Save();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                App.Services.GetRequiredService<ILogger<MainWindow>>().LogWarning(ex, "The place of the window could not be saved");
            }
        };
        _navigation.Attach(ContentFrame);
        _navigation.Navigated += (_, e) => SyncSelection(e.Page, e.Parameter);
        App.Services.GetRequiredService<Announcer>().Attach(NavView);
        ViewModel.Undo.PropertyChanged += (_, e) =>
        {
            // The part of the notice that had the keyboard focus goes away: back to where it was.
            if (e.PropertyName is nameof(UndoNotice.IsOpen) or nameof(UndoNotice.CanUndo) && _focusBeforeUndoBar is { } before)
            {
                _focusBeforeUndoBar = null;
                before.Focus(FocusState.Programmatic);
            }
        };
    }

    /// <summary>What had the focus before it entered the undo notice; null when it is not there.</summary>
    private Control? _focusBeforeUndoBar;

    private void OnUndoBarEntered(object sender, PointerRoutedEventArgs e) => ViewModel.Undo.IsHeld = true;

    private void OnUndoBarExited(object sender, PointerRoutedEventArgs e) => ViewModel.Undo.IsHeld = _focusBeforeUndoBar is not null;

    private void OnUndoBarGettingFocus(UIElement sender, GettingFocusEventArgs args)
    {
        if (IsInUndoBar(args.OldFocusedElement)) return;
        _focusBeforeUndoBar = args.OldFocusedElement as Control;
        ViewModel.Undo.IsHeld = true;
    }

    private void OnUndoBarLosingFocus(UIElement sender, LosingFocusEventArgs args)
    {
        if (IsInUndoBar(args.NewFocusedElement)) return;
        _focusBeforeUndoBar = null;
        ViewModel.Undo.IsHeld = false;
    }

    private bool IsInUndoBar(DependencyObject? element)
    {
        for (; element is not null; element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (element == UndoBar) return true;
        }

        return false;
    }

    private void OnUndoAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        // Text boxes undo what was typed, and the editor its own changes.
        if (!ViewModel.HasLibrary || ContentFrame.Content is EditorPage || App.Services.GetRequiredService<DialogService>().IsOpen
            || FocusManager.GetFocusedElement(Content.XamlRoot) is TextBox or RichEditBox or PasswordBox) return;
        args.Handled = true;
        ViewModel.Undo.UndoCommand.Execute(null);
    }

    public ShellViewModel ViewModel { get; }

    private void ApplyCaptionButtonColors(ElementTheme theme)
    {
        var bar = AppWindow.TitleBar;
        var dark = theme == ElementTheme.Dark;
        byte fg = dark ? (byte)255 : (byte)0;
        bar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        bar.ButtonForegroundColor = Windows.UI.Color.FromArgb(255, fg, fg, fg);
        bar.ButtonHoverForegroundColor = Windows.UI.Color.FromArgb(255, fg, fg, fg);
        bar.ButtonPressedForegroundColor = Windows.UI.Color.FromArgb(255, fg, fg, fg);
        bar.ButtonInactiveForegroundColor = dark ? Windows.UI.Color.FromArgb(255, 0x9A, 0x9A, 0x9A) : Windows.UI.Color.FromArgb(255, 0x6E, 0x6E, 0x6E);
        bar.ButtonHoverBackgroundColor = Windows.UI.Color.FromArgb(0x18, fg, fg, fg);
        bar.ButtonPressedBackgroundColor = Windows.UI.Color.FromArgb(0x10, fg, fg, fg);
    }

    /// <summary>The app was started again: show this window instead of a second one.</summary>
    public void BringToFront()
    {
        if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter) presenter.Restore();
        AppWindow.Show();
        Activate();
        _ = NativeMethods.SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
    }

    public async Task InitializeAsync()
    {
        App.Services.GetRequiredService<ThemeService>().Apply();
        await ViewModel.StartAsync();
    }

    private void OnItemInvoked(NavigationView sender, NavigationViewItemInvokedEventArgs args)
    {
        if (args.IsSettingsInvoked)
        {
            _navigation.ToSettings();
            return;
        }

        switch ((args.InvokedItemContainer as NavigationViewItem)?.Tag as string)
        {
            case "Albums": _navigation.ToAlbums(); break;
            case "Keywords": _navigation.ToKeywords(); break;
            case "People": _navigation.ToPeople(); break;
            case "Places": _navigation.ToPlaces(); break;
            case "Memories": _navigation.ToMemories(); break;
            case "Devices": _navigation.ToDevices(); break;
            case "Backup": _navigation.ToBackup(); break;
            case "Duplicates": _navigation.ToDuplicates(); break;
            case "Imports": _navigation.ToImports(); break;
            case "Import": ShowImportMenu(args.InvokedItemContainer); break;
            case string tag when Enum.TryParse<LibraryScope>(tag, out var scope): _navigation.ToLibrary(new LibraryNavigation(scope)); break;
        }
    }

    /// <summary>One for all the times: a menu opens in a small window of its own, and each new one left some handles behind.</summary>
    private MenuFlyout? _importMenu;

    private void ShowImportMenu(FrameworkElement anchor)
    {
        if (_importMenu is null)
        {
            _importMenu = new MenuFlyout();
            Add("Import_FromFolder", "\uE8B7", ViewModel.ImportFolderCommand);
            Add("Import_FromFiles", "\uE8E5", ViewModel.ImportFilesCommand);
        }

        _importMenu.ShowAt(anchor);

        void Add(string text, string glyph, System.Windows.Input.ICommand command)
        {
            var item = new MenuFlyoutItem { Text = Loc.Get(text), Icon = new FontIcon { Glyph = glyph }, Command = command };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(item, text);
            _importMenu.Items.Add(item);
        }
    }

    private void SyncSelection(Type page, object? parameter)
    {
        // Keep the sidebar highlight in sync when navigating back or from inside pages.
        string? tag = page == typeof(SettingsPage) ? null
            : page == typeof(AlbumsPage) ? "Albums"
            : page == typeof(KeywordsPage) ? "Keywords"
            : page == typeof(PeoplePage) ? "People"
            : page == typeof(PlacesPage) ? "Places"
            : page == typeof(MemoriesPage) || page == typeof(SlideshowPage) ? "Memories"
            : page == typeof(DevicesPage) ? "Devices"
            : page == typeof(BackupPage) ? "Backup"
            : page == typeof(DuplicatesPage) ? "Duplicates"
            : page == typeof(ImportsPage) ? "Imports"
            // Use the navigation parameter: the page's own state is not set yet when Navigated fires.
            : page == typeof(LibraryPage) ? (parameter as LibraryNavigation ?? LibraryNavigation.AllPhotos) switch
            {
                { SearchText: not null } => null, // search results: no sidebar section
                { Ids: not null } => "Memories", // a memory opened as a grid
                { Keyword: not null } => "Keywords",
                { Camera: not null } => null,
                { PersonId: not null } => "People",
                { AlbumId: not null } => "Albums",
                var t => t.Scope.ToString(),
            }
            : null;
        if (tag is null && page != typeof(LibraryPage) && page != typeof(SettingsPage)) return; // the viewer and the editor belong to the section they were opened from
        // The box says what is being looked for: it kept the last search in every other section.
        var search = page == typeof(LibraryPage) ? (parameter as LibraryNavigation)?.SearchText : null;
        if (SearchBox.Text != (search ?? string.Empty)) SearchBox.Text = search ?? string.Empty;
        if (page == typeof(SettingsPage))
        {
            NavView.SelectedItem = NavView.SettingsItem;
            return;
        }

        NavView.SelectedItem = NavView.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => i.Tag as string == tag);
    }

    private void OnBackRequested(NavigationView sender, NavigationViewBackRequestedEventArgs args) => _navigation.GoBack();

    private async void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        // Not when the arrows write one of the suggestions in the box: that would change the list being gone through.
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput && await ViewModel.SuggestAsync(sender.Text) is { } found) sender.ItemsSource = found;
    }

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is SuggestionItem chosen) ViewModel.Open(chosen.Suggestion);
        else ViewModel.Search(args.QueryText);
        sender.ItemsSource = null;
        if (NavView.PaneDisplayMode == NavigationViewPaneDisplayMode.LeftCompact) NavView.IsPaneOpen = false;
    }

    private void OnSearchAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        NavView.IsPaneOpen = true; // closed, it has no box
        SearchBox.Focus(FocusState.Keyboard);
    }

    private void OnImportAccelerator(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        ViewModel.ImportFolderCommand.Execute(null);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (ViewModel.HasLibrary && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = Loc.Get("Import_DropCaption");
        }
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.DataView.Contains(StandardDataFormats.StorageItems)) return;
        var deferral = e.GetDeferral();
        IReadOnlyList<IStorageItem> items;
        try
        {
            items = await e.DataView.GetStorageItemsAsync();
        }
        finally
        {
            deferral.Complete();
        }

        await ViewModel.ImportDroppedAsync(items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList());
    }
}
