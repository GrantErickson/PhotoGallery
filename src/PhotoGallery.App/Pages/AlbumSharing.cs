using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;
using Windows.System;

namespace PhotoGallery.App.Pages;

/// <summary>Where an album stands on its way to OneDrive.</summary>
public enum ShareState
{
    /// <summary>Not in OneDrive, and not on its way.</summary>
    NotInOneDrive,
    Going,
    /// <summary>Waiting for the user to connect OneDrive, or to sign in again (the sign-in expired).</summary>
    NeedsSignIn,
    /// <summary>Another open copy of the app does the publishing.</summary>
    OtherCopy,
    /// <summary>OneDrive couldn't be reached; tried again every few minutes.</summary>
    Waiting,
    /// <summary>OneDrive turned it down (deleted there, say): left alone until shared again.</summary>
    Refused,
    InOneDrive,
}

/// <param name="Text">A short line saying so ("" when not in OneDrive).</param>
/// <param name="Detail">What OneDrive said, if anything.</param>
public sealed record AlbumShareStatus(ShareState State, string Text, string? Detail = null)
{
    public bool IsOnItsWay => State is ShareState.Going or ShareState.NeedsSignIn or ShareState.OtherCopy or ShareState.Waiting;
}

/// <summary>
/// An album's Share: puts the album in OneDrive (just this one, even with Settings › Publish to OneDrive › Albums off),
/// then opens it on OneDrive's website, where you choose who can see it. Photo Gallery doesn't share anything itself:
/// from then on it keeps OneDrive's album in step with this one, as publishing does. The album's page, the Albums page
/// and the dialog all say where it stands (<see cref="StatusOf"/>), and the status bar says when it's arrived.
/// </summary>
public static class AlbumSharing
{
    /// <summary>Where the album stands. Reads the database: call it off the UI thread.</summary>
    public static AlbumShareStatus StatusOf(long albumId)
    {
        var s = App.Services;
        if (s.Published.GetPublishedAlbum(albumId) is not null)
            return s.Publishing.AlbumPhotosNotHere(albumId) switch
            {
                0 => new(ShareState.InOneDrive, "In OneDrive"),
                1 => new(ShareState.InOneDrive, "In OneDrive · 1 photo not on this PC",
                    "OneDrive's album has a photo that isn't on this PC, so it isn't shown here. It stays in OneDrive's album."),
                var n => new(ShareState.InOneDrive, $"In OneDrive · {n:N0} photos not on this PC",
                    $"OneDrive's album has {n:N0} photos that aren't on this PC, so they aren't shown here. They stay in OneDrive's album."),
            };
        if (!s.Published.IsChosen(albumId) && !s.Settings.PublishAlbums) return new(ShareState.NotInOneDrive, "");
        if (s.Published.GetAlbumRefusal(albumId) is { } why) return new(ShareState.Refused, "OneDrive turned it down", why);
        if (!s.WebSession.IsConnected) return new(ShareState.NeedsSignIn, "Waiting for you to connect OneDrive");
        if (s.WebSession.NeedsSignIn) return new(ShareState.NeedsSignIn, "Waiting for you to sign in to OneDrive again");
        if (!s.OwnsBackgroundWork) return new(ShareState.OtherCopy, "Waiting for the other open copy of Photo Gallery to put it in OneDrive");
        if (s.Publishing.Problem is { } problem) return new(ShareState.Waiting, "Waiting for OneDrive", problem);
        return new(ShareState.Going, "Going to OneDrive…");
    }

    public static async Task ShareAsync(XamlRoot root, long albumId, string name)
    {
        var s = App.Services;
        var (photos, inOneDrive, status) = await Task.Run(() =>
        {
            var (all, there) = s.Published.GetAlbumCoverage(albumId);
            return (all, there, StatusOf(albumId));
        });
        var deletedThere = false;
        if (status.State == ShareState.InOneDrive)
        {
            // Already there (shared before, or all albums are published): kept there from now on, and opened.
            await Task.Run(() => s.Published.ChooseAlbum(albumId));
            if (await OpenInOneDriveAsync(root, albumId, name, putBack: true)) return;
            deletedThere = true; // deleted on OneDrive's website: put back, as asked
        }
        if (inOneDrive == 0)
        {
            await Dialogs.InfoAsync(root, $"Nothing to share in “{name}” yet",
                photos == 0 ? "The album is empty. Add photos to it first." : "None of its photos are in OneDrive, so OneDrive's album would be empty.");
            return;
        }
        await ShowDialogAsync(root, albumId, name, photos, inOneDrive, deletedThere);
    }

    /// <summary>
    /// Opens an album that's in OneDrive on OneDrive's website, or says why it can't. Deleted there: linked both ways,
    /// so it goes from here too at the next look at OneDrive's albums (which this asks for); where that doesn't run (no
    /// OneDrive sign-in for reading), or to <paramref name="putBack"/> (Share), it's unlinked and kept here, and sharing it
    /// puts it back. False only then, with <paramref name="putBack"/>.
    /// </summary>
    public static async Task<bool> OpenInOneDriveAsync(XamlRoot root, long albumId, string name, bool putBack = false)
    {
        var s = App.Services;
        var (url, gone) = await WebUrlAsync(albumId);
        if (url is not null)
        {
            await OpenAsync(name, url);
            return true;
        }
        if (gone)
        {
            if (!putBack && s.OwnsBackgroundWork && s.OneDrive.IsSignedIn)
            {
                s.Publishing.PublishNow();
                await Dialogs.InfoAsync(root, $"“{name}” was deleted in OneDrive",
                    "It's linked with OneDrive's album, so it goes from here too in a moment. Its photos stay.");
                return true;
            }
            await Task.Run(() =>
            {
                s.Published.ForgetAlbum(albumId);
                s.Published.Refuse(Core.Data.PublishRepository.AlbumKind, albumId, $"The album “{name}” was deleted in OneDrive.");
            });
            if (putBack) return false;
            await Dialogs.InfoAsync(root, $"“{name}” was deleted in OneDrive", "It's still here. Its Share button puts it back in OneDrive.");
            return true;
        }
        if (s.WebSession.NeedsSignIn && !s.OneDrive.IsSignedIn)
        {
            if (await Dialogs.ConfirmAsync(root, $"Open “{name}” in OneDrive",
                    "It's in OneDrive, but OneDrive's sign-in here has expired, so Photo Gallery can't ask OneDrive where it is. Sign in again, then open it again.",
                    "Sign in to OneDrive"))
                App.MainWindow.Navigate(typeof(OneDriveConnectPage), null);
        }
        else await Dialogs.InfoAsync(root, "OneDrive couldn't be reached", "It's in OneDrive, but OneDrive didn't answer. Try again in a moment.");
        return true;
    }

    /// <summary>The album's address in OneDrive (null if it couldn't be had), or that it's gone from there (deleted on OneDrive's website).</summary>
    private static async Task<(string? Url, bool Gone)> WebUrlAsync(long albumId, CancellationToken ct = default)
    {
        var s = App.Services;
        if (await Task.Run(() => s.Published.GetPublishedAlbum(albumId), ct) is not { } published) return (null, false);
        try
        {
            return await s.Publishing.GetAlbumWebUrlAsync(published, ct) is { } url ? (url, false) : (null, true);
        }
        catch (Exception ex) when (ex is OneDriveWebUnavailableException or HttpRequestException or IOException or TaskCanceledException)
        {
            Log.Info($"Sharing: couldn't get an album's address from OneDrive ({ex.GetType().Name})");
            return (null, false);
        }
    }

    /// <summary>
    /// Says what Share does, then, once asked (or if it's already on its way), shows where the album stands as it
    /// goes, with what to do when it's stuck, and opens it in OneDrive once it's there. Closing it doesn't stop it.
    /// </summary>
    private static async Task ShowDialogAsync(XamlRoot root, long albumId, string name, int photos, int inOneDrive, bool deletedThere)
    {
        var s = App.Services;
        var message = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = (deletedThere ? "It was deleted in OneDrive. " : "") +
                   "Photo Gallery puts it in OneDrive, then opens it on OneDrive's website, where you choose who can see it. " +
                   "From then on, what you change in it here goes to OneDrive's album too, and deleting it here deletes it there." +
                   (inOneDrive < photos ? $"\n\n{photos - inOneDrive:N0} of its {photos:N0} photos aren't in OneDrive, so they're left out." : ""),
        };
        var ring = new ProgressRing { IsActive = true, Width = 20, Height = 20, VerticalAlignment = VerticalAlignment.Top };
        var icon = new FontIcon { Glyph = "", FontSize = 18, Visibility = Visibility.Collapsed, VerticalAlignment = VerticalAlignment.Top };
        var statusText = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var statusRow = new Grid { ColumnSpacing = 10, Visibility = Visibility.Collapsed };
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        statusRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        statusRow.Children.Add(ring);
        statusRow.Children.Add(icon);
        Grid.SetColumn(statusText, 1);
        statusRow.Children.Add(statusText);
        var content = new StackPanel { Spacing = 16, Width = 440 };
        content.Children.Add(message);
        content.Children.Add(statusRow);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = $"Share “{name}”",
            Content = content,
            PrimaryButtonText = "Put it in OneDrive",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseOnEscape();

        var closed = new CancellationTokenSource(); // not disposed: a step may still be finishing when the dialog closes
        string? url = null;
        var watching = false;
        // What the primary button does now.
        Func<Task>? primary = async () =>
        {
            await Task.Run(() => s.Published.ChooseAlbum(albumId));
            s.Publishing.PublishNow();
            Watch();
        };
        dialog.PrimaryButtonClick += async (sender, e) =>
        {
            e.Cancel = true; // the dialog stays, showing how it goes
            if (primary is { } act) await act();
        };
        dialog.Opened += async (sender, e) =>
        {
            // Already on its way (shared before, or albums are published): straight to how it's going.
            if ((await Task.Run(() => StatusOf(albumId))).State == ShareState.NotInOneDrive) return;
            s.Publishing.PublishNow();
            Watch();
        };
        await dialog.ShowAsync();
        closed.Cancel();
        if (url is not null) await OpenAsync(name, url);

        void Watch()
        {
            if (watching) return;
            watching = true;
            dialog.CloseButtonText = "Close";
            statusRow.Visibility = Visibility.Visible;
            _ = WatchAsync();
        }

        async Task WatchAsync()
        {
            try
            {
                while (!closed.IsCancellationRequested)
                {
                    var status = await Task.Run(() => StatusOf(albumId));
                    if (closed.IsCancellationRequested) return;
                    if (status.State == ShareState.InOneDrive)
                    {
                        Show(busy: true, "It's in OneDrive. Opening it…", null, null);
                        if ((await WebUrlAsync(albumId, closed.Token)).Url is { } found)
                        {
                            url = found;
                            dialog.Hide();
                            return;
                        }
                        Show(busy: false, "It's in OneDrive, but OneDrive didn't say where. Share again in a moment to open it.", null, null);
                        return;
                    }
                    switch (status.State)
                    {
                        case ShareState.Going:
                            Show(busy: true, "Going to OneDrive… You can close this: it keeps going, and the album says when it's there.", null, null);
                            break;
                        case ShareState.NeedsSignIn:
                            Show(busy: false,
                                (s.WebSession.IsConnected ? "OneDrive's sign-in here has expired, so nothing can go up. Sign in again" : "Sharing goes through OneDrive. Connect it") +
                                ", and the album goes up by itself straight after.",
                                s.WebSession.IsConnected ? "Sign in to OneDrive" : "Connect OneDrive", SignInAsync);
                            break;
                        case ShareState.OtherCopy:
                            Show(busy: true,
                                "The other open copy of Photo Gallery does the publishing, so it puts the album up within a few minutes. " +
                                "If that copy is an older version it can't: close it, and this one takes over.", null, null);
                            break;
                        case ShareState.Waiting:
                            Show(busy: false, $"{status.Detail} It tries again by itself.", "Try now", TryAgainAsync);
                            break;
                        case ShareState.Refused:
                            Show(busy: false, $"OneDrive turned it down: {status.Detail}", "Try again", TryAgainAsync);
                            break;
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), closed.Token);
                }
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException)
            {
                Log.Error("Sharing an album failed", ex);
                Show(busy: false, $"Couldn't share it: {ex.Message}", null, null);
            }
        }

        // Status line, and what the primary button offers (none: hidden).
        void Show(bool busy, string text, string? action, Func<Task>? act)
        {
            ring.IsActive = busy;
            ring.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            icon.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            statusText.Text = text;
            primary = act;
            dialog.PrimaryButtonText = action ?? "";
            dialog.IsPrimaryButtonEnabled = action is not null;
        }

        async Task TryAgainAsync()
        {
            await Task.Run(() => s.Published.ChooseAlbum(albumId)); // also clears what OneDrive turned down
            s.Publishing.PublishNow();
            Show(busy: true, "Trying again…", null, null);
        }

        Task SignInAsync()
        {
            dialog.Hide();
            App.MainWindow.Navigate(typeof(OneDriveConnectPage), null);
            return Task.CompletedTask;
        }
    }

    /// <summary>Opens the album on OneDrive's website; OneDrive giving no address for it, its photos there.</summary>
    private static async Task OpenAsync(string name, string url)
    {
        var known = url.Length > 0;
        await Launcher.LaunchUriAsync(new Uri(known ? url : Services.OneDriveWebSession.StartUrl));
        App.MainWindow.ShowStatus(known
            ? $"“{name}” is open in OneDrive, in your browser: share it from there."
            : $"“{name}” is in OneDrive: open it under Albums there, in your browser, to share it.");
    }
}
