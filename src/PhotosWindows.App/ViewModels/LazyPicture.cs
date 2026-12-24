using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using PhotosWindows.App.Services;

namespace PhotosWindows.App.ViewModels;

/// <summary>
/// The picture of a card, in memory only while the card is on screen: the list says so with <see cref="Show"/> and
/// <see cref="Hide"/>. Duplicates decoded the pictures of every group at once, whether visible or not: 30 visits with
/// 4,000 photos took 19 GB and 600 threads.
/// </summary>
public sealed partial class LazyPicture(Func<CancellationToken, Task<ImageSource?>> load) : ObservableObject
{
    private CancellationTokenSource? _loading;

    [ObservableProperty] public partial ImageSource? Source { get; set; }

    [ObservableProperty] public partial bool IsLoaded { get; set; }

    partial void OnSourceChanged(ImageSource? value) => IsLoaded = value is not null;

    public void Show()
    {
        if (Source is null && _loading is null) LoadAsync().Forget();
    }

    public void Hide()
    {
        _loading?.Cancel();
        _loading = null;
        Source = null;
    }

    private async Task LoadAsync()
    {
        var mine = _loading = new CancellationTokenSource();
        try
        {
            var source = await load(mine.Token);
            if (!mine.IsCancellationRequested) Source = source;
        }
        catch (OperationCanceledException)
        {
            // The card left the screen first.
        }
        finally
        {
            if (_loading == mine) _loading = null;
        }
    }
}
