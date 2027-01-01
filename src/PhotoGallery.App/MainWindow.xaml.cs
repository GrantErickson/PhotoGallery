using System.Globalization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoGallery.App.Pages;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Imaging;
using PhotoGallery.Core.Indexing;

namespace PhotoGallery.App;

public sealed partial class MainWindow : Window
{
    private Action<int, bool>? _viewerClosed;
    private Controls.GalleryView? _viewerOwner;
    private DispatcherTimer? _statusTimer;

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true; // the search box lives in the title bar
        AppTitleBar.LayoutUpdated += (_, _) => UpdateDragRegions(); // in place of SetTitleBar: see there
        Closed += (_, _) => _closed = true;
        SearchBox.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnSearchBoxPointerPressed), handledEventsToo: true);
        // Beside the installed one in the taskbar; a copy with its own data folder (AppPaths.DataOverride) says which.
        var data = Core.AppPaths.DataOverride is { } folder ? Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) : null;
        if (App.IsDevBuild || data is not null)
            Title = AppTitleBar.Title = $"Photo Gallery ({string.Join(", ", new[] { App.IsDevBuild ? "dev" : null, data }.OfType<string>())})";
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "PhotoGallery.ico")); // taskbar and Alt+Tab
        ApplyTheme(App.Services.Settings.Theme);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1500, 950));
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.Maximize();

        Viewer.Closed += OnViewerClosed;
        RecycleBin.Owner = Handle; // Windows' "delete permanently?" warning belongs to this window
        // Mouse back/forward buttons anywhere in the window (handledEventsToo: grids and viewers handle presses).
        Root.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(OnRootPointerPressed), handledEventsToo: true);
        AppWindow.Closing += OnClosing;
        var indexing = App.Services.Indexing;
        indexing.ProgressChanged += p => DispatcherQueue?.TryEnqueue(() => OnIndexProgress(p));
        indexing.StatusChanged += s => DispatcherQueue?.TryEnqueue(() => ShowStatus(s ?? "", sticky: true));
        App.Services.CloudSync.StatusChanged += s => DispatcherQueue?.TryEnqueue(() => ShowStatus(s, sticky: true));
        App.Services.Compression.StateChanged += () => DispatcherQueue?.TryEnqueue(ShowCompression);
        App.Services.Compression.Finished += run => DispatcherQueue?.TryEnqueue(() => ShowStatus(CompressionSummary(run), sticky: true));

        // A computer that only looks at another's library opens straight to it.
        if (App.Services.Settings is { RemoteOpenAtStart: true, RemoteComputer: not null }) Nav.SelectedItem = RemoteNavItem;
        else ContentFrame.Navigate(typeof(GalleryPage), TimelineRequest());
    }

    /// <summary>The menu pane (folded away while another computer's photos, with their own menu, show).</summary>
    public bool IsPaneOpen
    {
        get => Nav.IsPaneOpen;
        set => Nav.IsPaneOpen = value;
    }

    // ---------- History (back / forward) ----------
    //
    // Page history is the Frame's back and forward stacks. The viewer and editor are overlays on the current page:
    // Back closes the top overlay first (editor, then viewer), then goes to the previous page. A viewer closed with
    // Back can be re-opened with Forward; any new navigation drops that, like a browser.

    private (Controls.GalleryView Owner, long ItemId)? _forwardViewer;
    private (Controls.GalleryView Owner, long ItemId)? _viewerHandoff;

    /// <summary>
    /// Viewers left for another page from a page that's kept between visits (Folders, Map, On this day), re-opened when
    /// Back returns there. Gallery pages keep theirs in their own history state instead (<see cref="TakeViewerHistory"/>).
    /// </summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Controls.GalleryView, object> _reopenOnBack = new();

    public async void GoBack()
    {
        if (VideoEditor.Visibility == Visibility.Visible)
        {
            await VideoEditor.RequestCloseAsync();
        }
        else if (Editor.Visibility == Visibility.Visible)
        {
            await Editor.RequestCloseAsync();
        }
        else if (Viewer.Visibility == Visibility.Visible)
        {
            Viewer.Close(); // OnViewerClosed records it as "forward"
        }
        else if (ContentFrame.Content is RemotePage { CanGoBack: true } remote)
        {
            remote.GoBack(); // within the other computer's page first
        }
        else if (ContentFrame.CanGoBack)
        {
            ContentFrame.GoBack();
        }
        UpdateBackButton();
    }

    public void GoForward()
    {
        if (IsEditorOpen) return;
        if (Viewer.Visibility != Visibility.Visible && _forwardViewer is { } forward && IsOnCurrentPage(forward.Owner))
        {
            _forwardViewer = null;
            forward.Owner.OpenItem(forward.ItemId);
        }
        else if (ContentFrame.CanGoForward)
        {
            if (Viewer.Visibility == Visibility.Visible) Viewer.Close();
            _forwardViewer = null;
            ContentFrame.GoForward();
        }
        UpdateBackButton();
    }

    public bool CanGoBack => IsEditorOpen || Viewer.Visibility == Visibility.Visible || ContentFrame.CanGoBack
                             || ContentFrame.Content is RemotePage { CanGoBack: true };

    private void UpdateBackButton() => AppTitleBar.IsBackButtonEnabled = CanGoBack;

    // ---------- Title bar ----------

    private Windows.Graphics.RectInt32[] _dragRects = [];
    private List<FrameworkElement>? _titleBarButtons;
    private bool _closed;

    /// <summary>
    /// Makes the title bar's empty parts, and only those, drag the window (and maximize it on a double-click).
    /// Window.SetTitleBar makes all of it a caption, with holes the TitleBar control punches for its buttons and the
    /// search box. But Windows still took a double-click in a hole for one on the caption, so double-clicking a word in
    /// the search box restored or maximized the window. The holes also lagged when the box moved while the bar kept its
    /// size (a narrower window drops the title, and the box moves left). So the caption is the strips between them.
    /// </summary>
    private void UpdateDragRegions()
    {
        // Closed: a last layout pass comes after the window, and its title bar, have gone.
        if (_closed || AppTitleBar.XamlRoot is not { } root || AppWindow is not { } window) return;
        var rects = new List<Windows.Graphics.RectInt32>();
        if (AppTitleBar.Visibility == Visibility.Visible && AppTitleBar.ActualWidth > 0)
        {
            var buttons = _titleBarButtons ??= TitleBarButtons(AppTitleBar);
            var scale = root.RasterizationScale;
            var bar = BoundsInWindow(AppTitleBar);
            var x = bar.X;
            foreach (var hole in (buttons ?? []).Append(SearchBox)
                         .Where(e => e.Visibility == Visibility.Visible && e.ActualWidth > 0)
                         .Select(BoundsInWindow).OrderBy(r => r.X))
            {
                if (hole.X > x) rects.Add(Strip(x, hole.X));
                x = Math.Max(x, hole.X + hole.Width);
            }
            if (bar.X + bar.Width > x) rects.Add(Strip(x, bar.X + bar.Width));

            Windows.Graphics.RectInt32 Strip(double left, double right) => new(
                (int)Math.Round(left * scale), (int)Math.Round(bar.Y * scale),
                (int)Math.Round((right - left) * scale), (int)Math.Round(bar.Height * scale));
        }
        if (rects.SequenceEqual(_dragRects)) return; // layout runs often; most passes move nothing here
        _dragRects = [.. rects];
        Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(window.Id)
            .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, _dragRects);

        static Windows.Foundation.Rect BoundsInWindow(FrameworkElement e) =>
            e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));
    }

    /// <summary>The title bar's own buttons (back, menu), once its template has made them.</summary>
    private static List<FrameworkElement>? TitleBarButtons(DependencyObject parent)
    {
        var found = new List<FrameworkElement>();
        void Walk(DependencyObject element)
        {
            for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            {
                var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i);
                if (child is Microsoft.UI.Xaml.Controls.Primitives.ButtonBase button) found.Add(button);
                else if (child is not AutoSuggestBox) Walk(child); // the search box is a hole of its own
            }
        }
        Walk(parent);
        return found.Count > 0 ? found : null;
    }

    private (ulong Time, Windows.Foundation.Point At, int Count) _searchClicks;

    /// <summary>A double-click in the search box selects a word (the text box does that); a third click, all of it.</summary>
    private void OnSearchBoxPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(SearchBox);
        if (point.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse || !point.Properties.IsLeftButtonPressed) return;
        var last = _searchClicks;
        var again = point.Timestamp - last.Time <= GetDoubleClickTime() * 1000UL &&
                    Math.Abs(point.Position.X - last.At.X) <= 4 && Math.Abs(point.Position.Y - last.At.Y) <= 4;
        _searchClicks = (point.Timestamp, point.Position, again ? last.Count + 1 : 1);
        if (_searchClicks.Count == 3 && FindChild<TextBox>(SearchBox) is { } text) text.SelectAll();
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(parent, i);
            if ((child as T ?? FindChild<T>(child)) is { } found) return found;
        }
        return null;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetDoubleClickTime();

    public void RefreshBackButton() => UpdateBackButton();

    private bool IsOnCurrentPage(FrameworkElement element)
    {
        for (DependencyObject? node = element; node is not null; node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node))
            if (ReferenceEquals(node, ContentFrame.Content)) return true;
        return false;
    }

    /// <summary>Closes the viewer and navigates, so that Back returns to the viewer on the same photo.</summary>
    public void NavigateFromViewer(Action navigate)
    {
        if (_viewerOwner is { } owner && Viewer.CurrentId is { } id)
        {
            _viewerHandoff = (owner, id);
            _reopenOnBack.AddOrUpdate(owner, id);
        }
        Viewer.Close();
        _forwardViewer = null;
        navigate();
    }

    /// <summary>Called by a gallery page as it's left: the viewer to re-open on return, and one Forward could re-open.</summary>
    public (long? ReopenOnBack, long? ReopenOnForward) TakeViewerHistory(Controls.GalleryView gallery)
    {
        long? reopen = _viewerHandoff is { } h && ReferenceEquals(h.Owner, gallery) ? h.ItemId : null;
        long? forward = _forwardViewer is { } f && ReferenceEquals(f.Owner, gallery) ? f.ItemId : null;
        _viewerHandoff = null;
        _reopenOnBack.Remove(gallery);
        _forwardViewer = null;
        return (reopen, forward);
    }

    /// <summary>A page returned to with Forward restores the viewer it had backed out of.</summary>
    public void RestoreForwardViewer(Controls.GalleryView gallery, long itemId) => _forwardViewer = (gallery, itemId);

    private void OnRootPointerPressed(object sender, Microsoft.UI.Xaml.Input.PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(Root).Properties;
        if (props.IsXButton1Pressed)
        {
            GoBack();
            e.Handled = true;
        }
        else if (props.IsXButton2Pressed)
        {
            GoForward();
            e.Handled = true;
        }
    }

    private void OnRootPreviewKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        var alt = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case Windows.System.VirtualKey.GoBack:
            case Windows.System.VirtualKey.Left when alt:
                GoBack();
                break;
            case Windows.System.VirtualKey.GoForward:
            case Windows.System.VirtualKey.Right when alt:
                GoForward();
                break;
            case Windows.System.VirtualKey.E when Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
                .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down) && !IsEditorOpen:
                SearchBox.Focus(FocusState.Keyboard);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    /// <summary>Dark, Light or System: the window (and the title bar's buttons) switch at once.</summary>
    public void ApplyTheme(string theme)
    {
        Root.RequestedTheme = theme switch { "Light" => ElementTheme.Light, "System" => ElementTheme.Default, _ => ElementTheme.Dark };
        AppWindow.TitleBar.PreferredTheme = theme switch
        {
            "Light" => Microsoft.UI.Windowing.TitleBarTheme.Light,
            "System" => Microsoft.UI.Windowing.TitleBarTheme.UseDefaultAppMode,
            _ => Microsoft.UI.Windowing.TitleBarTheme.Dark,
        };
    }

    /// <summary>Whether the window is showing dark right now (System follows Windows).</summary>
    public bool IsDark => Root.ActualTheme == ElementTheme.Dark;

    private void OnTitleBarBackRequested(TitleBar sender, object args) => GoBack();

    private void OnTitleBarPaneToggleRequested(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    private void OnFrameNavigating(object sender, Microsoft.UI.Xaml.Navigation.NavigatingCancelEventArgs e)
    {
        // Leaving the page closes any overlay (pages save their viewer history in OnNavigatingFrom first).
        if (VideoEditor.Visibility == Visibility.Visible) VideoEditor.CloseWithoutSaving();
        if (Editor.Visibility == Visibility.Visible) Editor.CloseWithoutSaving();
        if (Viewer.Visibility == Visibility.Visible)
        {
            var forward = _forwardViewer;
            Viewer.Close();
            _forwardViewer = forward;
        }
    }

    private void OnFrameNavigated(object sender, Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
    {
        if (e.NavigationMode == Microsoft.UI.Xaml.Navigation.NavigationMode.New) _forwardViewer = null;
        // Back to a kept page: its viewer opens again. Arriving any other way, it starts afresh.
        foreach (var (gallery, id) in _reopenOnBack.ToList())
        {
            if (!IsOnCurrentPage(gallery)) continue;
            _reopenOnBack.Remove(gallery);
            if (e.NavigationMode != Microsoft.UI.Xaml.Navigation.NavigationMode.Back) continue;
            if (gallery.IsLoaded) gallery.OpenItem((long)id);
            else gallery.ReopenViewerOnLoad = (long)id;
        }
        SyncNavSelection(e.SourcePageType, e.Parameter);
        // The box shows the search on screen, and nothing elsewhere.
        _settingSearchText = true;
        SearchBox.Text = (e.Parameter as GalleryRequest)?.Search ?? "";
        _settingSearchText = false;
        SearchBox.ItemsSource = null; // no leftover suggestions over the new page
        SearchBox.IsSuggestionListOpen = false;
        UpdateBackButton();
    }

    private bool _syncingNav;

    /// <summary>Highlights the menu item for the page shown (after Back/Forward or links), without navigating again.</summary>
    private void SyncNavSelection(Type page, object? parameter)
    {
        var tag = page == typeof(GalleryPage) ? (parameter as GalleryRequest)?.Section
            : page == typeof(OnThisDayPage) ? "onthisday"
            : page == typeof(PeoplePage) || page == typeof(WhoPage) ? "people"
            : page == typeof(TagsPage) ? "tags"
            : page == typeof(FoldersPage) ? "folders"
            : page == typeof(MapPage) ? "map"
            : page == typeof(AlbumsPage) ? "albums"
            : page == typeof(DuplicatesPage) ? "duplicates"
            : page == typeof(SettingsPage) ? "settings"
            : page == typeof(RemotePage) ? "remote"
            : null;
        object? item = tag == "settings"
            ? Nav.SettingsItem
            : Nav.MenuItems.Concat(Nav.FooterMenuItems).OfType<NavigationViewItem>().FirstOrDefault(i => (i.Tag as string) == tag);
        if (ReferenceEquals(Nav.SelectedItem, item)) return;
        _syncingNav = true;
        try
        {
            Nav.SelectedItem = item;
        }
        finally
        {
            _syncingNav = false;
        }
    }

    private bool _closeConfirmed;

    /// <summary>Photos with edits kept only in the gallery aren't lost on exit, but the user should know no file has them.</summary>
    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed) return;
        var pending = App.Services.Media.CountEdited();
        if (pending == 0) return;
        args.Cancel = true;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = pending == 1 ? "1 photo has unsaved edits" : $"{pending:N0} photos have unsaved edits",
            Content = "These edits are kept in the gallery (and shown here next time), but they haven't been written to any file. " +
                      "Open each one and choose Save as copy or Overwrite original to make them part of the photo.",
            PrimaryButtonText = "Show them",
            SecondaryButtonText = "Exit anyway",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        switch (await dialog.ShowAsync())
        {
            case ContentDialogResult.Primary:
                ContentFrame.Navigate(typeof(GalleryPage), new GalleryRequest("Unsaved edits", new MediaFilter { EditedOnly = true, IncludeScreenshots = true },
                    "Edits kept only in the gallery", EmptyMessage: "No photos with unsaved edits."));
                break;
            case ContentDialogResult.Secondary:
                _closeConfirmed = true;
                Close();
                break;
        }
    }

    /// <summary>To start again (<see cref="App.Restart"/>): edits kept only in the gallery are still here when it's back.</summary>
    public void CloseWithoutAsking()
    {
        _closeConfirmed = true;
        Close();
    }

    /// <summary>A newer Photo Gallery is on this computer (<paramref name="build"/>), or no longer (null).</summary>
    public void ShowUpdate(string? build)
    {
        UpdatePanel.Visibility = build is null ? Visibility.Collapsed : Visibility.Visible;
        ToolTipService.SetToolTip(UpdatePanel, build is null ? null
            : $"Photo Gallery {build} came through OneDrive. Restart now starts it; otherwise it starts the next time you open Photo Gallery.");
    }

    private void OnRestartToUpdate(object sender, RoutedEventArgs e)
    {
        UpdateRestartButton.IsEnabled = false;
        App.Restart();
    }

    public IntPtr Handle => WinRT.Interop.WindowNative.GetWindowHandle(this);

    /// <summary>A new computer's first start: join the library shared in OneDrive instead of starting one here? Joining shows Settings.</summary>
    public async Task<bool> AskToJoinAsync(Services.SharingService.JoinOffer offer)
    {
        if (!Root.IsLoaded)
        {
            var loaded = new TaskCompletionSource();
            Root.Loaded += (_, _) => loaded.TrySetResult();
            if (!Root.IsLoaded) await loaded.Task;
        }
        var dialog = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = $"Join the library shared from {offer.From}?",
            Content = new ScrollViewer
            {
                Content = new TextBlock
                {
                    Text = $"Photo Gallery on {offer.From} keeps its library with the photos, in {offer.Folder}.\n\n" +
                           Services.SharingService.JoinExplanation,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                },
            },
            PrimaryButtonText = "Join",
            CloseButtonText = "Keep this computer's own library",
            DefaultButton = ContentDialogButton.Primary,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return false;
        Nav.SelectedItem = Nav.SettingsItem; // where the join says how far it is
        return true;
    }

    private static GalleryRequest TimelineRequest() => new("Photos", MediaFilter.Timeline, EmptyMessage:
        "No photos yet. The library is indexed in the background — add folders in Settings if this stays empty.", Section: "timeline");

    // ---------- Navigation ----------

    private void OnNavSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingNav) return;
        if (args.IsSettingsSelected)
        {
            ContentFrame.Navigate(typeof(SettingsPage));
            return;
        }
        var today = DateTime.Today;
        switch ((args.SelectedItem as NavigationViewItem)?.Tag as string)
        {
            case "timeline":
                ContentFrame.Navigate(typeof(GalleryPage), TimelineRequest());
                break;
            case "onthisday":
                ContentFrame.Navigate(typeof(OnThisDayPage));
                break;
            case "favorites":
                ContentFrame.Navigate(typeof(GalleryPage), new GalleryRequest("Favorites", new MediaFilter { MinRating = 4, IncludeScreenshots = true },
                    "Rated 4 stars or more", EmptyMessage: "Rate photos with the stars in the viewer (or keys 1–5) and your 4 and 5 star photos show up here.",
                    Section: "favorites"));
                break;
            case "live":
                ContentFrame.Navigate(typeof(GalleryPage), new GalleryRequest("Live Photos", new MediaFilter { MotionOnly = true },
                    "iPhone Live Photos and Android motion photos", Section: "live"));
                break;
            case "folders":
                ContentFrame.Navigate(typeof(FoldersPage));
                break;
            case "people":
                ContentFrame.Navigate(typeof(PeoplePage));
                break;
            case "tags":
                ContentFrame.Navigate(typeof(TagsPage));
                break;
            case "map":
                ContentFrame.Navigate(typeof(MapPage));
                break;
            case "duplicates":
                ContentFrame.Navigate(typeof(DuplicatesPage));
                break;
            case "blurry":
                ContentFrame.Navigate(typeof(GalleryPage), BlurryRequest());
                break;
            case "albums":
                ContentFrame.Navigate(typeof(AlbumsPage));
                break;
            case "remote":
                ContentFrame.Navigate(typeof(RemotePage));
                break;
        }
    }

    public void Navigate(Type page, object? parameter) => ContentFrame.Navigate(page, parameter);

    /// <summary>Blurry photos, blurriest first (the Live switch narrows it to photos with a video to pick a frame from).</summary>
    private static GalleryRequest BlurryRequest()
    {
        var (done, total, _) = App.Services.Media.GetSharpnessProgress();
        var subtitle = "Blurriest first · turn on Live for photos whose video may have a sharper frame";
        if (done < total) subtitle += $" · {done:N0} of {total:N0} photos checked so far";
        return new GalleryRequest("Blurry photos", new MediaFilter { SharpnessBelow = Sharpness.BlurryBelow, Order = MediaOrder.Blurriest },
            subtitle, EmptyMessage: done == 0 ? "Photos are being checked for blur in the background; blurry ones will show up here." : "No blurry photos found.",
            Section: "blurry", Group: GroupMode.None);
    }

    private bool _settingSearchText;

    private void OnSearchSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var text = (args.ChosenSuggestion as SearchSuggestion)?.Query ?? args.QueryText;
        if (string.IsNullOrWhiteSpace(text)) ClearSearch();
        else Search(text);
    }

    /// <summary>Recent searches as soon as the box is clicked into (and the people and places searches know get ready).</summary>
    private void OnSearchBoxGotFocus(object sender, RoutedEventArgs e)
    {
        App.Services.Search.Prepare();
        if (SearchBox.Text.Length > 0 || App.Services.Settings.RecentSearches.Count == 0) return;
        SearchBox.ItemsSource = SearchSuggestion.For("", App.Services);
        SearchBox.IsSuggestionListOpen = true;
    }

    private void OnSearchTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_settingSearchText || args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
        sender.ItemsSource = SearchSuggestion.For(sender.Text, App.Services);
    }

    private void OnSuggestionChosen(AutoSuggestBox sender, AutoSuggestBoxSuggestionChosenEventArgs args)
    {
        _settingSearchText = true;
        sender.Text = (args.SelectedItem as SearchSuggestion)?.Query ?? sender.Text;
        _settingSearchText = false;
    }

    /// <summary>Esc (with the list closed) clears the search and goes back to before it.</summary>
    private void OnSearchBoxKeyDown(object sender, Microsoft.UI.Xaml.Input.KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Escape || SearchBox.IsSuggestionListOpen) return;
        ClearSearch();
        ContentFrame.Focus(FocusState.Programmatic);
        e.Handled = true;
    }

    public void Search(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        _settingSearchText = true;
        SearchBox.Text = text;
        _settingSearchText = false;
        SearchBox.IsSuggestionListOpen = false;
        SearchSuggestion.Remember(text, App.Services);
        if (ContentFrame.Content is RemotePage { IsBrowsing: true } remote)
        {
            remote.Search(text); // searches the other computer's photos
            return;
        }
        if (Viewer.Visibility == Visibility.Visible) Viewer.Close();
        // A search started from search results keeps how they were being looked at (exact words, sort, filters).
        var carry = (ContentFrame.Content as GalleryPage)?.CurrentSearch;
        // The page runs the search: best matches first, with exact words, sorting and grouping to choose from there.
        ContentFrame.Navigate(typeof(GalleryPage), new GalleryRequest($"“{text}”", new MediaFilter { Text = text, IncludeScreenshots = true },
            EmptyMessage: "No matches.", Search: text, Carry: carry));
    }

    /// <summary>Empties the search box and goes back past the searches just made, to where searching started.</summary>
    public void ClearSearch()
    {
        _settingSearchText = true;
        SearchBox.Text = "";
        _settingSearchText = false;
        SearchBox.ItemsSource = null;
        SearchBox.IsSuggestionListOpen = false;
        if (ContentFrame.Content is RemotePage { IsBrowsing: true } remote)
        {
            remote.ClearSearch();
            return;
        }
        if (Viewer.Visibility == Visibility.Visible) Viewer.Close();
        while (ContentFrame.Content is GalleryPage { SearchText: not null } && ContentFrame.CanGoBack) ContentFrame.GoBack();
        if (ContentFrame.Content is GalleryPage { SearchText: not null }) ContentFrame.Navigate(typeof(GalleryPage), TimelineRequest());
    }

    /// <summary>
    /// The whole timeline around a photo: scrolled so it's in the middle and selected, with what was taken just before
    /// and after around it. It's a new step in the history, so Back returns to where it was shown from, viewer and all.
    /// </summary>
    /// <param name="from">The gallery it's shown from, when not from the viewer.</param>
    public void ShowInTimeline(long id, Controls.GalleryView? from = null)
    {
        var viewing = Viewer.Visibility == Visibility.Visible;
        if ((viewing ? _viewerOwner : from) is { ShowsWholeTimeline: true } timeline)
        {
            // Already the whole timeline: just the grid around it.
            if (viewing) Viewer.Close();
            timeline.Reveal(id);
            return;
        }
        if (App.Services.Media.Get(id) is not { } item) return;
        var request = TimelineRequest() with
        {
            // The timeline leaves out utility shots; showing one, it shows them all.
            Filter = item.IsClutter ? new MediaFilter { IncludeScreenshots = true } : MediaFilter.Timeline,
            Subtitle = $"Around {item.FileName}, taken {item.TakenLocal.ToString("f", CultureInfo.CurrentCulture)}",
            Reveal = id,
        };
        if (viewing) NavigateFromViewer(() => ContentFrame.Navigate(typeof(GalleryPage), request));
        else ContentFrame.Navigate(typeof(GalleryPage), request);
    }

    /// <summary>A photo followed by the ones most like it (most similar first).</summary>
    public void ShowSimilar(PhotoGallery.Core.Media.MediaItem item, IEnumerable<long> similar)
    {
        ContentFrame.Navigate(typeof(GalleryPage), new GalleryRequest("Similar photos",
            new MediaFilter { Ids = [item.Id, .. similar], Order = MediaOrder.Listed, IncludeScreenshots = true },
            $"{item.FileName} first, then the most alike", Group: GroupMode.None));
    }

    /// <summary>
    /// All the photos of the moment a photo belongs to (<see cref="PhotoGallery.Core.Similarity.Moments"/>), oldest first,
    /// with it selected. From the viewer, Back returns to it.
    /// </summary>
    public void ShowMoment(long id)
    {
        if (App.Services.Media.Get(id) is not { MomentId: { } moment } item) return;
        var size = App.Services.Media.GetMomentSize(moment);
        var request = new GalleryRequest("Moment",
            new MediaFilter { MomentId = moment, Order = MediaOrder.Oldest, IncludeScreenshots = true },
            $"{size:N0} similar photos taken one after another, {item.TakenLocal.ToString("D", CultureInfo.CurrentCulture)}",
            Group: GroupMode.None, Reveal: id);
        if (Viewer.Visibility == Visibility.Visible) NavigateFromViewer(() => ContentFrame.Navigate(typeof(GalleryPage), request));
        else ContentFrame.Navigate(typeof(GalleryPage), request);
    }

    // ---------- Viewer ----------

    /// <summary>Opens the viewer; <paramref name="owner"/> (the gallery it was opened from) lets Forward re-open it.</summary>
    public void OpenViewer(IReadOnlyList<MediaSummary> items, int index, Action<int, bool> closed, Controls.GalleryView? owner = null)
    {
        _viewerClosed = closed;
        _viewerOwner = owner;
        _forwardViewer = null;
        Viewer.Visibility = Visibility.Visible;
        // Opened from search results: what was searched for is highlighted in transcripts.
        Viewer.Show(items, index, owner?.BaseFilter?.Text);
        UpdateBackButton();
    }

    public bool IsEditorOpen => Editor.Visibility == Visibility.Visible || VideoEditor.Visibility == Visibility.Visible;

    /// <summary>Opens the video editor over the viewer; the callback reports whether a video was saved.</summary>
    public void OpenVideoEditor(PhotoGallery.Core.Media.MediaItem item, string videoPath, bool livePhoto, TimeSpan startAt, Action<bool> closed)
    {
        void OnClosed(bool saved)
        {
            VideoEditor.Closed -= OnClosed;
            VideoEditor.Visibility = Visibility.Collapsed;
            closed(saved);
            UpdateBackButton();
        }
        VideoEditor.Closed += OnClosed;
        VideoEditor.Visibility = Visibility.Visible;
        VideoEditor.Open(item, videoPath, livePhoto, startAt);
        UpdateBackButton();
    }

    /// <summary>Opens the editor over the viewer; the callback reports whether edits were saved.</summary>
    public void OpenEditor(PhotoGallery.Core.Media.MediaItem item, Action<bool> closed)
    {
        void OnClosed(bool saved)
        {
            Editor.Closed -= OnClosed;
            Editor.Visibility = Visibility.Collapsed;
            closed(saved);
            UpdateBackButton();
        }
        Editor.Closed += OnClosed;
        Editor.Visibility = Visibility.Visible;
        _ = Editor.OpenAsync(item);
        UpdateBackButton();
    }

    private void OnViewerClosed(int index, bool changed)
    {
        var id = Viewer.CurrentId;
        Viewer.Visibility = Visibility.Collapsed;
        if (_viewerOwner is { } owner && id is { } itemId) _forwardViewer = (owner, itemId);
        _viewerOwner = null;
        var callback = _viewerClosed;
        _viewerClosed = null;
        callback?.Invoke(index, changed);
        UpdateBackButton();
    }

    // ---------- Status ----------

    private void OnIndexProgress(IndexProgress p)
    {
        switch (p.Phase)
        {
            case IndexPhase.Scanning:
                IndexProgress.Visibility = Visibility.Visible;
                IndexProgress.IsIndeterminate = true;
                StatusText.Text = $"Scanning library… {p.Found:N0} files";
                break;
            case IndexPhase.Reading:
                IndexProgress.Visibility = Visibility.Visible;
                IndexProgress.IsIndeterminate = false;
                IndexProgress.Maximum = Math.Max(1, p.ToProcess);
                IndexProgress.Value = p.Processed;
                StatusText.Text = $"Reading metadata {p.Processed:N0} / {p.ToProcess:N0}";
                break;
            case IndexPhase.Finishing:
                IndexProgress.IsIndeterminate = true;
                StatusText.Text = "Finishing…";
                break;
            case IndexPhase.Done:
                IndexProgress.Visibility = Visibility.Collapsed;
                break;
        }
    }

    // ---------- Compressing videos ----------

    private void ShowCompression()
    {
        var compression = App.Services.Compression;
        var run = compression.Current;
        CompressPanel.Visibility = compression.IsActive ? Visibility.Visible : Visibility.Collapsed;
        if (!compression.IsActive) return;
        CompressText.Text = compression.Problem ??
            $"Compressing videos: {Math.Min(run.Done + 1, run.Total):N0} of {run.Total:N0}" +
            (run.SavedBytes > 0 ? $" · {Format.FileSize(run.SavedBytes)} saved so far" : "");
        CompressProgress.Value = compression.CurrentProgress;
        CompressProgress.Visibility = compression.Problem is null ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(CompressText, compression.CurrentName);
    }

    private static string CompressionSummary(Services.CompressionService.Run run)
    {
        var text = run.Compressed switch
        {
            0 => "No videos were compressed",
            1 => $"Compressed 1 video: {Format.FileSize(run.OriginalBytes)} → {Format.FileSize(run.NewBytes)}, saving {Format.FileSize(run.SavedBytes)}",
            _ => $"Compressed {run.Compressed:N0} videos: {Format.FileSize(run.OriginalBytes)} → {Format.FileSize(run.NewBytes)}, saving {Format.FileSize(run.SavedBytes)}",
        };
        if (run.LeftAsIs > 0) text += $" · {run.LeftAsIs:N0} left as they were";
        if (run.Failed > 0) text += $" · {run.Failed:N0} couldn't be compressed (see Settings)";
        return text;
    }

    private async void OnStopCompressing(object sender, RoutedEventArgs e)
    {
        var waiting = App.Services.Compression.Current.Waiting;
        if (!await Dialogs.ConfirmAsync(Content.XamlRoot, "Stop compressing?",
                (waiting > 0 ? $"The {waiting + 1:N0} videos not done yet are left as they are" : "The video being compressed is left as it is") +
                "; the ones already done stay compressed.", "Stop"))
            return;
        App.Services.Compression.StopAll();
        ShowCompression();
    }

    /// <summary>The latest sticky status (background progress), shown again when a message ends.</summary>
    private string _stickyStatus = "";

    /// <summary>
    /// Shows a message in the status bar for a few seconds, or with <paramref name="sticky"/> until replaced. Sticky ones
    /// (background progress, which comes often) wait while a message is shown, so it can be read.
    /// </summary>
    public void ShowStatus(string message, bool sticky = false)
    {
        if (sticky)
        {
            _stickyStatus = message;
            if (_statusTimer is not { IsEnabled: true }) StatusText.Text = message;
            return;
        }
        if (Viewer.Visibility == Visibility.Visible) Viewer.ShowToast(message);
        StatusText.Text = message;
        _statusTimer?.Stop();
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer?.Stop();
            if (StatusText.Text == message) StatusText.Text = _stickyStatus;
        };
        _statusTimer.Start();
    }
}
