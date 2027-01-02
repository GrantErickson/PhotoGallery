using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using PhotoGallery.Core.Data;

namespace PhotoGallery.App.Pages;

/// <summary>
/// Finding someone already named while a name is typed: naming someone with a name another person has joins them to
/// that person instead (one name, one person). Used wherever people are named.
/// </summary>
public static class PeopleNames
{
    /// <summary>Everyone with a name, most photos first.</summary>
    public static List<PersonRow> Named() =>
        App.Services.People.GetPeople(includeHidden: true).Where(p => p.Name is not null).OrderByDescending(p => p.Count).ToList();

    /// <summary>The person already called this (ignoring case), if any.</summary>
    public static PersonRow? Match(IEnumerable<PersonRow> named, string text) =>
        text.Length == 0 ? null : named.FirstOrDefault(p => string.Equals(p.Name, text, StringComparison.CurrentCultureIgnoreCase));

    /// <summary>Names to offer as the text is typed: those starting with it first, then those containing it.</summary>
    public static List<string>? Suggest(IEnumerable<PersonRow> named, string text) =>
        text.Length == 0
            ? null
            : named.Where(p => p.Name!.Contains(text, StringComparison.CurrentCultureIgnoreCase))
                .OrderBy(p => p.Name!.StartsWith(text, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
                .ThenByDescending(p => p.Count)
                .Take(10)
                .Select(p => p.Name!)
                .ToList();

    public static string Photos(long count) => count == 1 ? "1 photo" : $"{count:N0} photos";
}

public sealed class PersonTile(PersonRow row) : Observable
{
    private ImageSource? _cover;
    private bool _loading;

    public PersonRow Row { get; private set; } = row;
    public string Name => Row.DisplayName;
    public double NameOpacity => Row.Name is null ? 0.6 : 1;
    /// <summary>With people ordered by their recent photos: what those are called, "in the last year".</summary>
    public string? RecentWords { get; init; }
    public string CountText => PeopleNames.Photos(Row.Count) + (RecentWords is not null && Row.Recent > 0 ? $"\n{Row.Recent:N0} {RecentWords}" : "");
    /// <summary>The same, under a name that doesn't clash with the gallery's own CountText element (x:Bind in its people filter).</summary>
    public string PhotoCountText => CountText;

    public ImageSource? Cover
    {
        get => _cover;
        private set
        {
            _cover = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(NoCover));
        }
    }

    public Visibility NoCover => _cover is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Their picture was chosen anew: drops the one shown and makes it again.</summary>
    public void RenewCover()
    {
        _loading = false;
        Cover = null;
        _ = EnsureCoverAsync();
    }

    public void Update(PersonRow row)
    {
        var newCover = row.CoverMediaId != Row.CoverMediaId && _cover is not null;
        Row = row;
        if (newCover) RenewCover();
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(NameOpacity));
        OnPropertyChanged(nameof(CountText));
    }

    public async Task EnsureCoverAsync()
    {
        if (_cover is not null || _loading || Row.CoverMediaId is not { } id) return;
        _loading = true;
        var personId = Row.Id;
        // Made before: shown at once, without asking the library which photo to use.
        if (App.Services.Faces.TryGetCached(personId, out var made) && made is not null)
        {
            // Not from the image cache: the file is written again when their picture changes.
            Cover = new BitmapImage(new Uri(made)) { DecodePixelWidth = 300, CreateOptions = BitmapCreateOptions.IgnoreImageCache };
            return;
        }
        var path = await Task.Run(async () =>
        {
            // Their face as OneDrive found it (or the clearest face among a few photos); otherwise the cover photo's thumbnail.
            var candidates = App.Services.People.GetCoverCandidates(personId, 8)
                .Select(c => (c.MediaId, Path: App.Services.Media.GetPath(c.MediaId), c.Box))
                .Where(c => c.Path is not null)
                .Select(c => (c.MediaId, c.Path!, c.Box));
            if (await App.Services.Faces.GetOrCreateAsync(personId, candidates) is { } face) return face;
            return App.Services.Media.GetPath(id) is { } source ? await App.Services.Thumbnails.GetOrCreateAsync(id, source) : null;
        });
        if (path is not null) Cover = new BitmapImage(new Uri(path)) { DecodePixelWidth = 300, CreateOptions = BitmapCreateOptions.IgnoreImageCache };
    }
}

/// <summary>
/// People recognised by OneDrive; click for their photos, right-click to name, join to someone or set aside. Names and
/// joins go to OneDrive too; setting aside ("set aside", "not someone I know") isn't sent there.
/// </summary>
public sealed partial class PeoplePage : Page
{
    private List<PersonTile> _all = [];

    private bool _stale, _settingOrder;

    public PeoplePage()
    {
        InitializeComponent();
        _settingOrder = true;
        OrderBox.SelectedIndex = Math.Clamp(App.Services.Settings.ReviewOrder, 0, 2);
        _settingOrder = false;
        NavigationCacheMode = NavigationCacheMode.Required; // keep the scroll position when coming back from a person
        NotThisPerson.PictureChanged += id => DispatcherQueue?.TryEnqueue(() => _all.FirstOrDefault(t => t.Row.Id == id)?.RenewCover());
        // New people, names or face boxes from OneDrive: rebuild the tiles (and their avatars) now or when next shown.
        App.Services.CloudSync.Completed += () => DispatcherQueue?.TryEnqueue(() =>
        {
            if (IsLoaded) _ = LoadAsync();
            else _stale = true;
        });
    }

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        if (_all.Count == 0 || _stale)
        {
            _stale = false;
            await LoadAsync();
            return;
        }
        // Coming back: refresh names in place (one may have been named on their page, or set aside while reviewing)
        // without losing the scroll position.
        if (OrderBox.SelectedIndex != Math.Clamp(App.Services.Settings.ReviewOrder, 0, 2))
        {
            _settingOrder = true; // changed in Who's this?
            OrderBox.SelectedIndex = Math.Clamp(App.Services.Settings.ReviewOrder, 0, 2);
            _settingOrder = false;
            await LoadAsync();
            return;
        }
        await RefreshAsync();
    }

    /// <summary>
    /// After a change to someone (set aside, named, joined to another): the same tiles with what the library says
    /// now, so the faces already shown stay and the list stays where it was scrolled to.
    /// </summary>
    private async Task RefreshAsync()
    {
        var since = RecentSince();
        var rows = await Task.Run(() => App.Services.People.GetPeople(includeHidden: true, since));
        var byId = rows.ToDictionary(r => r.Id);
        _all.RemoveAll(t => !byId.ContainsKey(t.Row.Id)); // joined to someone
        foreach (var tile in _all) tile.Update(byId[tile.Row.Id]);
        ApplyFilter(keepScroll: true);
    }

    private async Task LoadAsync()
    {
        var since = RecentSince();
        var words = OrderBox.SelectedIndex switch { 1 => "in the last year", 2 => "in the last 3 months", _ => null };
        var rows = await Task.Run(() => App.Services.People.GetPeople(includeHidden: true, since));
        _all = rows.Select(r => new PersonTile(r) { RecentWords = words }).ToList();
        ApplyFilter();
    }

    /// <summary>With people ordered by their recent photos: the date those are counted from (as photos' dates are kept).</summary>
    private long? RecentSince() => OrderBox.SelectedIndex switch
    {
        1 => PeopleRepository.LocalSeconds(DateTime.Now.AddYears(-1)),
        2 => PeopleRepository.LocalSeconds(DateTime.Now.AddMonths(-3)),
        _ => null,
    };

    private async void OnOrderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_settingOrder) return;
        App.Services.Settings.ReviewOrder = OrderBox.SelectedIndex;
        App.Services.SaveSettings();
        await LoadAsync();
    }

    /// <summary>Which people the Show box asks for: named and unnamed, or those set aside.</summary>
    private bool Shown(PersonRow row) => ShowBox.SelectedIndex switch
    {
        1 => row.Name is null && !row.NotTagged && !row.Hidden && !row.Later,
        2 => (row.NotTagged || row.Later) && !row.Hidden,
        3 => row.Hidden,
        _ => !row.NotTagged && !row.Hidden && !row.Later,
    };

    private void ApplyFilter(bool keepScroll = false)
    {
        var text = FilterBox.Text.Trim();
        var includeFew = FewBox.IsChecked == true || ShowBox.SelectedIndex > 1;
        var visible = _all.Where(p => Shown(p.Row) && (includeFew || p.Row.Count > 1 || p.Row.Name is not null) &&
                                      (text.Length == 0 || p.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase))).ToList();
        // Unchanged, or only some gone (names updated in place, someone set aside): keep the list, and with it the
        // scroll position and the faces already shown.
        if (keepScroll && People.ItemsSource is System.Collections.ObjectModel.ObservableCollection<PersonTile> shown)
        {
            var stay = visible.ToHashSet();
            for (var i = shown.Count - 1; i >= 0; i--)
                if (!stay.Contains(shown[i])) shown.RemoveAt(i);
            if (!shown.SequenceEqual(visible)) People.ItemsSource = new System.Collections.ObjectModel.ObservableCollection<PersonTile>(visible);
        }
        else People.ItemsSource = new System.Collections.ObjectModel.ObservableCollection<PersonTile>(visible);
        EmptyText.Visibility = _all.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var toReview = _all.Count(p => p.Row.Name is null && !p.Row.Hidden && !p.Row.NotTagged && !p.Row.Later);
        WhoText.Text = toReview > 0 ? $"Who's this? ({toReview:N0})" : "Who's this?";
        SubtitleText.Text = _all.Count == 0 ? ""
            : ShowBox.SelectedIndex switch
            {
                1 => $"{(visible.Count == 1 ? "1 person" : $"{visible.Count:N0} people")} nobody has named yet. Right-click to name, join or set aside; Who's this? goes through them one at a time.",
                2 => $"{(visible.Count == 1 ? "1 person" : $"{visible.Count:N0} people")} set aside, with no name. They stay out of Who's this?, even when they're in new photos. Right-click to name one, or to look at one again in Who's this?.",
                3 => $"{visible.Count:N0} people you don't know. Right-click to show them again.",
                _ => $"{visible.Count:N0} people recognised by OneDrive, with the names given there or here. Right-click to name, join or set aside; names and joins go to OneDrive too.",
            };
    }

    private void OnFilterChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args) => ApplyFilter();

    private void OnFilterClick(object sender, RoutedEventArgs e) => ApplyFilter();

    private void OnShowChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_all.Count > 0) ApplyFilter();
    }

    private void OnWho(object sender, RoutedEventArgs e) => App.MainWindow.Navigate(typeof(WhoPage), null);

    private void OnTileLoaded(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is PersonTile tile) _ = tile.EnsureCoverAsync();
    }

    private void OnPersonClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PersonTile tile) Open(tile.Row);
    }

    public static void Open(PersonRow person) =>
        App.MainWindow.Navigate(typeof(GalleryPage), new GalleryRequest(person.DisplayName,
            new MediaFilter { PersonId = person.Id, IncludeScreenshots = true },
            person.Count == 1 ? "1 photo" : $"{person.Count:N0} photos", PersonId: person.Id, Section: "people"));

    private void OnPersonRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not PersonTile tile) return;
        var menu = new MenuFlyout();
        var name = new MenuFlyoutItem { Text = tile.Row.Name is null ? "Name…" : "Rename…", Icon = new SymbolIcon(Symbol.Rename) };
        name.Click += async (_, _) =>
        {
            if (await NameAsync(XamlRoot, tile.Row) is not { } updated) return;
            await RefreshAsync(); // named, or joined to someone
        };
        var merge = new MenuFlyoutItem { Text = "Same person as…", Icon = new SymbolIcon(Symbol.People) };
        merge.Click += async (_, _) =>
        {
            if (await MergeAsync(tile.Row)) await RefreshAsync();
        };
        menu.Items.Add(name);
        menu.Items.Add(merge);
        menu.Items.Add(new MenuFlyoutSeparator());
        if (tile.Row.Name is null && !tile.Row.Hidden)
        {
            var aside = tile.Row.Later || tile.Row.NotTagged;
            var later = new MenuFlyoutItem
            {
                Text = aside ? "Look at again in Who's this?" : "Set aside",
                Icon = new FontIcon { Glyph = aside ? "\uE8FA" : "\uE823" },
            };
            later.Click += async (_, _) =>
            {
                App.Services.People.SetLater(tile.Row.Id, !aside); // no name; back in Who's this? only when asked here
                if (aside) App.Services.People.SetNotTagged(tile.Row.Id, false);
                await RefreshAsync();
            };
            menu.Items.Add(later);
        }
        var hide = new MenuFlyoutItem
        {
            Text = tile.Row.Hidden ? "Show again" : "Not someone I know",
            Icon = new SymbolIcon(tile.Row.Hidden ? Symbol.View : Symbol.Remove),
        };
        hide.Click += async (_, _) =>
        {
            App.Services.People.SetHidden(tile.Row.Id, !tile.Row.Hidden);
            if (!tile.Row.Hidden) App.Services.People.SetNotTagged(tile.Row.Id, false);
            await RefreshAsync();
        };
        menu.Items.Add(hide);
        menu.ShowAt((FrameworkElement)sender, e.GetPosition((UIElement)sender));
        e.Handled = true;
    }

    /// <summary>
    /// Asks who someone is, as Who's this? does: a new name names them (here and in OneDrive); someone already named,
    /// offered as you type, joins these photos to theirs instead (here and in OneDrive), and the button says so, with
    /// their face. Returns the person as they are now (after a join, the one joined to), or null if cancelled.
    /// </summary>
    public static async Task<PersonRow?> NameAsync(XamlRoot root, PersonRow person)
    {
        var named = (await Task.Run(PeopleNames.Named)).Where(p => p.Id != person.Id).ToList();
        var box = new AutoSuggestBox
        {
            Text = person.Name ?? "",
            PlaceholderText = "Their name, or someone you've named",
            QueryIcon = new SymbolIcon(Symbol.Contact),
            Width = 360,
        };
        var face = new Image { Stretch = Stretch.UniformToFill };
        var faceFrame = new Border
        {
            Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Child = face, Visibility = Visibility.Collapsed,
            Background = Application.Current.Resources["ControlAltFillColorSecondaryBrush"] as Brush,
        };
        var note = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MaxWidth = 300, VerticalAlignment = VerticalAlignment.Center,
            Style = Application.Current.Resources["CaptionTextBlockStyle"] as Style,
            Foreground = Application.Current.Resources["TextFillColorSecondaryBrush"] as Brush,
        };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = person.Name is null ? "Who is this?" : "Rename person",
            Content = new StackPanel
            {
                Spacing = 12,
                Children = { box, new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Children = { faceFrame, note } } },
            },
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseOnEscape();

        long? shown = null;
        async void Update()
        {
            var text = box.Text.Trim();
            var match = PeopleNames.Match(named, text);
            dialog.IsPrimaryButtonEnabled = match is not null || (text != (person.Name ?? "") && (text.Length > 0 || person.Name is not null));
            dialog.PrimaryButtonText = match is not null ? $"Join to {match.Name}"
                : text.Length == 0 && person.Name is not null ? "Remove the name"
                : person.Name is null ? "Name" : "Rename";
            note.Text = match is not null
                ? $"{match.Name} is already someone ({PeopleNames.Photos(match.Count)}). These photos will be joined to theirs, here and in OneDrive. OneDrive can't undo that."
                : "A new name names them here and in OneDrive. Type someone you've named to join these photos to theirs.";
            faceFrame.Visibility = match is null ? Visibility.Collapsed : Visibility.Visible;
            if (match is null)
            {
                shown = null;
                return;
            }
            if (shown == match.Id) return;
            shown = match.Id;
            face.Source = null;
            var tile = new PersonTile(match);
            await tile.EnsureCoverAsync();
            if (shown == match.Id) face.Source = tile.Cover;
        }

        var accepted = false;
        box.TextChanged += (sender, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) sender.ItemsSource = PeopleNames.Suggest(named, sender.Text.Trim());
            Update();
        };
        box.QuerySubmitted += (sender, args) =>
        {
            // Choosing someone from the list only fills in their name; the button then says who they'd be joined to.
            if (args.ChosenSuggestion is string chosen)
            {
                sender.Text = chosen;
                return;
            }
            if (!dialog.IsPrimaryButtonEnabled) return;
            accepted = true;
            dialog.Hide();
        };
        dialog.Opened += (_, _) => box.Focus(FocusState.Programmatic);
        Update();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary && !accepted) return null;

        var name = box.Text.Trim();
        if (PeopleNames.Match(named, name) is { } other)
        {
            await Task.Run(() => App.Services.People.Merge(person.Id, other.Id));
            App.MainWindow.ShowStatus($"Joined to {other.Name}");
            return App.Services.People.Get(other.Id);
        }
        await Task.Run(() => App.Services.People.Rename(person.Id, name));
        return App.Services.People.Get(person.Id);
    }

    private async Task<bool> MergeAsync(PersonRow source)
    {
        var named = _all.Where(p => p.Row.Id != source.Id && p.Row.Name is not null).OrderBy(p => p.Name).ToList();
        if (named.Count == 0)
        {
            App.MainWindow.ShowStatus("Name the other person first, then merge into them.");
            return false;
        }
        var box = new ComboBox { ItemsSource = named.Select(p => p.Name).ToList(), SelectedIndex = 0, MinWidth = 280 };
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Same person as…",
            Content = new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock { Text = "OneDrive sometimes splits one person into several. Their photos will be joined, here and in OneDrive (OneDrive can't undo that).", TextWrapping = TextWrapping.Wrap },
                    box,
                },
            },
            PrimaryButtonText = "Merge",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseOnEscape();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || box.SelectedIndex < 0) return false;
        var target = named[box.SelectedIndex].Row;
        await Task.Run(() => App.Services.People.Merge(source.Id, target.Id));
        App.MainWindow.ShowStatus($"Merged into {target.DisplayName}");
        return true;
    }
}
