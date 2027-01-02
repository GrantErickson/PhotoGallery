using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using PhotoGallery.Core.Data;

namespace PhotoGallery.App.Pages;

/// <summary>What a <see cref="GalleryPage"/> shows. Used for the timeline, search, on this day and albums.</summary>
/// <param name="Section">The menu item this view belongs to (highlighted after Back/Forward).</param>
/// <param name="Group">Month headers (date order), or <see cref="GroupMode.None"/> for the filter's own order.</param>
/// <param name="Search">Search results for these words: the page runs the search and offers exact words, sorting and grouping.</param>
/// <param name="Carry">A search's choices and filters carried over from the search before it.</param>
/// <param name="Reveal">The item to show in the middle of the view, selected, when the page is first shown (Show in timeline).</param>
public sealed record GalleryRequest(string Title, MediaFilter Filter, string? Subtitle = null, long? AlbumId = null, string? EmptyMessage = null,
    long? PersonId = null, string? Section = null, GroupMode Group = GroupMode.Month, string? Search = null, SearchCarry? Carry = null,
    long? Reveal = null);

/// <summary>How a search was being looked at (exact words, sort, grouping, filters), kept for the next search.</summary>
public sealed record SearchCarry(bool Exact, int Sort, int Group, Controls.GalleryView.ViewFilters Filters);

/// <summary>What a gallery looked like when it was left, restored when coming back to it.</summary>
internal sealed class GalleryNavState
{
    public long? AnchorId { get; set; }
    public IReadOnlyList<long> SelectedIds { get; set; } = [];
    public long? ReopenViewerOnBack { get; set; }
    public long? ReopenViewerOnForward { get; set; }
    /// <summary>A search's choices: exact words only, sort (0 best match, 1 newest, 2 oldest, 3 best looking), grouping (0 none … 3 year).</summary>
    public (bool Exact, int Sort, int Group)? SearchChoices { get; set; }
    public Controls.GalleryView.ViewFilters? Filters { get; set; }
}

public sealed partial class GalleryPage : Page
{
    public GalleryPage()
    {
        InitializeComponent();
    }

    // Keyed by the request object, which the Frame keeps in its back/forward stack entry.
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<GalleryRequest, GalleryNavState> States = new();
    private GalleryRequest? _request;

    protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
    {
        if (_request is null) return;
        var (reopenOnBack, reopenOnForward) = App.MainWindow.TakeViewerHistory(Gallery);
        States.AddOrUpdate(_request, new GalleryNavState
        {
            AnchorId = Gallery.FirstVisibleId,
            SelectedIds = Gallery.SelectedMediaIds,
            ReopenViewerOnBack = reopenOnBack,
            // A viewer backed out of stays forward-able only while we're moving back through history.
            ReopenViewerOnForward = e.NavigationMode == NavigationMode.Back ? reopenOnForward : null,
            SearchChoices = _request.Search is null ? null : (ExactToggle.IsChecked == true, SortBox.SelectedIndex, GroupBox.SelectedIndex),
            Filters = Gallery.Filters,
        });
    }

    /// <summary>The words this page shows results for, if it's a search.</summary>
    public string? SearchText => _request?.Search;

    /// <summary>This search's choices and filters, for the next search to start from.</summary>
    public SearchCarry? CurrentSearch => _request?.Search is null
        ? null
        : new SearchCarry(ExactToggle.IsChecked == true, SortBox.SelectedIndex, GroupBox.SelectedIndex, Gallery.Filters);

    private void OnClearSearch(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => App.MainWindow.ClearSearch();

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        var request = e.Parameter as GalleryRequest ?? new GalleryRequest("Photos", MediaFilter.Timeline, Section: "timeline");
        _request = request;
        GalleryNavState? restored = null;
        if (e.NavigationMode != NavigationMode.New && States.TryGetValue(request, out var state))
        {
            restored = state;
            if (state.Filters is { } filters) Gallery.ApplyFilters(filters);
            Gallery.RestoreOnNextLoad(state.AnchorId, state.SelectedIds, e.NavigationMode == NavigationMode.Back ? state.ReopenViewerOnBack : null);
            if (e.NavigationMode == NavigationMode.Forward && state.ReopenViewerOnForward is { } forwardId)
                App.MainWindow.RestoreForwardViewer(Gallery, forwardId);
        }
        else if (request.Reveal is { } reveal) Gallery.RevealOnNextLoad(reveal);
        TitleText.Text = request.Title;
        SubtitleText.Text = request.Subtitle ?? "";
        Gallery.AlbumId = request.AlbumId;
        Gallery.GroupMode = request.Group;
        Gallery.EmptyMessage = request.EmptyMessage ?? "Nothing here yet.";
        Gallery.OffersBestFirst = request.Search is null;
        Gallery.OffersMoments = request.Filter.MomentId is null;
        SearchBar.Visibility = request.Search is null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        if (request.Search is { } text)
        {
            _choosing = true;
            var (exact, sort, group) = restored?.SearchChoices ?? (request.Carry is { } carry ? (carry.Exact, carry.Sort, carry.Group) : (false, 0, 2));
            if (restored is null && request.Carry is { } carried) Gallery.ApplyFilters(carried.Filters);
            ExactToggle.IsChecked = exact;
            SortBox.SelectedIndex = sort;
            GroupBox.SelectedIndex = group;
            _choosing = false;
            _ = RunSearchAsync(text);
        }
        else Gallery.BaseFilter = request.Filter;
        _personId = request.PersonId;
        NameButton.Visibility = request.PersonId is null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        ShareButton.Visibility = request.AlbumId is null ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        if (request.AlbumId is not null)
        {
            App.Services.Publishing.StateChanged += OnPublishingChanged;
            App.Services.Publishing.AlbumsChangedInOneDrive += OnAlbumsChangedInOneDrive;
            _ = RefreshShareAsync();
        }
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        App.Services.Publishing.StateChanged -= OnPublishingChanged;
        App.Services.Publishing.AlbumsChangedInOneDrive -= OnAlbumsChangedInOneDrive;
        _shareTimer?.Stop();
    }

    /// <summary>
    /// This album changed in OneDrive (photos put in or taken out, renamed): shown as it is now. Deleted there: it's gone
    /// here too, so back to the albums (the status bar says why).
    /// </summary>
    private void OnAlbumsChangedInOneDrive(Core.Cloud.AlbumSyncResult result) => DispatcherQueue?.TryEnqueue(async () =>
    {
        if (_request?.AlbumId is not { } albumId) return;
        if (result.Deleted.Any(a => a.AlbumId == albumId))
        {
            App.MainWindow.Navigate(typeof(AlbumsPage), null);
            return;
        }
        if (!result.Changed.Contains(albumId)) return;
        var name = await Task.Run(() => App.Services.Collections.GetAlbums().FirstOrDefault(a => a.Id == albumId)?.Name);
        if (_request?.AlbumId != albumId) return;
        if (name is not null) TitleText.Text = name;
        await Gallery.ReloadAsync(keepPosition: true);
    });

    // ---------- Sharing an album ----------

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _shareTimer;

    private async void OnShareAlbum(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_request?.AlbumId is not { } albumId) return;
        ShareButton.IsEnabled = false;
        try
        {
            await AlbumSharing.ShareAsync(XamlRoot, albumId, TitleText.Text);
        }
        finally
        {
            ShareButton.IsEnabled = true;
            await RefreshShareAsync();
        }
    }

    private async void OnOpenInOneDrive(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_request?.AlbumId is not { } albumId) return;
        OpenInOneDriveLink.IsEnabled = false;
        try
        {
            await AlbumSharing.OpenInOneDriveAsync(XamlRoot, albumId, TitleText.Text);
        }
        finally
        {
            OpenInOneDriveLink.IsEnabled = true;
            await RefreshShareAsync();
        }
    }

    private void OnPublishingChanged() => DispatcherQueue?.TryEnqueue(() => _ = RefreshShareAsync());

    /// <summary>Shows where the album stands on its way to OneDrive, looking again every couple of seconds while it's on its way.</summary>
    private async Task RefreshShareAsync()
    {
        if (_request?.AlbumId is not { } albumId) return;
        AlbumShareStatus status;
        try
        {
            status = await Task.Run(() => AlbumSharing.StatusOf(albumId));
        }
        catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
        {
            PhotoGallery.Core.Log.Error("Reading an album's sharing failed", ex);
            return;
        }
        if (_request?.AlbumId != albumId) return;
        var inOneDrive = status.State == ShareState.InOneDrive;
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(ShareButton, inOneDrive
            ? "Open this album on OneDrive's website, in your browser, to choose who can see it"
            : "Put this album in OneDrive and open it there, to choose who can see it");
        OpenInOneDriveLink.Visibility = inOneDrive ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        var busy = status.State is ShareState.Going or ShareState.OtherCopy;
        SharePanel.Visibility = status.Text.Length > 0 ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        ShareRing.IsActive = busy;
        ShareRing.Visibility = busy ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
        ShareStateIcon.Visibility = busy ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
        ShareStateIcon.Glyph = inOneDrive ? "" : ""; // check mark, or warning
        ShareStateText.Text = status.Text;
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(ShareStateText, status.Detail ?? status.Text);

        if (status.IsOnItsWay)
        {
            // Someone's waiting for it: publishing starts now rather than a minute after the app opened.
            if (!App.Services.Publishing.IsStarted) App.Services.Publishing.PublishNow();
            if (_shareTimer is null)
            {
                _shareTimer = DispatcherQueue.CreateTimer();
                _shareTimer.Interval = TimeSpan.FromSeconds(2);
                _shareTimer.Tick += (_, _) => _ = RefreshShareAsync();
            }
            _shareTimer.Start();
        }
        else _shareTimer?.Stop();
    }

    // ---------- Search results ----------

    private bool _choosing;
    private (string Text, bool Exact, List<long> Ids, bool Pictures, Core.Search.SearchQuery? Query)? _found;
    private int _searchVersion;

    private void OnExactClick(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => SearchChoiceChanged();

    private void OnSearchChoiceChanged(object sender, SelectionChangedEventArgs e) => SearchChoiceChanged();

    private void SearchChoiceChanged()
    {
        if (_choosing || _request?.Search is not { } text) return;
        _ = RunSearchAsync(text, keepInView: true);
    }

    /// <summary>
    /// The people, places and dates the words name narrow it down (see <see cref="Services.SearchService"/>); then best
    /// matches (what's in the picture as well as the words) or exact words only, sorted by match, date or how good they
    /// look, and grouped by day, month or year when sorted by date.
    /// </summary>
    /// <param name="keepInView">The choices changed: keep the selected photo (or the one in view) in view.</param>
    private async Task RunSearchAsync(string text, bool keepInView = false)
    {
        var version = ++_searchVersion;
        var exact = ExactToggle.IsChecked == true;
        var order = SortBox.SelectedIndex switch { 1 => MediaOrder.Newest, 2 => MediaOrder.Oldest, 3 => MediaOrder.BestLooking, _ => MediaOrder.Listed };
        var byDate = order is MediaOrder.Newest or MediaOrder.Oldest;
        GroupBox.IsEnabled = byDate;
        if (_found is not { } found || found.Text != text || found.Exact != exact)
        {
            SearchBusy.IsActive = true;
            try
            {
                var results = await App.Services.Search.SearchAsync(text, exact);
                found = (text, exact, results.Ids, results.Pictures, results.Query);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or TimeoutException or
                                           System.ComponentModel.Win32Exception or Microsoft.Data.Sqlite.SqliteException)
            {
                PhotoGallery.Core.Log.Error($"Searching for \"{text}\" failed", ex);
                App.MainWindow.ShowStatus($"Couldn't match pictures ({ex.Message}); showing exact words.");
                found = (text, exact, await Task.Run(() => App.Services.Media.SearchWords(text)), false, null);
            }
            finally
            {
                if (version == _searchVersion) SearchBusy.IsActive = false;
            }
            if (version != _searchVersion) return;
            _found = found;
        }

        if (found.Query is { Narrows: true } query)
        {
            // "Photos of Megan in Germany, matching “wearing a coat”"
            var rest = query.Rest.Length == 0 ? ""
                : exact ? $", with the words “{query.Rest}”"
                : found.Pictures ? $", matching “{query.Rest}”"
                : $", with the words “{query.Rest}” (matching pictures starts once the AI model is ready; see Settings)";
            SubtitleText.Text = query.Summary + rest;
            var summary = char.ToLower(query.Summary[0], System.Globalization.CultureInfo.CurrentCulture) + query.Summary[1..];
            Gallery.EmptyMessage = query.Rest.Length == 0
                ? $"No {summary} here. Try fewer names, or loosen the filters."
                : exact
                    ? $"No {summary} with these words here. Turn off “Exact words” for photos that look like it, or loosen the filters."
                    : $"No {summary} like it here. Try fewer words, or loosen the filters.";
        }
        else
        {
            SubtitleText.Text = exact
                ? "Exact words in names, folders, tags, people, places, cameras, text in photos and what's said in videos"
                : found.Pictures
                    ? "Best matches: what's in the picture, and the words in names, tags, people, places and text"
                    : "Words in names, tags, people, places and text (matching pictures starts once the AI model is ready; see Settings)";
            Gallery.EmptyMessage = exact
                ? "No exact matches here. Turn off “Exact words” for photos that look like it, or loosen the filters."
                : "No matches here. Try loosening the filters.";
        }
        Gallery.GroupMode = !byDate ? GroupMode.None : GroupBox.SelectedIndex switch { 1 => GroupMode.Day, 2 => GroupMode.Month, 3 => GroupMode.Year, _ => GroupMode.None };
        Gallery.SetBaseFilter(new MediaFilter { Ids = found.Ids, Order = order, IncludeScreenshots = true }, keepInView);
    }

    private long? _personId;

    private async void OnNamePerson(object sender, Microsoft.UI.Xaml.RoutedEventArgs e)
    {
        if (_personId is not { } id || App.Services.People.Get(id) is not { } person) return;
        if (await PeoplePage.NameAsync(XamlRoot, person) is not { } updated) return;
        if (updated.Id == person.Id) TitleText.Text = updated.DisplayName;
        else
        {
            // Joined to someone: their photos now, in this page's place (Back goes to People, not to the emptied person).
            PeoplePage.Open(updated);
            App.MainWindow.ForgetPreviousPage();
        }
    }
}
