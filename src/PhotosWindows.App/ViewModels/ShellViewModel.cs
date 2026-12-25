using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Abstractions;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Search;
using PhotosWindows.Domain;

namespace PhotosWindows.App.ViewModels;

/// <summary>A suggestion as the search box shows it.</summary>
public sealed record SuggestionItem(SearchSuggestion Suggestion)
{
    public string Text => Suggestion.Text;
    public string Kind { get; } = Loc.Get("Suggestion_" + Suggestion.Kind);
    public string AccessibleName => Text + ", " + Kind;

    public string Glyph => Suggestion.Kind switch
    {
        SuggestionKind.Album => "\uE8B9",
        SuggestionKind.Keyword => "\uE8EC",
        SuggestionKind.Person => "\uE77B",
        SuggestionKind.Year => "\uE787",
        _ => "\uE722",
    };

    /// <summary>What the search box writes when the arrows go through the list.</summary>
    public override string ToString() => Text;
}

public sealed partial class ShellViewModel : ObservableObject
{
    private readonly LibraryManager _libraries;
    private readonly ISettingsStore _settings;
    private readonly NavigationService _navigation;
    private readonly DialogService _dialogs;
    private readonly ImportCoordinator _import;
    private readonly UiThread _ui;
    private readonly ILogger<ShellViewModel> _logger;

    private readonly PeopleCoordinator _people;
    private readonly PhotosWindows.Application.Devices.PhoneImportCoordinator _devices;

    private readonly SearchSuggestions _suggestions;
    private readonly FirstPhotos _firstPhotos;
    private Task? _opening;

    public ShellViewModel(LibraryManager libraries, ILibraryContext context, ISettingsStore settings, NavigationService navigation, DialogService dialogs,
        ImportCoordinator import, ActivityCenter activity, ThumbnailProgress thumbnails, UndoNotice undo, PeopleCoordinator people, FirstPhotos firstPhotos,
        PhotosWindows.Application.Devices.PhoneImportCoordinator devices, SearchSuggestions suggestions, UiThread ui, ILogger<ShellViewModel> logger)
    {
        _devices = devices;
        _firstPhotos = firstPhotos;
        _suggestions = suggestions;
        _people = people;
        _libraries = libraries;
        _settings = settings;
        _navigation = navigation;
        _dialogs = dialogs;
        _import = import;
        _ui = ui;
        _logger = logger;
        Activity = activity;
        Thumbnails = thumbnails;
        Undo = undo;
        context.LibraryChanged += (_, library) => _ui.Post(() =>
        {
            HasLibrary = library is not null;
            LibraryName = library?.Name ?? string.Empty;
            RefreshPeopleAsync().Forget();
        });
        people.People.Changed += (_, _) => _ui.Post(() => RefreshPeopleAsync().Forget());
        people.Models.Changed += (_, _) => _ui.Post(() => RefreshPeopleAsync().Forget());
    }

    public ActivityCenter Activity { get; }

    /// <summary>Background thumbnail pass shown at the bottom of the navigation pane.</summary>
    public ThumbnailProgress Thumbnails { get; }

    public UndoNotice Undo { get; }

    [ObservableProperty] public partial bool HasLibrary { get; set; }
    [ObservableProperty] public partial string LibraryName { get; set; } = string.Empty;

    /// <summary>The People section is listed only when it works (library open, People on, models installed).</summary>
    [ObservableProperty] public partial bool ShowPeople { get; set; }

    public async Task RefreshPeopleAsync()
    {
        try
        {
            ShowPeople = HasLibrary && await _people.IsAvailableAsync();
        }
        catch (InvalidOperationException)
        {
            ShowPeople = false; // library closed meanwhile
        }
    }

    /// <summary>
    /// Opens the last library and reads its photos while the window is made: one after the other, the start took as long as
    /// both. What goes wrong is told by <see cref="StartAsync"/>, when there is a window to tell it in.
    /// </summary>
    public void StartOpening()
    {
        if (_settings.Load().LastLibraryPath is not { Length: > 0 } last) return;
        _opening = Task.Run(async () =>
        {
            await _libraries.OpenAsync(last, CancellationToken.None);
            StartupClock.Mark("library");
            await _firstPhotos.ReadAsync();
            StartupClock.Mark("photos");
        });
    }

    /// <summary>Shows the last library if it is still available; otherwise the welcome page with an explanation.</summary>
    public async Task StartAsync()
    {
        if (_opening is null)
        {
            _navigation.ToWelcome();
            return;
        }

        try
        {
            await _opening;
            Task.Run(_devices.CleanStaging).Forget(); // what a crash while importing from a phone may have left
            _navigation.ToLibrary(LibraryNavigation.AllPhotos);
            _navigation.ClearHistory();
        }
        catch (Exception ex) when (ex is LibraryOpenException or IOException or UnauthorizedAccessException or System.Data.Common.DbException)
        {
            // Any of them used to leave an empty window without a word: only LibraryOpenException was expected here.
            _logger.LogWarning(ex, "Last library could not be opened");
            _navigation.ToWelcome();
            await _dialogs.ShowMessageAsync(Loc.Get("Library_Unavailable"), ErrorText.For(ex));
        }
    }

    /// <summary>Albums, keywords, people, years and cameras with what is being typed in the search box; null when more was typed meanwhile.</summary>
    public async Task<IReadOnlyList<SuggestionItem>?> SuggestAsync(string text)
    {
        var ct = _suggesting.Start();
        try
        {
            var found = await _suggestions.FindAsync(text, ShowPeople, ct);
            return ct.IsCancellationRequested ? null : found.Select(s => new SuggestionItem(s)).ToList();
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    public void Open(SearchSuggestion suggestion)
    {
        _suggesting.Cancel();
        if (!HasLibrary) return;
        _navigation.ToLibrary(suggestion.Kind switch
        {
            SuggestionKind.Album => new LibraryNavigation(LibraryScope.All, AlbumId: suggestion.Id),
            SuggestionKind.Person => new LibraryNavigation(LibraryScope.All, PersonId: suggestion.Id),
            SuggestionKind.Keyword => new LibraryNavigation(LibraryScope.All, Keyword: suggestion.Text),
            SuggestionKind.Camera => new LibraryNavigation(LibraryScope.All, Camera: suggestion.Text),
            _ => new LibraryNavigation(LibraryScope.All, SearchText: suggestion.Text),
        });
    }

    private readonly LatestLoad _suggesting = new();

    public void Search(string text)
    {
        _suggesting.Cancel();
        if (!HasLibrary || string.IsNullOrWhiteSpace(text)) return;
        _navigation.ToLibrary(new LibraryNavigation(LibraryScope.All, SearchText: text.Trim()));
    }

    [RelayCommand]
    private Task ImportFolderAsync() => HasLibrary ? _import.ImportFolderAsync() : Task.CompletedTask;

    [RelayCommand]
    private Task ImportFilesAsync() => HasLibrary ? _import.ImportFilesAsync() : Task.CompletedTask;

    public Task ImportDroppedAsync(IReadOnlyList<string> paths) => HasLibrary && paths.Count > 0 ? _import.ImportAsync(paths) : Task.CompletedTask;
}
