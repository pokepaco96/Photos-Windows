using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotosWindows.App.Services;
using PhotosWindows.Application.Common;
using PhotosWindows.Application.Library;
using PhotosWindows.Application.Organization;
using PhotosWindows.Domain;

namespace PhotosWindows.App.ViewModels;

public sealed record KeywordRow(Keyword Keyword)
{
    public string Name => Keyword.Name;
    public string CountText { get; } = Loc.Count("Keywords_Photos", Keyword.UsageCount);
    public string AccessibleName => Name + ", " + CountText;
}

/// <summary>Every keyword of the library: see its photos, rename it, merge several into one or delete them.</summary>
public sealed partial class KeywordsViewModel(OrganizationService organization, NavigationService navigation, DialogService dialogs) : ObservableObject
{
    private readonly LatestLoad _load = new();
    private IReadOnlyList<KeywordRow> _selected = [];

    public BulkObservableCollection<KeywordRow> Rows { get; } = [];

    [ObservableProperty] public partial bool IsEmpty { get; set; }

    /// <summary>What the user has selected, told by the page.</summary>
    public IReadOnlyList<KeywordRow> Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            OpenCommand.NotifyCanExecuteChanged();
            RenameCommand.NotifyCanExecuteChanged();
            MergeCommand.NotifyCanExecuteChanged();
            DeleteCommand.NotifyCanExecuteChanged();
        }
    }

    private bool HasOne => Selected.Count == 1;
    private bool HasSeveral => Selected.Count > 1;
    private bool HasAny => Selected.Count > 0;

    public async Task LoadAsync()
    {
        var ct = _load.Start();
        var found = await organization.GetKeywordsAsync(CancellationToken.None);
        if (ct.IsCancellationRequested) return;
        Rows.ReplaceAll(found.Select(k => new KeywordRow(k)).ToList());
        IsEmpty = Rows.Count == 0;
    }

    /// <summary>The page was left.</summary>
    public void Leave() => _load.Cancel();

    [RelayCommand(CanExecute = nameof(HasOne))]
    private void Open() => navigation.ToLibrary(new LibraryNavigation(LibraryScope.All, Keyword: Selected[0].Name));

    [RelayCommand(CanExecute = nameof(HasOne))]
    private async Task RenameAsync()
    {
        var row = Selected[0];
        var name = await dialogs.PromptAsync(Loc.Get("Keywords_RenameTitle"), Loc.Get("Keywords_NewName"), row.Name, Loc.Get("Common_Rename"));
        if (name is null || name == row.Name) return;
        var other = Rows.FirstOrDefault(r => r.Keyword.Id != row.Keyword.Id && string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));
        if (other is not null && !await dialogs.ConfirmAsync(Loc.Get("Keywords_MergeTitle"), Loc.Format("Keywords_Exists", other.Name, row.Name), Loc.Get("Keywords_Merge"))) return;
        await ApplyAsync(() => organization.RenameKeywordsAsync([row.Keyword.Id], name, CancellationToken.None));
    }

    [RelayCommand(CanExecute = nameof(HasSeveral))]
    private async Task MergeAsync()
    {
        var rows = Selected;
        var names = string.Join(", ", rows.Select(r => r.Name));
        var name = await dialogs.PromptAsync(Loc.Format("Keywords_MergeInto", names), Loc.Get("Keywords_NewName"), rows.MaxBy(r => r.Keyword.UsageCount)!.Name, Loc.Get("Keywords_Merge"));
        if (name is not null) await ApplyAsync(() => organization.RenameKeywordsAsync(rows.Select(r => r.Keyword.Id).ToList(), name, CancellationToken.None));
    }

    [RelayCommand(CanExecute = nameof(HasAny))]
    private async Task DeleteAsync()
    {
        var rows = Selected;
        if (!await dialogs.ConfirmAsync(Loc.Get("Common_Delete"), Loc.Format("Keywords_DeleteMessage", string.Join(", ", rows.Select(r => r.Name))), Loc.Get("Common_Delete"), destructive: true)) return;
        await ApplyAsync(() => organization.DeleteKeywordsAsync(rows.Select(r => r.Keyword.Id).ToList(), CancellationToken.None));
    }

    private async Task ApplyAsync(Func<Task> change)
    {
        await change();
        await LoadAsync();
    }
}
