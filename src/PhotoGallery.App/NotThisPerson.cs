using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoGallery.App.Pages;
using PhotoGallery.Core.Data;

namespace PhotoGallery.App;

/// <summary>
/// "Not this person": takes photos off someone they were wrongly put with (by OneDrive's face grouping), optionally
/// saying who it really is. Offered on a person's page (for the selection), on a name in the viewer, and on a face in
/// Who's this?. Kept here so a later read from OneDrive doesn't undo it, and sent to OneDrive too.
/// </summary>
public static class NotThisPerson
{
    /// <summary>The two choices, for a menu: "Not {name}" and "It's actually…". <paramref name="done"/> runs after a change.</summary>
    public static void AddMenuItems(IList<MenuFlyoutItemBase> items, XamlRoot root, long personId, Func<IReadOnlyCollection<long>> mediaIds, Action done)
    {
        var name = App.Services.People.Get(personId)?.Name;
        var count = mediaIds().Count;
        var these = count > 1 ? $" ({count:N0} photos)" : "";
        var not = new MenuFlyoutItem { Text = (name is null ? "Not this person" : $"Not {name}") + these, Icon = new SymbolIcon(Symbol.BlockContact) };
        not.Click += async (_, _) => { if (await RejectAsync(root, personId, mediaIds(), askWho: false)) done(); };
        var actually = new MenuFlyoutItem { Text = count > 1 ? "They're actually…" : "It's actually…", Icon = new SymbolIcon(Symbol.Switch) };
        actually.Click += async (_, _) => { if (await RejectAsync(root, personId, mediaIds(), askWho: true)) done(); };
        items.Add(not);
        items.Add(actually);
    }

    /// <summary>"Use as their picture", for a menu: this photo's face of them becomes the person's picture.</summary>
    public static MenuFlyoutItem CoverMenuItem(long personId, Func<IReadOnlyCollection<long>> mediaIds, Action? done = null)
    {
        var item = new MenuFlyoutItem { Text = "Use as their picture", Icon = new SymbolIcon(Symbol.Contact) };
        item.Click += async (_, _) => { if (await UseAsPictureAsync(personId, mediaIds())) done?.Invoke(); };
        return item;
    }

    /// <summary>Makes the one photo given the person's picture, here and in OneDrive; false if it couldn't be.</summary>
    public static async Task<bool> UseAsPictureAsync(long personId, IReadOnlyCollection<long> mediaIds)
    {
        if (mediaIds.Count != 1)
        {
            App.MainWindow.ShowStatus("Select the one photo to use for their picture.");
            return false;
        }
        var mediaId = mediaIds.First();
        var name = App.Services.People.Get(personId)?.DisplayName ?? "them";
        if (!await Task.Run(() => App.Services.People.SetCover(personId, mediaId)))
        {
            App.MainWindow.ShowStatus($"{name} isn't marked in that photo.");
            return false;
        }
        App.Services.Faces.Forget([personId]); // made again from this photo when next shown
        PictureChanged?.Invoke(personId);
        App.MainWindow.ShowStatus($"That's the picture for {name} now.");
        return true;
    }

    /// <summary>A person's picture was chosen: tiles showing the old one make theirs again.</summary>
    public static event Action<long>? PictureChanged;

    /// <summary>Another computer changed these people or their faces.</summary>
    public static void RaisePictureChanged(IEnumerable<long> people)
    {
        foreach (var id in people) PictureChanged?.Invoke(id);
    }

    /// <summary>Takes the photos off the person (asking who it is instead, with <paramref name="askWho"/>); false if nothing changed.</summary>
    public static async Task<bool> RejectAsync(XamlRoot root, long personId, IReadOnlyCollection<long> mediaIds, bool askWho)
    {
        if (mediaIds.Count == 0)
        {
            App.MainWindow.ShowStatus("Select the photos that aren't them first.");
            return false;
        }
        if (App.Services.People.Get(personId) is not { } person) return false;
        PersonRow? actual = null;
        if (askWho && (actual = await PickAsync(root, person, mediaIds.Count)) is null) return false;
        var changed = await Task.Run(() => App.Services.People.NotThisPerson(personId, mediaIds, actual?.Id));
        if (changed == 0)
        {
            App.MainWindow.ShowStatus($"{person.DisplayName} isn't marked in {(mediaIds.Count == 1 ? "that photo" : "those photos")}.");
            return false;
        }
        // Their face pictures may have been cut from one of these photos.
        long[] theirs = actual is null ? [personId] : [personId, actual.Id];
        App.Services.Faces.Forget(theirs);
        foreach (var id in theirs) PictureChanged?.Invoke(id);
        var photos = changed == 1 ? "1 photo" : $"{changed:N0} photos";
        App.MainWindow.ShowStatus(actual is null
            ? $"{photos} taken off {person.DisplayName}. The photo's details can put them back."
            : $"{photos} moved from {person.DisplayName} to {actual.DisplayName}.");
        return true;
    }

    /// <summary>Asks which named person it really is; null if cancelled.</summary>
    private static async Task<PersonRow?> PickAsync(XamlRoot root, PersonRow person, int photos)
    {
        var named = (await Task.Run(PeopleNames.Named)).Where(p => p.Id != person.Id).ToList();
        if (named.Count == 0)
        {
            App.MainWindow.ShowStatus("Nobody else has a name yet. Name the person it really is first.");
            return null;
        }
        var box = new AutoSuggestBox { PlaceholderText = "Someone you've named", QueryIcon = new SymbolIcon(Symbol.Contact), Width = 360 };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = "Who is it really?",
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = $"{(photos == 1 ? "This photo comes" : $"These {photos:N0} photos come")} off {person.DisplayName} and {(photos == 1 ? "goes" : "go")} to the person you pick, here and in OneDrive.",
                        TextWrapping = TextWrapping.Wrap, MaxWidth = 360,
                    },
                    box,
                },
            },
            PrimaryButtonText = "Move",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            IsPrimaryButtonEnabled = false,
        };
        dialog.CloseOnEscape();
        var accepted = false;
        void Update()
        {
            var match = PeopleNames.Match(named, box.Text.Trim());
            dialog.IsPrimaryButtonEnabled = match is not null;
            dialog.PrimaryButtonText = match is null ? "Move" : $"Move to {match.Name}";
        }
        box.TextChanged += (sender, args) =>
        {
            if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput) sender.ItemsSource = PeopleNames.Suggest(named, sender.Text.Trim());
            Update();
        };
        box.QuerySubmitted += (sender, args) =>
        {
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
        if (await dialog.ShowAsync() != ContentDialogResult.Primary && !accepted) return null;
        return PeopleNames.Match(named, box.Text.Trim());
    }
}
