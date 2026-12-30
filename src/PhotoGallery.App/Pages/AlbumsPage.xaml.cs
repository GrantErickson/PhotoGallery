using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using PhotoGallery.Core.Data;

namespace PhotoGallery.App.Pages;

public sealed class AlbumTile(AlbumRow row) : INotifyPropertyChanged
{
    private ImageSource? _cover;

    public AlbumRow Row { get; } = row;
    public string CountText => Row.Count == 1 ? "1 item" : $"{Row.Count:N0} items";

    public ImageSource? Cover
    {
        get => _cover;
        set
        {
            _cover = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NoCover));
        }
    }

    public Visibility NoCover => _cover is null ? Visibility.Visible : Visibility.Collapsed;

    private AlbumShareStatus? _share;

    /// <summary>Where the album stands on its way to OneDrive (none: not shared).</summary>
    public AlbumShareStatus? Share
    {
        get => _share;
        set
        {
            if (_share == value) return;
            _share = value;
            OnPropertyChanged(nameof(ShareText));
            OnPropertyChanged(nameof(ShareVisibility));
        }
    }

    public string ShareText => _share?.Text ?? "";
    public Visibility ShareVisibility => ShareText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed partial class AlbumsPage : Page
{
    public AlbumsPage()
    {
        InitializeComponent();
    }

    private List<AlbumTile> _tiles = [];
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _shareTimer;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        App.Services.Publishing.StateChanged += OnPublishingChanged;
        App.Services.Publishing.AlbumsChangedInOneDrive += OnAlbumsChangedInOneDrive;
        _ = LoadAsync();
        // Albums made in OneDrive come here: looked for now, not at the next round (publishing waits a minute after the app opens).
        App.Services.Publishing.PublishNow();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        App.Services.Publishing.StateChanged -= OnPublishingChanged;
        App.Services.Publishing.AlbumsChangedInOneDrive -= OnAlbumsChangedInOneDrive;
        _shareTimer?.Stop();
    }

    private void OnPublishingChanged() => DispatcherQueue?.TryEnqueue(() => _ = RefreshSharingAsync());

    private void OnAlbumsChangedInOneDrive(PhotoGallery.Core.Cloud.AlbumSyncResult result) => DispatcherQueue?.TryEnqueue(() => _ = LoadAsync());

    /// <summary>Says on each album where it stands in OneDrive, looking again every couple of seconds while one is on its way.</summary>
    private async Task RefreshSharingAsync()
    {
        var tiles = _tiles;
        Dictionary<long, AlbumShareStatus> statuses;
        try
        {
            statuses = await Task.Run(() => tiles.ToDictionary(t => t.Row.Id, t => AlbumSharing.StatusOf(t.Row.Id)));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            PhotoGallery.Core.Log.Error("Reading the albums' sharing failed", ex);
            return;
        }
        foreach (var tile in tiles) tile.Share = statuses[tile.Row.Id];
        if (statuses.Values.Any(s => s.IsOnItsWay))
        {
            // Someone's waiting for it: publishing starts now rather than a minute after the app opened.
            if (!App.Services.Publishing.IsStarted) App.Services.Publishing.PublishNow();
            if (_shareTimer is null)
            {
                _shareTimer = DispatcherQueue.CreateTimer();
                _shareTimer.Interval = TimeSpan.FromSeconds(2);
                _shareTimer.Tick += (_, _) => _ = RefreshSharingAsync();
            }
            _shareTimer.Start();
        }
        else _shareTimer?.Stop();
    }

    private async Task LoadAsync()
    {
        var rows = await Task.Run(App.Services.Collections.GetAlbums);
        var tiles = rows.Select(r => new AlbumTile(r)).ToList();
        _tiles = tiles;
        Albums.ItemsSource = tiles;
        EmptyText.Visibility = tiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        await RefreshSharingAsync();
        foreach (var tile in tiles)
        {
            if (tile.Row.CoverMediaId is not { } coverId) continue;
            var path = await Task.Run(async () =>
                App.Services.Media.GetPath(coverId) is { } source ? await App.Services.Thumbnails.GetOrCreateAsync(coverId, source) : null);
            if (path is not null) tile.Cover = new BitmapImage(new Uri(path)) { DecodePixelWidth = 400 };
        }
    }

    private async void OnNewAlbum(object sender, RoutedEventArgs e)
    {
        if (await Dialogs.PromptAsync(XamlRoot, "New album", "Album name", "", "Create") is { Length: > 0 } name)
        {
            App.Services.Collections.CreateAlbum(name);
            await LoadAsync();
        }
    }

    private void OnAlbumClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AlbumTile tile) Open(tile.Row);
    }

    public static void Open(AlbumRow album) =>
        App.MainWindow.Navigate(typeof(GalleryPage), new GalleryRequest(album.Name, new MediaFilter { AlbumId = album.Id, IncludeScreenshots = true },
            AlbumId: album.Id, EmptyMessage: "This album is empty. Select photos anywhere and choose “Add to album”.", Section: "albums"));

    private void OnAlbumRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not AlbumTile tile) return;
        var menu = new MenuFlyout();
        var rename = new MenuFlyoutItem { Text = "Rename", Icon = new SymbolIcon(Symbol.Rename) };
        rename.Click += async (_, _) =>
        {
            if (await Dialogs.PromptAsync(XamlRoot, "Rename album", "Album name", tile.Row.Name, "Rename") is { Length: > 0 } name)
            {
                App.Services.Collections.RenameAlbum(tile.Row.Id, name);
                await LoadAsync();
            }
        };
        var share = new MenuFlyoutItem { Text = "Share…", Icon = new SymbolIcon(Symbol.Share) };
        share.Click += async (_, _) =>
        {
            await AlbumSharing.ShareAsync(XamlRoot, tile.Row.Id, tile.Row.Name);
            await RefreshSharingAsync();
        };
        var delete = new MenuFlyoutItem { Text = "Delete album", Icon = new SymbolIcon(Symbol.Delete) };
        delete.Click += async (_, _) =>
        {
            var albumId = tile.Row.Id;
            var s = App.Services;
            var inOneDrive = await Task.Run(() => s.Published.GetPublishedAlbum(albumId) is not null && (s.Settings.PublishAlbums || s.Published.IsChosen(albumId)));
            if (await Dialogs.ConfirmAsync(XamlRoot, $"Delete “{tile.Row.Name}”?",
                    inOneDrive
                        ? "The photos stay in your library; only the album is removed, here and in OneDrive, so whoever you shared it with there no longer has it."
                        : "The photos stay in your library; only the album is removed.", "Delete"))
            {
                s.Collections.DeleteAlbum(albumId);
                s.Publishing.Nudge();
                await LoadAsync();
            }
        };
        menu.Items.Add(share);
        menu.Items.Add(rename);
        menu.Items.Add(delete);
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((UIElement)sender));
        e.Handled = true;
    }
}
