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
        var not = new MenuFlyoutItem { Text = name is null ? "Not this person" : $"Not {name}", Icon = new SymbolIcon(Symbol.BlockContact) };
        not.Click += async (_, _) => { if (await RejectAsync(root, personId, mediaIds(), askWho: false)) done(); };
        var actually = new MenuFlyoutItem { Text = "It's actually…", Icon = new SymbolIcon(Symbol.Switch) };
        actually.Click += async (_, _) => { if (await RejectAsync(root, personId, mediaIds(), askWho: true)) done(); };
        items.Add(not);
        items.Add(actually);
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
        App.Services.Faces.Forget(actual is null ? [personId] : [personId, actual.Id]);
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
