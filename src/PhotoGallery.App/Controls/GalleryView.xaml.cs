using System.Globalization;
using System.Numerics;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PhotoGallery.App.Services;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Similarity;
using Windows.Media.Playback;
using Windows.System;

namespace PhotoGallery.App.Controls;

/// <summary>
/// The virtualized photo grid used by every view (timeline, folders, albums, search, on this day).
/// All rows for the filter are loaded as small <see cref="MediaSummary"/> objects; thumbnails load per
/// visible container and are cancelled when the container is recycled.
/// </summary>
public sealed partial class GalleryView : UserControl
{
    private static AppServices S => App.Services;

    private MediaFilter? _baseFilter;
    private List<MediaSummary> _items = [];
    private System.Collections.ObjectModel.ObservableCollection<MediaSummary>? _albumOrder;
    private int _loadVersion;
    private ScrollViewer? _scroller;
    private bool _loaded;

    private bool _initialized;

    public GalleryView()
    {
        InitializeComponent();
        PeopleFlyout.CloseOnEscape();
        TagFlyout.CloseOnEscape();
        Emailing.AddMenuItems(EmailMenu.Items, SelectedIds);
        SizeSlider.Value = S.Settings.TileSize;
        _initialized = true;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        // Run after the grid's own handling, which marks them handled.
        Grid.AddHandler(DragOverEvent, new DragEventHandler(AcceptReorderAsCopy), handledEventsToo: true);
        Grid.AddHandler(DropEvent, new DragEventHandler(AcceptReorderAsCopy), handledEventsToo: true);
    }

    /// <summary>
    /// Drags only allow copying, so that a drop in File Explorer can never move an original out of the library. An
    /// album's grid accepts its own reorder as a move, which a copy-only drag would refuse: it's accepted as a copy instead.
    /// </summary>
    private static void AcceptReorderAsCopy(object sender, DragEventArgs e)
    {
        if (e.AcceptedOperation != Windows.ApplicationModel.DataTransfer.DataPackageOperation.Move) return;
        e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
        if (e.DragUIOverride is { } ui) ui.IsGlyphVisible = ui.IsCaptionVisible = false; // it isn't a copy to the eye
    }

    /// <summary>When set, the view shows an album (custom order) and offers "Remove from album".</summary>
    public long? AlbumId { get; set; }

    private bool _showFilterBar = true;

    public bool ShowFilterBar
    {
        get => _showFilterBar;
        set
        {
            _showFilterBar = value;
            FilterBar.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public string EmptyMessage { get; set; } = "Nothing here yet.";

    /// <summary>Section headers per month (timeline) or per day with the full date (On this day).</summary>
    public GroupMode GroupMode { get; set; } = GroupMode.Month;

    /// <summary>The grouping shown: none while the best-looking come first.</summary>
    private GroupMode Grouping => BestFirst ? GroupMode.None : GroupMode;

    /// <summary>Offers "Best first" (search results have their own sort instead).</summary>
    public bool OffersBestFirst
    {
        get => BestFirstToggle.Visibility == Visibility.Visible;
        set
        {
            BestFirstToggle.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            ShowQualityChoice();
        }
    }

    private bool BestFirst => OffersBestFirst && BestFirstToggle.IsChecked == true;

    /// <summary>Offers "One per moment" (not while showing one moment).</summary>
    public bool OffersMoments
    {
        get => MomentsToggle.Visibility == Visibility.Visible;
        set
        {
            MomentsToggle.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            ShowQualityChoice();
        }
    }

    /// <summary>The filter bar's choices (kind, rating, quality, one per moment, best first, Live, screenshots, people).</summary>
    public sealed record ViewFilters(int Kind, int Rating, int Quality, bool Moments, bool BestFirst, bool Live, int Screenshots, IReadOnlyList<long> People);

    public ViewFilters Filters =>
        new(KindBox.SelectedIndex, RatingBox.SelectedIndex, QualityLevels.SelectedIndex, MomentsToggle.IsChecked == true, BestFirstToggle.IsChecked == true,
            MotionToggle.IsChecked == true, ScreenshotBox.SelectedIndex, [.. _people]);

    /// <summary>Sets the filter bar (before the view loads, or it reloads).</summary>
    public void ApplyFilters(ViewFilters filters)
    {
        _settingScreenshots = true;
        _screenshotsChosen = true;
        try
        {
            KindBox.SelectedIndex = filters.Kind;
            RatingBox.SelectedIndex = filters.Rating;
            QualityLevels.SelectedIndex = filters.Quality;
            MomentsToggle.IsChecked = filters.Moments;
            BestFirstToggle.IsChecked = filters.BestFirst;
            MotionToggle.IsChecked = filters.Live;
            ScreenshotBox.SelectedIndex = filters.Screenshots;
        }
        finally
        {
            _settingScreenshots = false;
        }
        _level = Math.Max(0, filters.Quality);
        _momentsWithQuality = false;
        ShowQualityChoice();
        _people.Clear();
        _people.UnionWith(filters.People);
        PeopleChanged(keepInView: false);
    }

    private bool _screenshotsChosen;

    /// <summary>The page's query; the grid stays empty until this is set.</summary>
    public MediaFilter? BaseFilter
    {
        get => _baseFilter;
        set => SetBaseFilter(value, keepInView: false);
    }

    /// <param name="keepInView">The same view seen another way (search results sorted or grouped otherwise): as with the filter bar, keep the selection and the photo in view.</param>
    public void SetBaseFilter(MediaFilter? value, bool keepInView)
    {
        // Views that show screenshots anyway (search, folders) start with them included.
        if (value is { IncludeScreenshots: true } && (_baseFilter is null || !_baseFilter.IncludeScreenshots) && ScreenshotBox.SelectedIndex == 0 && !_screenshotsChosen)
        {
            _settingScreenshots = true;
            ScreenshotBox.SelectedIndex = 1;
            _settingScreenshots = false;
        }
        _baseFilter = value;
        NotPersonButton.Visibility = PersonPictureButton.Visibility = value?.PersonId is null ? Visibility.Collapsed : Visibility.Visible;
        if (_loaded) _ = ReloadAsync(keepInView, keepInView ? "The selected photo isn't in these results" : null);
    }

    private MediaFilter? EffectiveFilter => _baseFilter is not { } f ? null : f with
    {
        Kinds = (KindFilter)Math.Max(0, KindBox.SelectedIndex),
        MinRating = Math.Max(f.MinRating, RatingBox.SelectedIndex),
        MinQuality = PhotoQuality.Threshold((QualityLevel)Math.Max(0, QualityLevels.SelectedIndex)) is { } quality
            ? Math.Max(quality, f.MinQuality ?? quality)
            : f.MinQuality,
        OnePerMoment = f.OnePerMoment || OffersMoments && MomentsToggle.IsChecked == true,
        Order = BestFirst ? MediaOrder.BestLooking : f.Order,
        MotionOnly = f.MotionOnly || MotionToggle.IsChecked == true,
        People = _people.Count == 0 ? f.People : [.. _people, .. f.People ?? []],
        IncludeScreenshots = ScreenshotBox.SelectedIndex >= 1,
        ScreenshotsOnly = ScreenshotBox.SelectedIndex == 2,
        AlbumId = AlbumId ?? f.AlbumId,
    };

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        // A page kept between visits (Folders, Map, On this day) reloads when it's shown again: as it was left, and
        // with the viewer that was open when it was left for another page, coming back with Back.
        if (_shown) _restore ??= (_topId, SelectedIds(), null);
        if (ReopenViewerOnLoad is { } reopen && _restore is { } restore) _restore = (restore.AnchorId, restore.Selected, reopen);
        ReopenViewerOnLoad = null;
        _loaded = true;
        RemoveFromAlbumButton.Visibility = AlbumId is null ? Visibility.Collapsed : Visibility.Visible;
        NotPersonButton.Visibility = PersonPictureButton.Visibility = _baseFilter?.PersonId is null ? Visibility.Collapsed : Visibility.Visible;
        JumpList.Visibility = Flat ? Visibility.Collapsed : Visibility.Visible;
        S.Indexing.LibraryChanged += OnLibraryChanged;
        _scroller ??= FindDescendant<ScrollViewer>(Grid);
        if (!_wheelHooked)
        {
            // handledEventsToo: the ScrollViewer marks wheel events handled before they bubble to us.
            Grid.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnGridWheel), handledEventsToo: true);
            _wheelHooked = true;
        }
        if (_scroller is not null) _scroller.ViewChanged += (_, _) => UpdateCurrentDate();
        ApplyTileSize();
        _ = ReloadAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        StopPreview();
        _lowerTimer?.Stop();
        LowerRaised();
        S.Indexing.LibraryChanged -= OnLibraryChanged;
        S.SaveSettings();
    }

    private void OnLibraryChanged() => DispatcherQueue?.TryEnqueue(() => _ = ReloadAsync(keepPosition: true));

    /// <param name="keepPosition">
    /// The same view with other filters (or reloaded): keep what's selected, and keep the photo in view (a selected one,
    /// else the one in the middle) where it is on screen, or if it's gone what stands in for it (<see cref="KeepInView"/>).
    /// </param>
    /// <param name="whenHidden">What to say when the selected photo isn't in the new list (the filters hide it).</param>
    public async Task ReloadAsync(bool keepPosition = false, string? whenHidden = null)
    {
        if (EffectiveFilter is not { } filter) return;
        var version = ++_loadVersion;
        Busy.IsActive = true;
        if (!keepPosition)
        {
            _chosen.Clear();
            _standIn = null;
            _leftSort = null;
        }
        List<MediaSummary> items;
        try
        {
            items = await Task.Run(() => S.Media.Query(filter));
        }
        catch (Exception ex)
        {
            Busy.IsActive = false;
            EmptyText.Text = $"Could not load: {ex.Message}";
            EmptyText.Visibility = Visibility.Visible;
            return;
        }
        if (version != _loadVersion) return;
        _opened.Clear();
        _gaps = null;
        await PresentAsync(items, filter, version, keepPosition, whenHidden);
        if (version == _loadVersion) _ = CountHiddenAsync(filter, items, version);
    }

    /// <summary>
    /// Shows a list: with <paramref name="keepPosition"/>, keeping the photo in view (<paramref name="keep"/>, else a
    /// selected one, else the one in the middle) where it is, the others moving from where they were.
    /// </summary>
    private async Task PresentAsync(List<MediaSummary> items, MediaFilter filter, int version, bool keepPosition, string? whenHidden,
        MediaSummary? keep = null)
    {
        var spot = !keepPosition ? null : keep is not null ? SpotOf(keep) ?? CurrentSpot() : CurrentSpot();
        // The selected photo leaving the view: a picture of it, to fade out where it was.
        var ghost = spot is { Selected: true } leaving && Animating && !items.Exists(i => i.Id == leaving.Item.Id) ? await CaptureAsync(leaving.Item) : null;
        if (version != _loadVersion) return;
        var was = keepPosition && Animating ? TilePositions() : null;
        _warm = keepPosition ? ShownPictures() : null;

        var before = _items;
        var sortBefore = _shownSort;
        var sort = KeepInView.SortOf(filter);
        _items = items;
        _shownSort = sort;
        _shown = true;
        MarkDayStarts(items, dateOrdered: !Flat && Grouping == GroupMode.Month);
        _lastSelection.Clear();
        _previousSelection.Clear();
        _reloading = true; // the grid's own selection changes now aren't the user's
        try
        {
            if (AlbumId is not null && !BestFirst && !filter.OnePerMoment)
            {
                // Albums keep their own order and can be rearranged by dragging (all of them, in their order).
                _albumOrder = new System.Collections.ObjectModel.ObservableCollection<MediaSummary>(items);
                Grid.CanReorderItems = Grid.AllowDrop = true;
                Grid.ItemsSource = _albumOrder;
            }
            else
            {
                // Timeline views are grouped by month (headers inside the grid); the jump list navigates between them.
                Grid.CanReorderItems = Grid.AllowDrop = false;
                _albumOrder = null;
                Grid.ItemsSource = Grouping == GroupMode.None
                    ? items
                    : new Microsoft.UI.Xaml.Data.CollectionViewSource { IsSourceGrouped = true, Source = MonthGroup.Split(items, Grouping) }.View;
            }
            ShowCount();
            if (keepPosition) SelectAgain(items);
        }
        finally
        {
            _reloading = false;
        }
        JumpList.Visibility = Flat ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = QualityLevels.SelectedIndex > 0
            ? $"{EmptyMessage}\nThe quality filter shows only photos judged that good (or rated that well), once they've been compared (Settings › Similar photos)."
            : EmptyMessage;
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        BuildJumpList();
        Busy.IsActive = false;

        if (keepPosition && _restore is null && _reveal is null)
        {
            if (spot is { } s)
            {
                // Sorted otherwise now (best first on or off): from the top, unless the photo was selected (then it stays
                // in view) or this sort was left for the other: then back where it was.
                var sameSort = sort == sortBefore;
                var anchor = s;
                var follow = sameSort || s.Selected;
                if (!sameSort && !s.Selected && sortBefore is { } left)
                {
                    if (_leftSort is { } earlier && earlier.Sort == sort)
                    {
                        anchor = earlier.Spot;
                        follow = true;
                    }
                    _leftSort = (left, s);
                }
                var index = follow ? KeepInView.Find(items, anchor.Item, sort, sameSort ? before : null) : -1;
                var gone = index < 0 || items[index].Id != anchor.Item.Id;
                _standIn = anchor.Selected && gone && index >= 0 ? (items[index].Id, anchor.Item) : null;
                if (index >= 0) ShowAt(items[index], anchor.Top, version, was);
                else _scroller?.ChangeView(null, 0, null, disableAnimation: true);
                if (anchor.Selected && gone)
                {
                    if (ghost is { } picture) ShowGhost(picture);
                    if (whenHidden is not null) App.MainWindow.ShowStatus(whenHidden);
                }
            }
            else if (items.FirstOrDefault(i => _chosen.Contains(i.Id)) is { } chosen)
                ShowAt(chosen, null, version); // nothing was shown before (no matches): the chosen photo, in the middle
        }
        if (_restore is not null)
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, ApplyRestore); // after layout
        if (_reveal is { } reveal)
        {
            _reveal = null;
            DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (!Reveal(reveal)) App.MainWindow.ShowStatus("That photo isn't in this view.");
            });
        }
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            UpdateCurrentDate();
            _warm = null; // laid out
        });
    }

    /// <summary>"n items", with the ones shown only because a gap was opened apart; or "n selected".</summary>
    private void ShowCount()
    {
        if (Grid.SelectedItems.Count > 1)
        {
            CountText.Text = $"{Grid.SelectedItems.Count:N0} selected";
            return;
        }
        var opened = _opened.Count == 0 ? 0 : _items.Count(i => i.IsExtra);
        var count = _items.Count - opened;
        CountText.Text = (count == 1 ? "1 item" : $"{count:N0} items") + (opened > 0 ? $" · {opened:N0} opened" : "");
    }

    private static void MarkDayStarts(List<MediaSummary> items, bool dateOrdered)
    {
        var previous = DateTime.MinValue;
        foreach (var item in items)
        {
            var day = item.TakenLocal.Date;
            item.StartsDay = dateOrdered && day != previous;
            previous = day;
        }
    }

    // ---------- Thumbnails ----------

    /// <summary>Which item a recycled tile currently shows, and how to cancel its pending thumbnail.</summary>
    private sealed class TileState(MediaSummary item)
    {
        public MediaSummary Item { get; } = item;
        public CancellationTokenSource Cancellation { get; } = new();
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.ItemContainer.ContentTemplateRoot is not Grid root || root.Children[0] is not Border image) return;

        if (args.InRecycleQueue)
        {
            if (GapButton(root) is { } gap) gap.Visibility = Visibility.Collapsed;
            if (ReferenceEquals(_previewRoot, root)) StopPreview();
            (root.Tag as TileState)?.Cancellation.Cancel();
            root.Tag = null;
            image.Background = null;
            return;
        }

        if (args.Phase == 0)
        {
            if (ReferenceEquals(_previewRoot, root)) StopPreview();
            (root.Tag as TileState)?.Cancellation.Cancel();
            SetSelectedVisual(root, args.ItemContainer.IsSelected);
            FitTile(args.ItemContainer, args.Item as MediaSummary);
            if (args.Item is MediaSummary item) root.Tag = new TileState(item);
            ShowGapButton(root);
            // Shown just before the list was loaded again: the picture it had, at once (no blank tile while it loads).
            if (args.Item is MediaSummary shown && _warm?.GetValueOrDefault(shown.Id) is { } picture) image.Background = picture;
            else
            {
                image.Background = null;
                args.RegisterUpdateCallback(1, OnContainerContentChanging);
            }
        }
        else if (args.Phase == 1 && root.Tag is TileState state)
        {
            _ = LoadThumbnailAsync(root, image, state);
        }
        args.Handled = true;
    }

    private async Task LoadThumbnailAsync(Grid root, Border image, TileState state)
    {
        var id = state.Item.Id;
        var ct = state.Cancellation.Token;
        if (!S.Thumbnails.TryGetCached(id, out var path))
        {
            try
            {
                path = await Task.Run(async () =>
                    S.Media.GetPath(id) is { } source ? await S.Thumbnails.GetOrCreateAsync(id, source, ct) : null, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
        if (path is null || ct.IsCancellationRequested || !ReferenceEquals(root.Tag, state)) return; // recycled meanwhile

        // Thumbnails are small (360 px); decoded whole so the short side still fills the square tile.
        var bitmap = new BitmapImage();
        var brush = new ImageBrush { ImageSource = bitmap, Stretch = Stretch.UniformToFill };
        if (state.Item.Focus is { } focus)
            bitmap.ImageOpened += (_, _) => brush.RelativeTransform = FocusShift(focus, bitmap.PixelWidth, bitmap.PixelHeight);
        bitmap.UriSource = new Uri(path);
        image.Background = brush;
    }

    /// <summary>
    /// Moves a cropped picture so the faces sit in the middle of the square tile (as far as the picture allows),
    /// instead of always keeping the middle of the picture. <paramref name="focus"/> is in fractions of the long side.
    /// </summary>
    private static TranslateTransform? FocusShift((double X, double Y) focus, int width, int height)
    {
        if (width <= 0 || height <= 0 || width == height) return null;
        double longSide = Math.Max(width, height);
        if (width > height)
        {
            // Filled by height: the picture is `aspect` tiles wide, centred; slide it sideways.
            var aspect = width / (double)height;
            var shift = Math.Clamp(aspect * (0.5 - focus.X * longSide / width), -(aspect - 1) / 2, (aspect - 1) / 2);
            return new TranslateTransform { X = shift };
        }
        else
        {
            var aspect = height / (double)width;
            var shift = Math.Clamp(aspect * (0.5 - focus.Y * longSide / height), -(aspect - 1) / 2, (aspect - 1) / 2);
            return new TranslateTransform { Y = shift };
        }
    }

    // ---------- Video previews in the grid ----------

    private MediaPlayer? _previewPlayer;
    private Microsoft.UI.Xaml.Controls.MediaPlayerElement? _previewElement;
    private Grid? _previewRoot;
    private Button? _previewButton;

    /// <summary>The number on the best photo of a moment: all of the moment's photos.</summary>
    private void OnTileMomentClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || FindAncestor<Grid>(button, g => g.Tag is TileState) is not { Tag: TileState state }) return;
        App.MainWindow.ShowMoment(state.Item.Id);
    }

    /// <summary>The tile's play button: plays the video right there; again pauses, again resumes.</summary>
    private void OnTilePlayClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || FindAncestor<Grid>(button, g => g.Tag is TileState) is not { Tag: TileState state } root) return;
        if (ReferenceEquals(_previewRoot, root) && _previewPlayer is { } player)
        {
            if (player.PlaybackSession.PlaybackState == Windows.Media.Playback.MediaPlaybackState.Playing)
            {
                player.Pause();
                SetPlayGlyph(button, playing: false);
            }
            else
            {
                player.Play();
                SetPlayGlyph(button, playing: true);
            }
            return;
        }
        StopPreview();
        if (S.Media.GetPath(state.Item.Id) is not { } path) return;
        _previewPlayer ??= CreatePreviewPlayer();
        _previewElement = new Microsoft.UI.Xaml.Controls.MediaPlayerElement { Stretch = Stretch.UniformToFill, IsHitTestVisible = false };
        _previewElement.SetMediaPlayer(_previewPlayer);
        root.Children.Insert(1, _previewElement); // over the thumbnail, under the badges
        _previewRoot = root;
        _previewButton = button;
        _previewPlayer.Source = Windows.Media.Core.MediaSource.CreateFromUri(new Uri(path));
        _previewPlayer.Play();
        SetPlayGlyph(button, playing: true);
    }

    private MediaPlayer CreatePreviewPlayer()
    {
        var player = new MediaPlayer { AutoPlay = false };
        player.MediaEnded += (_, _) => DispatcherQueue?.TryEnqueue(StopPreview);
        return player;
    }

    private void StopPreview()
    {
        if (_previewPlayer is { } player)
        {
            player.Pause();
            player.Source = null;
        }
        if (_previewRoot is not null && _previewElement is not null) _previewRoot.Children.Remove(_previewElement);
        if (_previewButton is not null) SetPlayGlyph(_previewButton, playing: false);
        _previewElement = null;
        _previewRoot = null;
        _previewButton = null;
    }

    private static void SetPlayGlyph(Button button, bool playing)
    {
        if (button.Content is StackPanel { Children: [FontIcon icon, ..] }) icon.Glyph = playing ? "\uE769" : "\uE768";
    }

    private static T? FindAncestor<T>(DependencyObject start, Func<T, bool> match) where T : DependencyObject
    {
        for (var node = VisualTreeHelper.GetParent(start); node is not null; node = VisualTreeHelper.GetParent(node))
            if (node is T t && match(t)) return t;
        return null;
    }

    // ---------- Tile size ----------

    private bool _wheelHooked;

    /// <summary>Ctrl + mouse wheel changes the thumbnail size, like Explorer.</summary>
    private void OnGridWheel(object sender, PointerRoutedEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Control)) return;
        var delta = e.GetCurrentPoint(Grid).Properties.MouseWheelDelta;
        SizeSlider.Value = Math.Clamp(SizeSlider.Value + Math.Sign(delta) * SizeSlider.StepFrequency, SizeSlider.Minimum, SizeSlider.Maximum);
        e.Handled = true;
    }

    private void OnTileSizeChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_initialized) return; // the slider reports its minimum while XAML initializes
        S.Settings.TileSize = e.NewValue;
        if (!_loaded)
        {
            ApplyTileSize();
            return;
        }
        // The photo in view (a selected one, else the one in the middle) keeps its middle where it was on screen.
        Grid.UpdateLayout(); // where the tiles are now: the slider moves faster than layout
        var spot = CurrentSpot();
        ApplyTileSize();
        if (spot is { } s)
        {
            Grid.UpdateLayout();
            ShowAt(s.Item, s.Top - (e.NewValue - e.OldValue) / 2, _loadVersion);
        }
    }

    private void ApplyTileSize()
    {
        if (Grid?.ItemsPanelRoot is not ItemsWrapGrid panel) return;
        panel.ItemWidth = panel.ItemHeight = SizeSlider.Value + 4;
        foreach (var child in panel.Children)
            if (child is SelectorItem container) FitTile(container, Grid.ItemFromContainer(container) as MediaSummary);
    }

    /// <summary>
    /// A photo shown only because its gap was opened is a little smaller, set in from the others in its square (all the
    /// grid's squares are one size), so what was opened stands apart from what the filters show.
    /// </summary>
    private void FitTile(SelectorItem container, MediaSummary? item) =>
        container.Margin = new Thickness(TileMargin + (item?.IsExtra == true ? Math.Round(SizeSlider.Value * 0.07) : 0));

    private const double TileMargin = 2; // the item style's

    // ---------- Timeline jump list ----------

    private void BuildJumpList()
    {
        var entries = new List<JumpEntry>();
        int lastYear = -1, lastMonth = -1;
        for (var i = 0; i < _items.Count; i++)
        {
            var taken = _items[i].TakenLocal;
            if (taken.Year != lastYear)
            {
                entries.Add(new JumpEntry(taken.Year.ToString(CultureInfo.CurrentCulture), i, isYear: true));
                lastYear = taken.Year;
                lastMonth = -1;
            }
            if (taken.Month != lastMonth && Grouping == GroupMode.Month)
            {
                entries.Add(new JumpEntry("   " + CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedMonthName(taken.Month), i, isYear: false));
                lastMonth = taken.Month;
            }
        }
        JumpList.ItemsSource = entries;
        _jumpEntries = entries;
        _currentJump = null;
    }

    private List<JumpEntry> _jumpEntries = [];
    private JumpEntry? _currentJump;
    private JumpEntry? _currentJumpYear;

    /// <summary>Marks the month (and year) at the top of the grid in the jump list, and keeps it in view there.</summary>
    private void UpdateCurrentJump(int firstVisible)
    {
        if (_jumpEntries.Count == 0 || firstVisible < 0) return;
        var entry = _jumpEntries.LastOrDefault(e => e.Index <= firstVisible && (!e.IsYear || Grouping != GroupMode.Month)) ?? _jumpEntries[0];
        if (ReferenceEquals(entry, _currentJump)) return;
        if (_currentJump is not null) _currentJump.IsCurrent = false;
        if (_currentJumpYear is not null) _currentJumpYear.IsCurrent = false;
        _currentJump = entry;
        entry.IsCurrent = true;
        _currentJumpYear = _jumpEntries.LastOrDefault(e => e.IsYear && e.Index <= entry.Index);
        if (_currentJumpYear is not null) _currentJumpYear.IsCurrent = true;
        JumpList.ScrollIntoView(entry);
    }

    private void OnJumpClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is JumpEntry entry && entry.Index < _items.Count)
            Grid.ScrollIntoView(_items[entry.Index], ScrollIntoViewAlignment.Leading);
    }

    /// <summary>The photo at the top of the visible area (to restore the scroll position later).</summary>
    public long? FirstVisibleId => FirstVisibleItem()?.Id;

    public IReadOnlyList<long> SelectedMediaIds => SelectedIds();

    private (long? AnchorId, IReadOnlyList<long> Selected, long? OpenId)? _restore;

    /// <summary>After the next load: scroll to <paramref name="anchorId"/>, reselect items, optionally re-open the viewer.</summary>
    public void RestoreOnNextLoad(long? anchorId, IReadOnlyList<long> selectedIds, long? openViewerId) =>
        _restore = (anchorId, selectedIds, openViewerId);

    /// <summary>The viewer to open on this item when the view is next shown (set when coming back to a kept page).</summary>
    public long? ReopenViewerOnLoad { get; set; }

    /// <summary>Items have been shown (so being loaded again means being come back to).</summary>
    private bool _shown;

    /// <summary>The item at the top left, kept up to date while scrolling (it can't be found once the view is off screen).</summary>
    private long? _topId;

    private long? _reveal;

    /// <summary>After the next load: <see cref="Reveal"/> this item.</summary>
    public void RevealOnNextLoad(long id) => _reveal = id;

    /// <summary>Shows an item in the middle of the view, selected (alone) and focused; false if this view doesn't have it.</summary>
    public bool Reveal(long id)
    {
        if (_items.FirstOrDefault(i => i.Id == id) is not { } item) return false;
        Grid.SelectedItems.Clear();
        Grid.SelectedItem = item;
        Grid.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
        DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            // Then down from the top to the middle, so what was taken just before and after shows around it.
            Grid.UpdateLayout();
            if (_scroller is null || Grid.ContainerFromItem(item) is not GridViewItem tile) return;
            var top = tile.TransformToVisual(_scroller).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
            _scroller.ChangeView(null, _scroller.VerticalOffset + top + tile.ActualHeight / 2 - _scroller.ViewportHeight / 2, null, disableAnimation: true);
            tile.Focus(FocusState.Programmatic);
        });
        return true;
    }

    /// <summary>The whole timeline as the Photos page shows it, with no filter changed: it has every photo's neighbours.</summary>
    public bool ShowsWholeTimeline =>
        ReferenceEquals(_baseFilter, MediaFilter.Timeline) && AlbumId is null && !BestFirst &&
        Filters is { Kind: 0, Rating: 0, Quality: 0, Moments: false, Live: false, Screenshots: 0, People.Count: 0 };

    private void ApplyRestore()
    {
        if (_restore is not { } restore) return;
        _restore = null;
        var byId = _items.ToDictionary(i => i.Id);
        if (restore.Selected.Count > 0)
        {
            _restoringSelection = true;
            try
            {
                Grid.SelectedItems.Clear();
                foreach (var id in restore.Selected)
                    if (byId.TryGetValue(id, out var item)) Grid.SelectedItems.Add(item);
                _lastSelection.Clear();
                _lastSelection.AddRange(Grid.SelectedItems.OfType<MediaSummary>());
            }
            finally
            {
                _restoringSelection = false;
            }
        }
        if (restore.AnchorId is { } anchor && byId.TryGetValue(anchor, out var top))
            Grid.ScrollIntoView(top, ScrollIntoViewAlignment.Leading);
        if (restore.OpenId is { } open && byId.TryGetValue(open, out var viewed))
            Open(viewed);
    }

    // ---------- Keeping the photo in view when filters change ----------

    /// <summary>What the user selected, kept while filters hide some of it, so it's selected again when they show it.</summary>
    private readonly HashSet<long> _chosen = [];

    /// <summary>The photo shown where a selected photo was, until the filters show that one again (see <see cref="CurrentSpot"/>).</summary>
    private (long ShownId, MediaSummary For)? _standIn;

    private KeepInView.Sort? _shownSort;

    /// <summary>Where the list was in the sort last left for another (best first on), to come back to (best first off).</summary>
    private (KeepInView.Sort Sort, (MediaSummary Item, double Top, bool Selected) Spot)? _leftSort;

    /// <summary>Loading: the grid's own selection changes (new items, selected again) aren't the user's choice.</summary>
    private bool _reloading;

    /// <summary>
    /// A photo in view and how far its tile's top is from the top of the view: a selected one (the one nearest the middle),
    /// else the one standing in for a selected photo the filters hide (as that photo), else the one nearest the middle.
    /// </summary>
    private (MediaSummary Item, double Top, bool Selected)? CurrentSpot()
    {
        if (_scroller is not { ViewportHeight: > 0 } scroller || Grid.ItemsPanelRoot is not { } panel) return null;
        (MediaSummary Item, double Top, bool Selected)? middle = null, selected = null, standIn = null;
        double middleGap = double.MaxValue, selectedGap = double.MaxValue;
        foreach (var child in panel.Children)
        {
            if (child is not GridViewItem { ActualHeight: > 0 } tile || Grid.ItemFromContainer(tile) is not MediaSummary item) continue;
            var at = tile.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (at.Y + tile.ActualHeight <= 0 || at.Y >= scroller.ViewportHeight) continue; // kept ready out of view
            var dx = at.X + tile.ActualWidth / 2 - scroller.ViewportWidth / 2;
            var dy = at.Y + tile.ActualHeight / 2 - scroller.ViewportHeight / 2;
            var gap = dx * dx + dy * dy;
            if (gap < middleGap)
            {
                middleGap = gap;
                middle = (item, at.Y, false);
            }
            if (tile.IsSelected && gap < selectedGap)
            {
                selectedGap = gap;
                selected = (item, at.Y, true);
            }
            if (_standIn is { } s && s.ShownId == item.Id) standIn = (s.For, at.Y, true);
        }
        return selected ?? standIn ?? middle;
    }

    /// <summary>
    /// Scrolls the item's tile to this far from the top of the view (null: the middle): at once if it's laid out, else
    /// after scrolling to it. With <paramref name="was"/>, the tiles move there from where they were.
    /// </summary>
    private void ShowAt(MediaSummary item, double? top, int version, Dictionary<long, Windows.Foundation.Point>? was = null)
    {
        if (PlaceAt(item, top) is not { } placed)
        {
            // A new list: scroll to it and lay it out now, so the first frame shown is already right.
            Grid.ScrollIntoView(item, ScrollIntoViewAlignment.Leading);
            Grid.UpdateLayout();
            if (PlaceAt(item, top) is not { } now)
            {
                DispatcherQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                {
                    if (version != _loadVersion) return;
                    Grid.UpdateLayout();
                    if (PlaceAt(item, top) is { } later && was is not null) AnimateFrom(was, item, later);
                });
                return;
            }
            placed = now;
        }
        if (was is not null) AnimateFrom(was, item, placed);
    }

    /// <returns>Where the tile's top is going to be in the view; null if it isn't laid out.</returns>
    private double? PlaceAt(MediaSummary item, double? top)
    {
        if (_scroller is not { } scroller || Grid.ContainerFromItem(item) is not GridViewItem { ActualHeight: > 0 } tile) return null;
        var now = tile.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
        var wanted = top ?? (scroller.ViewportHeight - tile.ActualHeight) / 2;
        scroller.ChangeView(null, scroller.VerticalOffset + now - wanted, null, disableAnimation: true);
        return wanted;
    }

    // ---------- Animating the change ----------

    private static readonly TimeSpan Glide = TimeSpan.FromMilliseconds(320);
    private static readonly Windows.UI.ViewManagement.UISettings UiSettings = new();

    /// <summary>Windows' "Animation effects" is on.</summary>
    private static bool Animating => UiSettings.AnimationsEnabled;

    /// <summary>The item's tile and how far its top is from the top of the view, if it's laid out.</summary>
    private (MediaSummary Item, double Top, bool Selected)? SpotOf(MediaSummary item) =>
        _scroller is { } scroller && Grid.ContainerFromItem(item) is GridViewItem { ActualHeight: > 0 } tile
            ? (item, tile.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0)).Y, tile.IsSelected)
            : null;

    /// <summary>The pictures of the tiles laid out (by item), for their new tiles while a list is loaded again.</summary>
    private Dictionary<long, Brush>? _warm;

    private Dictionary<long, Brush> ShownPictures()
    {
        var pictures = new Dictionary<long, Brush>();
        if (Grid.ItemsPanelRoot is not { } panel) return pictures;
        foreach (var child in panel.Children)
            if (child is GridViewItem { ContentTemplateRoot: Grid { Tag: TileState state, Children: [Border { Background: ImageBrush picture }, ..] } })
                pictures.TryAdd(state.Item.Id, picture);
        return pictures;
    }

    /// <summary>Where the tiles in view are (by item), to move them from when the list changes.</summary>
    private Dictionary<long, Windows.Foundation.Point> TilePositions()
    {
        var positions = new Dictionary<long, Windows.Foundation.Point>();
        if (_scroller is not { ViewportHeight: > 0 } scroller || Grid.ItemsPanelRoot is not { } panel) return positions;
        foreach (var child in panel.Children)
        {
            if (child is not GridViewItem { ActualHeight: > 0 } tile || Grid.ItemFromContainer(tile) is not MediaSummary item) continue;
            var at = tile.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0));
            if (at.Y + tile.ActualHeight > 0 && at.Y < scroller.ViewportHeight) positions.TryAdd(item.Id, at);
        }
        return positions;
    }

    /// <summary>
    /// The tiles in view glide from where they were (<paramref name="was"/>) to where they are now; ones that weren't in
    /// view fade in. The view may not have scrolled yet: <paramref name="anchor"/>'s top is about to be <paramref name="anchorTop"/>.
    /// </summary>
    private void AnimateFrom(Dictionary<long, Windows.Foundation.Point> was, MediaSummary anchor, double anchorTop)
    {
        if (_scroller is not { } scroller || Grid.ItemsPanelRoot is not { } panel) return;
        Grid.UpdateLayout();
        var shift = Grid.ContainerFromItem(anchor) is UIElement placed
            ? placed.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0)).Y - anchorTop
            : 0;
        var compositor = ElementCompositionPreview.GetElementVisual(Grid).Compositor;
        var easing = compositor.CreateCubicBezierEasingFunction(new Vector2(0.1f, 0.9f), new Vector2(0.2f, 1f));
        foreach (var child in panel.Children)
        {
            if (child is not GridViewItem { ActualHeight: > 0 } tile || Grid.ItemFromContainer(tile) is not MediaSummary item) continue;
            var at = tile.TransformToVisual(scroller).TransformPoint(new Windows.Foundation.Point(0, 0));
            var y = at.Y - shift;
            if (y + tile.ActualHeight <= 0 || y >= scroller.ViewportHeight) continue;
            var visual = ElementCompositionPreview.GetElementVisual(tile);
            if (was.TryGetValue(item.Id, out var from))
            {
                var (dx, dy) = (from.X - at.X, from.Y - y);
                if (Math.Abs(dx) < 1 && Math.Abs(dy) < 1) continue;
                ElementCompositionPreview.SetIsTranslationEnabled(tile, true);
                var move = compositor.CreateVector3KeyFrameAnimation();
                move.InsertKeyFrame(0, new Vector3((float)dx, (float)dy, 0));
                move.InsertKeyFrame(1, Vector3.Zero, easing);
                move.Duration = Glide;
                visual.StartAnimation("Translation", move);
                if (ReferenceEquals(item, anchor)) RaiseWhileGliding(tile); // over the others it passes
            }
            else
            {
                var fade = compositor.CreateScalarKeyFrameAnimation();
                fade.InsertKeyFrame(0, 0);
                fade.InsertKeyFrame(1, 1, easing);
                fade.Duration = Glide;
                visual.StartAnimation("Opacity", fade);
            }
        }
    }

    private UIElement? _raised;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _lowerTimer; // one, kept: not a new timer left to the collector per glide

    private void RaiseWhileGliding(UIElement tile)
    {
        LowerRaised();
        _raised = tile;
        Canvas.SetZIndex(tile, 1);
        if (_lowerTimer is null)
        {
            _lowerTimer = DispatcherQueue.CreateTimer();
            _lowerTimer.Interval = Glide;
            _lowerTimer.IsRepeating = false;
            _lowerTimer.Tick += (_, _) => LowerRaised();
        }
        _lowerTimer.Stop();
        _lowerTimer.Start();
    }

    private void LowerRaised()
    {
        if (_raised is { } tile) Canvas.SetZIndex(tile, 0);
        _raised = null;
    }

    /// <summary>A picture of the item's tile and where it is over the grid, to fade out there when it leaves.</summary>
    private async Task<(ImageSource Picture, Windows.Foundation.Rect At)?> CaptureAsync(MediaSummary item)
    {
        if (Grid.ContainerFromItem(item) is not GridViewItem { ActualHeight: > 0 } tile) return null;
        var at = tile.TransformToVisual(Ghosts).TransformBounds(new Windows.Foundation.Rect(0, 0, tile.ActualWidth, tile.ActualHeight));
        var picture = new RenderTargetBitmap();
        try
        {
            await picture.RenderAsync(tile);
        }
        catch (Exception ex) when (ex is ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null; // not shown any more
        }
        return (picture, at);
    }

    /// <summary>The picture of a photo that left the view, fading and shrinking away where it was.</summary>
    private async void ShowGhost((ImageSource Picture, Windows.Foundation.Rect At) ghost)
    {
        var image = new Image { Source = ghost.Picture, Width = ghost.At.Width, Height = ghost.At.Height, Stretch = Stretch.Fill };
        Canvas.SetLeft(image, ghost.At.X);
        Canvas.SetTop(image, ghost.At.Y);
        Ghosts.Children.Add(image);
        var visual = ElementCompositionPreview.GetElementVisual(image);
        var compositor = visual.Compositor;
        visual.CenterPoint = new Vector3((float)ghost.At.Width / 2, (float)ghost.At.Height / 2, 0);
        var fade = compositor.CreateScalarKeyFrameAnimation();
        fade.InsertKeyFrame(0, 1);
        fade.InsertKeyFrame(1, 0);
        fade.Duration = Glide * 1.5;
        var shrink = compositor.CreateVector3KeyFrameAnimation();
        shrink.InsertKeyFrame(0, Vector3.One);
        shrink.InsertKeyFrame(1, new Vector3(0.8f, 0.8f, 1));
        shrink.Duration = Glide * 1.5;
        visual.StartAnimation("Opacity", fade);
        visual.StartAnimation("Scale", shrink);
        await Task.Delay(Glide * 1.5 + TimeSpan.FromMilliseconds(100));
        if (IsLoaded) Ghosts.Children.Remove(image);
    }

    // ---------- What the filters hide between the photos shown ----------

    private HiddenGaps? _gaps;

    /// <summary>The items whose gap (the photos the filters hide after them) is open.</summary>
    private readonly HashSet<long> _opened = [];

    /// <summary>The filter bar narrows the view (rather than only sorting it or choosing utility shots).</summary>
    private bool Narrowed =>
        KindBox.SelectedIndex > 0 || RatingBox.SelectedIndex > 0 || QualityLevels.SelectedIndex > 0 || OffersMoments && MomentsToggle.IsChecked == true ||
        MotionToggle.IsChecked == true || _people.Count > 0;

    /// <summary>The view without the filter bar's narrowing (kind, rating, quality, one per moment, Live, people).</summary>
    private MediaFilter? WiderFilter => EffectiveFilter is { } effective && _baseFilter is { } f
        ? effective with
        {
            Kinds = KindFilter.All,
            MinRating = f.MinRating,
            MinQuality = f.MinQuality,
            OnePerMoment = f.OnePerMoment,
            MotionOnly = f.MotionOnly,
            People = f.People,
        }
        : null;

    /// <summary>Counts what the filters hide between the photos shown, in the background, for the "+n" on hover.</summary>
    private async Task CountHiddenAsync(MediaFilter filter, List<MediaSummary> shown, int version)
    {
        // Between two of the best-looking photos is no place in particular.
        if (!Narrowed || KeepInView.SortOf(filter) == KeepInView.Sort.BestLooking || WiderFilter is not { } wider) return;
        try
        {
            var gaps = await Task.Run(() => new HiddenGaps(S.Media.QueryKeys(wider), shown));
            if (version != _loadVersion) return;
            _gaps = gaps;
            ShowGapButtons();
        }
        catch (Exception ex)
        {
            PhotoGallery.Core.Log.Error("Counting the photos the filters hide failed", ex);
        }
    }

    private static Button? GapButton(Grid root) => root.Children.OfType<Button>().FirstOrDefault(b => b.Tag as string == "gap");

    /// <summary>The tile under the pointer.</summary>
    private Grid? _hovered;

    private void OnTilePointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Grid root) return;
        var left = _hovered;
        _hovered = root;
        if (left is not null && !ReferenceEquals(left, root)) ShowGapButton(left);
        ShowGapButton(root);
    }

    private void OnTilePointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is not Grid root) return;
        if (ReferenceEquals(_hovered, root)) _hovered = null;
        ShowGapButton(root);
    }

    /// <summary>
    /// On the tile under the pointer, and on the one selected photo (for the keyboard and touch): how many photos the
    /// filters hide between it and the next (+n), or Fold on an opened gap.
    /// </summary>
    private void ShowGapButton(Grid root)
    {
        if (GapButton(root) is not { Content: StackPanel { Children: [TextBlock text, FontIcon icon] } } button) return;
        var item = (root.Tag as TileState)?.Item;
        var offered = item is not null && (ReferenceEquals(root, _hovered) || Grid.SelectedItems.Count == 1 && ReferenceEquals(Grid.SelectedItem, item));
        if (offered && (item!.IsExtra || _opened.Contains(item.Id)))
        {
            text.Text = "Fold";
            icon.Glyph = "";
            ToolTipService.SetToolTip(button, item.IsExtra
                ? "Shown because you opened what the filters hide here: hide these again"
                : "Hide the photos opened here again");
        }
        else if (offered && _gaps is not null && item!.HiddenTilesAfter > 0)
        {
            text.Text = $"+{item.HiddenTilesAfter:N0}";
            icon.Glyph = "";
            ToolTipService.SetToolTip(button, item.HiddenTilesAfter == item.HiddenAfter
                ? $"{Photos(item.HiddenAfter)} the filters hide between this one and the next: show them here"
                : $"{item.HiddenAfter:N0} photos the filters hide between this one and the next ({item.HiddenTilesAfter:N0} with similar shots grouped): show them here");
        }
        else offered = false;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, offered ? text.Text : "");
        button.Visibility = offered ? Visibility.Visible : Visibility.Collapsed;

        static string Photos(int n) => n == 1 ? "1 photo" : $"{n:N0} photos";
    }

    /// <summary>The gap buttons of the tiles laid out, after the selection or the counts change.</summary>
    private void ShowGapButtons()
    {
        if (Grid.ItemsPanelRoot is not { } panel) return;
        foreach (var child in panel.Children)
            if (child is GridViewItem { ContentTemplateRoot: Grid root }) ShowGapButton(root);
    }

    /// <summary>
    /// Opens the gap after a photo: the photos the filters hide there, one per moment, slide into the roll after it
    /// (outlined); again, or on one of them, folds them away.
    /// </summary>
    private async void OnGapClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || FindAncestor<Grid>(button, g => g.Tag is TileState) is not { Tag: TileState state } ||
            EffectiveFilter is not { } filter)
            return;
        button.Visibility = Visibility.Collapsed;
        var clicked = state.Item;
        var opener = clicked.OpenedFrom ?? clicked.Id;
        var version = _loadVersion;
        List<MediaSummary> items;
        if (clicked.IsExtra || _opened.Contains(opener))
        {
            _opened.Remove(opener);
            items = _items.Where(i => i.OpenedFrom != opener).ToList();
        }
        else
        {
            if (_gaps?.IdsAfter(opener) is not { Count: > 0 } ids) return;
            var found = await Task.Run(() => S.Media.Query(new MediaFilter { Ids = ids, Order = MediaOrder.Listed, IncludeScreenshots = true, OnePerMoment = true }));
            if (version != _loadVersion) return;
            // A moment a photo shown stands for opens from its number instead.
            var stoodFor = _items.Where(i => i.StandsForMoment).Select(i => i.MomentId).ToHashSet();
            var extras = found.Where(i => i.MomentId is null || !stoodFor.Contains(i.MomentId)).ToList();
            var at = _items.FindIndex(i => i.Id == opener);
            if (extras.Count == 0 || at < 0) return;
            foreach (var extra in extras) extra.OpenedFrom = opener;
            items = [.. _items];
            items.InsertRange(at + 1, extras);
            _opened.Add(opener);
        }
        await PresentAsync(items, filter, ++_loadVersion, keepPosition: true, whenHidden: null, keep: clicked);
    }

    /// <summary>Selects the chosen items the new list has, in runs (so thousands come back at once).</summary>
    private void SelectAgain(List<MediaSummary> items)
    {
        if (_chosen.Count == 0) return;
        var start = -1;
        for (var i = 0; i <= items.Count; i++)
        {
            var chosen = i < items.Count && _chosen.Contains(items[i].Id);
            if (chosen && start < 0) start = i;
            else if (!chosen && start >= 0)
            {
                Grid.SelectRange(new Microsoft.UI.Xaml.Data.ItemIndexRange(start, (uint)(i - start)));
                start = -1;
            }
        }
        _lastSelection.AddRange(Grid.SelectedItems.OfType<MediaSummary>());
    }

    /// <summary>
    /// The item at the top-left of the visible grid, found by hit-testing (the panel's FirstVisibleIndex isn't
    /// reliable once the grid is grouped by month).
    /// </summary>
    private MediaSummary? FirstVisibleItem()
    {
        if (Grid.ActualWidth <= 0 || XamlRoot is null) return null;
        var origin = Grid.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0));
        for (var y = 8.0; y < Math.Min(Grid.ActualHeight, 600); y += 24)
            foreach (var x in new[] { 24.0, 96.0 })
                foreach (var element in VisualTreeHelper.FindElementsInHostCoordinates(new Windows.Foundation.Point(origin.X + x, origin.Y + y), Grid))
                    if (element is GridViewItem container && Grid.ItemFromContainer(container) is MediaSummary item) return item;
        return null;
    }

    private void UpdateCurrentDate()
    {
        var first = FirstVisibleItem();
        if (first is not null) _topId = first.Id;
        CurrentDate.Text = !Flat && first is { } item ? item.TakenLocal.ToString("MMMM yyyy", CultureInfo.CurrentCulture) : "";
        if (!Flat && first is { } top) UpdateCurrentJump(_items.IndexOf(top));
    }

    /// <summary>Not in date order: an album's own order, or <see cref="GroupMode.None"/>.</summary>
    private bool Flat => AlbumId is not null || Grouping == GroupMode.None;

    // ---------- Opening the viewer ----------

    private void OnTileDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (((FrameworkElement)sender).Tag is TileState state)
        {
            RestorePreviousSelection();
            Open(state.Item);
            e.Handled = true;
        }
    }

    private void OnTileRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if (sender is not FrameworkElement tile || tile.Tag is not TileState state) return;
        // Acting on a multi-selection that includes this tile; otherwise just this item.
        var ids = Grid.SelectedItems.Contains(state.Item) && Grid.SelectedItems.Count > 1 ? SelectedIds() : [state.Item.Id];
        var menu = new MenuFlyout();
        if (ids.Count == 1)
            menu.Items.Add(MenuItem("Open", Symbol.OpenFile, () => Open(state.Item)));
        menu.Items.Add(RateMenu(ids));
        menu.Items.Add(UtilityMenu(ids));
        // On a person's page: this photo for their picture; or these aren't them (and, if wanted, who they are).
        if (_baseFilter?.PersonId is { } personId)
        {
            menu.Items.Add(new MenuFlyoutSeparator());
            if (ids.Count == 1) menu.Items.Add(NotThisPerson.CoverMenuItem(personId, () => ids));
            NotThisPerson.AddMenuItems(menu.Items, XamlRoot, personId, () => ids, () => _ = ReloadAsync(keepPosition: true));
            menu.Items.Add(new MenuFlyoutSeparator());
        }
        if (ids.Count > 1) menu.Items.Add(MenuItem("Show their track on the map", Symbol.Directions, () => ShowTrack(ids)));
        if (ids.Count == 1 && !ShowsWholeTimeline)
        {
            var reveal = MenuItem("Show in timeline", Symbol.Pictures, () => App.MainWindow.ShowInTimeline(state.Item.Id, this));
            reveal.Icon = new FontIcon { Glyph = "" }; // as Photos in the menu
            reveal.KeyboardAcceleratorTextOverride = "T";
            menu.Items.Add(reveal);
        }
        if (ids.Count == 1 && _baseFilter?.MomentId is null && state.Item.MomentId is { } moment && S.Media.GetMomentSize(moment) is var size and > 1)
        {
            var showMoment = MenuItem($"Show the moment ({size:N0} photos)", Symbol.Pictures, () => App.MainWindow.ShowMoment(state.Item.Id));
            showMoment.Icon = new FontIcon { Glyph = "" };
            ToolTipService.SetToolTip(showMoment, "The similar photos taken one after another with this one");
            menu.Items.Add(showMoment);
        }
        var copy = MenuItem(ids.Count == 1 ? "Copy" : $"Copy {ids.Count:N0}", Symbol.Copy, () => _ = Clipboard.CopyAsync(ids));
        copy.KeyboardAcceleratorTextOverride = "Ctrl+C";
        menu.Items.Add(copy);
        menu.Items.Add(Emailing.SubMenu(() => ids));
        var copyPaths = MenuItem(ids.Count == 1 ? "Copy path" : $"Copy {ids.Count:N0} paths", Symbol.Link, () => CopyPaths(ids));
        copyPaths.KeyboardAcceleratorTextOverride = "Ctrl+Shift+C";
        menu.Items.Add(copyPaths);
        if (ids.Count == 1)
            menu.Items.Add(MenuItem("Show in File Explorer", Symbol.Folder, () =>
            {
                if (S.Media.GetPath(state.Item.Id) is { } path) System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{path}\"");
            }));
        var videos = CountVideos(ids);
        if (videos > 0)
        {
            var compress = MenuItem(videos == 1 ? "Compress video…" : $"Compress {videos:N0} videos…", Symbol.Video,
                () => _ = Compressing.QueueAsync(XamlRoot, ids));
            ToolTipService.SetToolTip(compress, "Make them smaller where they are, keeping their date, place and other details");
            menu.Items.Add(compress);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        menu.Items.Add(MenuItem(ids.Count == 1 ? "Delete" : $"Delete {ids.Count:N0}", Symbol.Delete, () => _ = DeleteAsync(ids)));
        menu.ShowAt(tile, e.GetPosition(tile));
        e.Handled = true;
    }

    /// <summary>Rate ▸ ★★★★★ … ★, Clear rating, with the current stars ticked (the keys 1–5 and 0 do the same).</summary>
    private MenuFlyoutSubItem RateMenu(IReadOnlyList<long> ids)
    {
        var chosen = ids.ToHashSet();
        var ratings = _items.Where(i => chosen.Contains(i.Id)).Select(i => i.Rating).Distinct().ToList();
        var menu = new MenuFlyoutSubItem { Text = "Rate", Icon = new SymbolIcon(Symbol.Favorite) };
        for (var stars = 5; stars >= 1; stars--)
        {
            var value = stars;
            var item = new RadioMenuFlyoutItem
            {
                Text = Format.Stars(stars),
                GroupName = "Rating",
                IsChecked = ratings is [var only] && only == stars,
                KeyboardAcceleratorTextOverride = stars.ToString(CultureInfo.InvariantCulture),
            };
            item.Click += (_, _) => Rate(ids, value);
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var clear = MenuItem("Clear rating", Symbol.Clear, () => Rate(ids, 0));
        clear.KeyboardAcceleratorTextOverride = "0";
        clear.IsEnabled = ratings.Any(r => r > 0);
        menu.Items.Add(clear);
        return menu;
    }

    /// <summary>
    /// Utility shot ▸ yes (left out of the timeline), no, Let the app decide, with the current state ticked: the same
    /// choice as the selection bar's Utility shots button and the viewer's checkbox.
    /// </summary>
    private MenuFlyoutSubItem UtilityMenu(IReadOnlyList<long> ids)
    {
        var (utility, chosen) = S.Media.GetUtilityState(ids);
        var one = ids.Count == 1;
        var menu = new MenuFlyoutSubItem { Text = one ? "Utility shot" : "Utility shots", Icon = new SymbolIcon(Symbol.Document) };
        foreach (var (text, value, isChecked) in new[]
        {
            (one ? "Utility shot: leave out of the timeline" : "Utility shots: leave out of the timeline", true, utility == ids.Count),
            (one ? "Not a utility shot: show in the timeline" : "Not utility shots: show in the timeline", false, utility == 0),
        })
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "Utility", IsChecked = isChecked };
            item.Click += (_, _) => MarkUtility(ids, value);
            menu.Items.Add(item);
        }
        menu.Items.Add(new MenuFlyoutSeparator());
        var auto = MenuItem("Let the app decide", Symbol.Refresh, () => MarkUtility(ids, null));
        auto.IsEnabled = chosen > 0;
        menu.Items.Add(auto);
        return menu;
    }

    /// <summary>
    /// Sets (or with 0 clears) the stars of these items. The tiles show them at once; the list is loaded again only
    /// when it's filtered by rating, so items can come and go.
    /// </summary>
    private void Rate(IReadOnlyCollection<long> ids, int rating)
    {
        if (ids.Count == 0) return;
        S.Media.SetRating(ids, rating);
        App.MainWindow.ShowStatus(rating > 0
            ? ids.Count == 1 ? $"Rated {Format.Stars(rating)}" : $"Rated {ids.Count:N0} items {Format.Stars(rating)}"
            : ids.Count == 1 ? "Rating cleared" : $"Cleared the rating of {ids.Count:N0} items");
        // Filtered by rating, or showing the best of each moment (the highest rated): items can come and go.
        // Stars decide what's shown (and, as they count as quality, where it comes best first): load it again.
        if (EffectiveFilter is { MinRating: > 0 } or { OnePerMoment: true } or { MinQuality: not null } or { Order: MediaOrder.BestLooking })
        {
            _ = ReloadAsync(keepPosition: true);
            return;
        }
        var chosen = ids.ToHashSet();
        foreach (var item in _items)
            if (chosen.Contains(item.Id)) item.Rating = rating;
        if (Grid.ItemsPanelRoot is not { } panel) return;
        foreach (var child in panel.Children)
            if (child is SelectorItem { Content: MediaSummary shown, ContentTemplateRoot: Grid root } && chosen.Contains(shown.Id))
                ShowStars(root, rating);
    }

    /// <summary>The tile's stars (its only text directly on the tile).</summary>
    private static void ShowStars(Grid root, int rating)
    {
        if (root.Children.OfType<TextBlock>().FirstOrDefault() is not { } stars) return;
        stars.Text = Format.Stars(rating);
        stars.Visibility = Format.HasRating(rating);
    }

    private static bool IsDown(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    /// <summary>0–5 on the number row or the keypad, without Ctrl or Alt: the stars to give the selection.</summary>
    private static int? RatingKey(VirtualKey key)
    {
        if (IsDown(VirtualKey.Control) || IsDown(VirtualKey.Menu)) return null;
        return key switch
        {
            >= VirtualKey.Number0 and <= VirtualKey.Number5 => key - VirtualKey.Number0,
            >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad5 => key - VirtualKey.NumberPad0,
            _ => null,
        };
    }

    private static MenuFlyoutItem MenuItem(string text, Symbol icon, Action action)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new SymbolIcon(icon) };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>Dragged out of the app (into PowerPoint, a chat, a folder…), photos and videos go as files; in an album, dragging also reorders it.</summary>
    private void OnDragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var ids = e.Items.OfType<MediaSummary>().Select(i => i.Id).ToList();
        if (ids.Count == 0) return;
        Handoff.OfferLater(e.Data, ids);
    }

    private void OnDragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        if (AlbumId is not { } albumId || _albumOrder is null) return;
        _items = _albumOrder.ToList();
        S.Collections.SetAlbumOrder(albumId, _items.Select(i => i.Id).ToList());
    }

    private void OnCopySelection(object sender, RoutedEventArgs e) => _ = Clipboard.CopyAsync(SelectedIds());

    private void OnCopySelectedPaths(object sender, RoutedEventArgs e) => CopyPaths(SelectedIds());

    private static void CopyPaths(IReadOnlyList<long> ids) => Clipboard.CopyPaths(ids.Select(S.Media.GetPath).OfType<string>().ToList());

    private void OnGridPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter && Grid.SelectedItem is MediaSummary item)
        {
            Open(item);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.T && Grid.SelectedItems.Count == 1 && Grid.SelectedItem is MediaSummary shown && !IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Menu))
        {
            App.MainWindow.ShowInTimeline(shown.Id, this);
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.C && Grid.SelectedItems.Count > 0 && IsDown(VirtualKey.Control) && !IsDown(VirtualKey.Menu))
        {
            if (IsDown(VirtualKey.Shift)) CopyPaths(SelectedIds());
            else _ = Clipboard.CopyAsync(SelectedIds());
            e.Handled = true;
        }
        else if (e.Key == VirtualKey.Delete && Grid.SelectedItems.Count > 0)
        {
            _ = DeleteAsync(SelectedIds());
            e.Handled = true;
        }
        else if (Grid.SelectedItems.Count > 0 && RatingKey(e.Key) is { } rating)
        {
            Rate(SelectedIds(), rating);
            e.Handled = true;
        }
    }

    private void OnDeleteSelection(object sender, RoutedEventArgs e) => _ = DeleteAsync(SelectedIds());

    /// <summary>
    /// Deletes items (to the Recycle Bin), keeping the view where it was and selecting the next item, so Delete can
    /// be pressed again to go on weeding.
    /// </summary>
    private async Task DeleteAsync(IReadOnlyList<long> ids)
    {
        var gone = (await Deletion.DeleteAsync(XamlRoot, ids)).ToHashSet();
        if (gone.Count == 0) return;
        var last = _items.FindLastIndex(i => gone.Contains(i.Id));
        var next = _items.Skip(last + 1).FirstOrDefault(i => !gone.Contains(i.Id)) ?? _items.Take(last).LastOrDefault(i => !gone.Contains(i.Id));
        await ReloadAsync(keepPosition: true); // a neighbour where the deleted photo was
        if (next is not null && _items.FirstOrDefault(i => i.Id == next.Id) is { } again)
        {
            Grid.SelectedItems.Clear();
            Grid.SelectedItem = again;
            if (Grid.ContainerFromItem(again) is Control tile) tile.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>Opens the viewer on an item by id (the map's markers); falls back to showing just that item.</summary>
    public void OpenItem(long id)
    {
        if (_items.FirstOrDefault(i => i.Id == id) is { } item)
        {
            Open(item);
            return;
        }
        var single = S.Media.Query(new MediaFilter { IncludeScreenshots = true }).Where(i => i.Id == id).ToList();
        if (single.Count == 1) App.MainWindow.OpenViewer(single, 0, (_, _) => { }, this);
    }

    private void Open(MediaSummary item)
    {
        var index = _items.IndexOf(item);
        if (index >= 0) App.MainWindow.OpenViewer(_items, index, OnViewerClosed, this);
    }

    private void RestorePreviousSelection()
    {
        if (_previousSelection.Count == 0) return;
        _restoringSelection = true;
        try
        {
            Grid.SelectedItems.Clear();
            foreach (var item in _previousSelection) Grid.SelectedItems.Add(item);
            _lastSelection.Clear();
            _lastSelection.AddRange(_previousSelection);
        }
        finally
        {
            _restoringSelection = false;
        }
    }

    private void OnViewerClosed(int index, bool changed)
    {
        // Keep the selection as it was; just bring the last viewed photo into view.
        if (changed)
            _ = ReloadAsync(keepPosition: true);
        else if (index >= 0 && index < _items.Count)
            Grid.ScrollIntoView(_items[index]);
        Grid.Focus(FocusState.Programmatic);
    }

    // ---------- People filter ----------

    private readonly HashSet<long> _people = [];
    private List<Pages.PersonTile>? _allPeople;
    private bool _settingPeople;

    /// <summary>Named people, most photos first (loaded the first time the list opens).</summary>
    private async void OnPeopleFlyoutOpening(object? sender, object e)
    {
        _allPeople ??= (await Task.Run(() => S.People.GetPeople()))
            .Where(p => p.Name is not null).OrderByDescending(p => p.Count).Select(p => new Pages.PersonTile(p)).ToList();
        ShowPeople();
    }

    private void OnPeopleSearchChanged(object sender, TextChangedEventArgs e) => ShowPeople();

    private void ShowPeople()
    {
        if (_allPeople is null) return;
        var text = PeopleSearch.Text.Trim();
        var shown = _allPeople.Where(p => text.Length == 0 || p.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(p => _people.Contains(p.Row.Id)).ToList(); // the chosen ones stay at the top
        _settingPeople = true;
        try
        {
            PeopleList.ItemsSource = shown;
            PeopleList.UpdateLayout();
            foreach (var tile in shown.Where(p => _people.Contains(p.Row.Id))) PeopleList.SelectedItems.Add(tile);
        }
        finally
        {
            _settingPeople = false;
        }
    }

    private void OnPeopleContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is Pages.PersonTile tile) _ = tile.EnsureCoverAsync();
    }

    private void OnPeopleSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingPeople) return;
        foreach (var tile in e.AddedItems.OfType<Pages.PersonTile>()) _people.Add(tile.Row.Id);
        foreach (var tile in e.RemovedItems.OfType<Pages.PersonTile>()) _people.Remove(tile.Row.Id);
        PeopleChanged();
    }

    private void OnClearPeople(object sender, RoutedEventArgs e)
    {
        _people.Clear();
        PeopleFlyout.Hide();
        PeopleChanged();
    }

    private void PeopleChanged(bool keepInView = true)
    {
        var names = _allPeople?.Where(p => _people.Contains(p.Row.Id)).Select(p => p.Name).ToList()
                    ?? _people.Select(id => S.People.Get(id)?.DisplayName).OfType<string>().ToList();
        PeopleText.Text = names.Count switch { 0 => "Anyone", 1 => names[0], _ => $"{names[0]} + {names.Count - 1}" };
        if (_loaded) _ = ReloadAsync(keepInView, keepInView ? HiddenByFilters : null);
    }

    // ---------- Filters and selection ----------

    private const string HiddenByFilters = "The selected photo is hidden by these filters (it's selected again when they show it)";

    private bool _settingScreenshots;

    private void OnFilterChanged(object sender, RoutedEventArgs e)
    {
        if (!_initialized || _settingScreenshots) return; // boxes report their first choice while XAML initializes
        if (ReferenceEquals(sender, QualityLevels))
        {
            var level = Math.Max(0, QualityLevels.SelectedIndex);
            if (level == _level) return; // the same (the choices shown for the first time)
            MomentsFollow(level);
            _level = level;
        }
        else if (ReferenceEquals(sender, MomentsToggle)) _momentsWithQuality = false; // chosen by hand: it stays
        ShowQualityChoice();
        if (_loaded) _ = ReloadAsync(keepPosition: true, HiddenByFilters);
    }

    private int _level; // the quality level chosen
    private bool _momentsWithQuality; // one per moment turned on by choosing a level, not by hand

    /// <summary>
    /// Choosing how good turns on one per moment (a burst's shots look alike, so they'd all pass); going back to any
    /// quality turns it off again, unless it was turned on by hand.
    /// </summary>
    private void MomentsFollow(int level)
    {
        if (_level == 0 && level > 0 && OffersMoments && MomentsToggle.IsChecked != true)
        {
            MomentsToggle.IsChecked = true;
            _momentsWithQuality = true;
        }
        else if (level == 0 && _momentsWithQuality)
        {
            MomentsToggle.IsChecked = false;
            _momentsWithQuality = false;
        }
    }

    /// <summary>The quality button's text: what's chosen in it, e.g. "Best photos · one per moment".</summary>
    private void ShowQualityChoice()
    {
        var parts = new List<string>();
        if (QualityLevels.SelectedIndex is >= 1 and <= 3 and var level)
            parts.Add(level switch { 1 => "Good photos", 2 => "Great photos", _ => "Best photos" });
        if (RatingBox.SelectedIndex > 0 && RatingBox.SelectedItem is string stars) parts.Add(stars);
        if (OffersMoments && MomentsToggle.IsChecked == true) parts.Add("one per moment");
        if (BestFirst) parts.Add("best first");
        var text = parts.Count == 0 ? "Any quality" : string.Join(" · ", parts);
        QualityText.Text = char.ToUpperInvariant(text[0]) + text[1..];
    }

    /// <summary>The tile's selection overlay (accent border, tint and check) — stronger than the default highlight.</summary>
    private static void SetSelectedVisual(Grid root, bool selected) =>
        root.Children[^1].Visibility = selected ? Visibility.Visible : Visibility.Collapsed;

    private void UpdateSelectedVisuals(IEnumerable<object> items, bool selected)
    {
        foreach (var item in items)
            if (Grid.ContainerFromItem(item) is SelectorItem { ContentTemplateRoot: Grid root })
                SetSelectedVisual(root, selected);
    }

    private List<long> SelectedIds() => Grid.SelectedItems.OfType<MediaSummary>().Select(i => i.Id).ToList();

    // Selection before the most recent change: a double-click's first click replaces the selection, and the
    // double-tap handler puts it back so opening a photo never loses what you had selected.
    private readonly List<MediaSummary> _lastSelection = [];
    private readonly List<MediaSummary> _previousSelection = [];
    private bool _restoringSelection;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSelectedVisuals(e.AddedItems, selected: true);
        UpdateSelectedVisuals(e.RemovedItems, selected: false);
        ShowGapButtons();
        if (!_reloading)
        {
            if (!_restoringSelection)
            {
                _previousSelection.Clear();
                _previousSelection.AddRange(_lastSelection);
                _lastSelection.Clear();
                _lastSelection.AddRange(Grid.SelectedItems.OfType<MediaSummary>());
            }
            _chosen.Clear();
            _chosen.UnionWith(SelectedIds());
            _standIn = null;
        }
        var count = Grid.SelectedItems.Count;
        var multi = count > 1;
        SelectionBar.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;
        FilterBar.Visibility = multi || !_showFilterBar ? Visibility.Collapsed : Visibility.Visible;
        ShowCount();
        CompressButton.Visibility = multi && Grid.SelectedItems.OfType<MediaSummary>().Any(i => i.Kind == PhotoGallery.Core.Media.MediaKind.Video)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnClearSelection(object sender, RoutedEventArgs e) => Grid.SelectedItems.Clear();

    private async void OnAlbumMenuOpening(object sender, object e)
    {
        AlbumMenu.Items.Clear();
        var newAlbum = new MenuFlyoutItem { Text = "New album…", Icon = new SymbolIcon(Symbol.Add) };
        newAlbum.Click += async (_, _) =>
        {
            var ids = SelectedIds();
            if (await Dialogs.PromptAsync(XamlRoot, "New album", "Album name", "") is { Length: > 0 } name)
            {
                var albumId = S.Collections.CreateAlbum(name);
                S.Collections.AddToAlbum(albumId, ids);
                App.MainWindow.ShowStatus($"Added {ids.Count:N0} items to “{name}”");
            }
        };
        AlbumMenu.Items.Add(newAlbum);
        var albums = await Task.Run(S.Collections.GetAlbums);
        if (albums.Count > 0) AlbumMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var album in albums)
        {
            var item = new MenuFlyoutItem { Text = album.Name };
            item.Click += (_, _) =>
            {
                var ids = SelectedIds();
                S.Collections.AddToAlbum(album.Id, ids);
                App.MainWindow.ShowStatus($"Added {ids.Count:N0} items to “{album.Name}”");
            };
            AlbumMenu.Items.Add(item);
        }
    }

    /// <summary>On a person's page: the selected photos aren't them.</summary>
    private void OnNotPersonMenuOpening(object sender, object e)
    {
        NotPersonMenu.Items.Clear();
        if (_baseFilter?.PersonId is not { } personId) return;
        NotThisPerson.AddMenuItems(NotPersonMenu.Items, XamlRoot, personId, SelectedIds, () => _ = ReloadAsync(keepPosition: true));
    }

    private void OnUseAsPicture(object sender, RoutedEventArgs e)
    {
        if (_baseFilter?.PersonId is { } personId) _ = NotThisPerson.UseAsPictureAsync(personId, SelectedIds());
    }

    private void OnRemoveFromAlbum(object sender, RoutedEventArgs e)
    {
        if (AlbumId is not { } albumId) return;
        S.Collections.RemoveFromAlbum(albumId, SelectedIds());
        _ = ReloadAsync(keepPosition: true);
    }

    private void OnTagFlyoutOpened(object sender, object e) => TagBox.Focus(FocusState.Programmatic);

    /// <summary>The tags already in use, before anything is typed.</summary>
    private void OnTagBoxGotFocus(object sender, RoutedEventArgs e) => ShowTagSuggestions(TagBox);

    private void OnTagBoxTextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) ShowTagSuggestions(sender);
    }

    private void ShowTagSuggestions(AutoSuggestBox box)
    {
        var names = S.Collections.SuggestTagNames(box.Text);
        box.ItemsSource = names;
        box.IsSuggestionListOpen = names.Count > 0;
    }

    private void OnTagSubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        var name = (args.ChosenSuggestion as string ?? args.QueryText).Trim();
        if (name.Length == 0) return;
        var ids = SelectedIds();
        S.Collections.AddTag(ids, name);
        sender.Text = "";
        TagFlyout.Hide();
        App.MainWindow.ShowStatus($"Tagged {ids.Count:N0} items “{name}”");
    }

    private void OnRateSelection(object sender, RoutedEventArgs e)
    {
        var rating = int.Parse((string)((FrameworkElement)sender).Tag, CultureInfo.InvariantCulture);
        Rate(SelectedIds(), rating);
    }

    private void OnMarkUtility(object sender, RoutedEventArgs e) =>
        MarkUtility(SelectedIds(), (string)((FrameworkElement)sender).Tag switch { "1" => true, "0" => false, _ => (bool?)null });

    /// <summary>
    /// Chosen by hand: utility shots (left out of the timeline, like screenshots), not, or null to let the app decide
    /// again. The list is loaded again, as items may leave it.
    /// </summary>
    private void MarkUtility(IReadOnlyCollection<long> ids, bool? utility)
    {
        if (ids.Count == 0) return;
        S.Media.SetUtilityOverride(ids, utility);
        App.MainWindow.ShowStatus((utility, ids.Count) switch
        {
            (true, 1) => "Marked as a utility shot: it's left out of the timeline",
            (false, 1) => "Marked as not a utility shot: it's shown in the timeline",
            (null, 1) => "The app decides whether it's a utility shot again",
            (true, _) => $"{ids.Count:N0} marked as utility shots",
            (false, _) => $"{ids.Count:N0} marked as not utility shots",
            (null, _) => $"The app decides for {ids.Count:N0} again",
        });
        _ = ReloadAsync(keepPosition: true);
    }

    private void OnTrackSelection(object sender, RoutedEventArgs e) => ShowTrack(SelectedIds());

    private void OnCompressSelection(object sender, RoutedEventArgs e) => _ = Compressing.QueueAsync(XamlRoot, SelectedIds());

    private async void OnChangeDates(object sender, RoutedEventArgs e)
    {
        if (await ChangingDates.ChangeAsync(XamlRoot, SelectedIds()))
            _ = ReloadAsync(keepPosition: true); // they move in the timeline
    }

    private int CountVideos(IReadOnlyCollection<long> ids)
    {
        var chosen = ids as ISet<long> ?? ids.ToHashSet();
        return _items.Count(i => i.Kind == PhotoGallery.Core.Media.MediaKind.Video && chosen.Contains(i.Id));
    }

    /// <summary>The map, showing where these were taken in order.</summary>
    private static void ShowTrack(IReadOnlyList<long> ids) =>
        App.MainWindow.Navigate(typeof(Pages.MapPage), new Pages.TrackRequest(null, null, ids));

    private async void OnRemoveEstimates(object sender, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        var removed = await Task.Run(() => S.Locations.RemoveEstimates(ids));
        App.MainWindow.ShowStatus(removed switch
        {
            0 => "None of these had an approximate location",
            1 => "Removed 1 approximate location",
            _ => $"Removed {removed:N0} approximate locations",
        });
        if (removed > 0) _ = ReloadAsync(keepPosition: true); // they may leave a list of what's on the map
    }

    private async void OnAllowEstimates(object sender, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        var before = await Task.Run(() => S.Locations.AllowEstimates(ids));
        if (before == 0)
        {
            App.MainWindow.ShowStatus("None of these had its approximate location removed");
            return;
        }
        await Task.Run(S.Indexing.EstimateLocations);
        var placed = await Task.Run(() => ids.Count(id => S.Media.Get(id) is { LocationSource: PhotoGallery.Core.Media.LocationSource.Estimated }));
        App.MainWindow.ShowStatus(placed == before
            ? $"Estimated {placed:N0} locations again"
            : $"Estimated {placed:N0} of {before:N0} locations again; the others have no photo taken near enough in time");
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            if (FindDescendant<T>(child) is { } nested) return nested;
        }
        return null;
    }
}
