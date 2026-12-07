using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoGallery.Core;
using PhotoGallery.Core.Cloud;
using PhotoGallery.Core.Data;
using Windows.System;

namespace PhotoGallery.App.Pages;

/// <summary>
/// An album's Share: puts the album in OneDrive (just this one, even with Settings › Publish to OneDrive › Albums off),
/// then opens it on OneDrive's website, where you choose who can see it. Photo Gallery doesn't share anything itself:
/// from then on it keeps OneDrive's album in step with this one, as publishing does.
/// </summary>
public static class AlbumSharing
{
    public static async Task ShareAsync(XamlRoot root, long albumId, string name)
    {
        var s = App.Services;
        if (!s.WebSession.IsConnected)
        {
            if (await Dialogs.ConfirmAsync(root, "Connect OneDrive to share",
                    "Albums are shared through OneDrive: Photo Gallery puts the album there and opens it on OneDrive's website, " +
                    "where you choose who can see it. Connect OneDrive first, in Settings › Live Photos and people.", "Open Settings"))
                App.MainWindow.Navigate(typeof(SettingsPage), null);
            return;
        }
        var (photos, inOneDrive, published, chosen) = await Task.Run(() =>
        {
            var (all, there) = s.Published.GetAlbumCoverage(albumId);
            return (all, there, s.Published.GetPublishedAlbum(albumId), s.Published.IsChosen(albumId));
        });
        if (inOneDrive == 0)
        {
            await Dialogs.InfoAsync(root, $"Nothing to share in “{name}” yet",
                photos == 0 ? "The album is empty. Add photos to it first." : "None of its photos are in OneDrive, so OneDrive's album would be empty.");
            return;
        }

        var deletedThere = false;
        if (published is not null)
        {
            // Already in OneDrive (all albums are published, or it was shared before): kept there from now on, and opened.
            await Task.Run(() => s.Published.ChooseAlbum(albumId));
            string? url;
            try
            {
                url = await s.Publishing.GetAlbumWebUrlAsync(published);
            }
            catch (Exception ex) when (ex is OneDriveWebUnavailableException or HttpRequestException or IOException or TaskCanceledException)
            {
                await Dialogs.InfoAsync(root, "OneDrive couldn't be reached", $"Try again in a moment. ({ex.Message})");
                return;
            }
            if (url is not null)
            {
                await OpenAsync(name, url);
                return;
            }
            // Deleted on OneDrive's website: put back if asked.
            await Task.Run(() => s.Published.ForgetAlbum(albumId));
            deletedThere = true;
        }
        await PutInOneDriveAsync(root, albumId, name, photos, inOneDrive, deletedThere, waiting: chosen && !deletedThere);
    }

    /// <summary>Asks, then waits while the album goes up (the dialog can be closed: it keeps going), then opens it.</summary>
    private static async Task PutInOneDriveAsync(XamlRoot root, long albumId, string name, int photos, int inOneDrive, bool deletedThere, bool waiting)
    {
        var s = App.Services;
        var explanation = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Text = (deletedThere ? "It was deleted in OneDrive. " : "") +
                   "Photo Gallery puts it in OneDrive, then opens it on OneDrive's website, where you choose who can see it. " +
                   "From then on, what you change in it here goes to OneDrive's album too, and deleting it here deletes it there." +
                   (inOneDrive < photos ? $"\n\n{photos - inOneDrive:N0} of its {photos:N0} photos aren't in OneDrive, so they're left out." : ""),
        };
        var ring = new ProgressRing { IsActive = true, Width = 20, Height = 20 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var progress = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Visibility = Visibility.Collapsed };
        progress.Children.Add(ring);
        progress.Children.Add(status);
        var content = new StackPanel { Spacing = 16, MaxWidth = 440 };
        content.Children.Add(explanation);
        content.Children.Add(progress);
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = $"Share “{name}”",
            Content = content,
            PrimaryButtonText = "Put it in OneDrive",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        var closed = new CancellationTokenSource(); // not disposed: the wait may still be finishing a step when the dialog closes
        string? url = null;

        dialog.PrimaryButtonClick += (sender, e) =>
        {
            e.Cancel = true; // stays open while it goes up
            _ = WaitAsync();
        };
        dialog.Opened += (_, _) =>
        {
            if (waiting) _ = WaitAsync();
        };
        await dialog.ShowAsync();
        closed.Cancel();
        if (url is not null) await OpenAsync(name, url);

        async Task WaitAsync()
        {
            dialog.IsPrimaryButtonEnabled = false;
            dialog.CloseButtonText = "Close";
            progress.Visibility = Visibility.Visible;
            status.Text = "Putting it in OneDrive…";
            try
            {
                await Task.Run(() => s.Published.ChooseAlbum(albumId));
                s.Publishing.Nudge();
                while (true)
                {
                    var (published, refusal) = await Task.Run(() => (s.Published.GetPublishedAlbum(albumId), s.Published.GetAlbumRefusal(albumId)));
                    if (published is not null)
                    {
                        status.Text = "Opening it in OneDrive…";
                        url = await s.Publishing.GetAlbumWebUrlAsync(published, closed.Token) ?? "";
                        dialog.Hide();
                        return;
                    }
                    if (refusal is not null)
                    {
                        Stop($"OneDrive turned it down: {refusal}");
                        return;
                    }
                    status.Text = !s.OwnsBackgroundWork
                        ? "The other open copy of Photo Gallery puts it in OneDrive, within a few minutes. You can close this and share again then."
                        : s.Publishing.Problem ?? "Putting it in OneDrive… You can close this: it keeps going, and Share opens it once it's there.";
                    await Task.Delay(TimeSpan.FromSeconds(1), closed.Token);
                }
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested)
            {
            }
            catch (Exception ex) when (ex is OneDriveWebUnavailableException or HttpRequestException or IOException or TaskCanceledException)
            {
                Stop($"OneDrive couldn't be reached ({ex.Message}). It's in OneDrive or on its way: share again in a moment.");
            }
            catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException)
            {
                Log.Error("Sharing an album failed", ex);
                Stop($"Couldn't share it: {ex.Message}");
            }
        }

        void Stop(string why)
        {
            ring.IsActive = false;
            ring.Visibility = Visibility.Collapsed;
            status.Text = why;
        }
    }

    /// <summary>Opens the album on OneDrive's website; OneDrive giving no address for it, its photos there.</summary>
    private static async Task OpenAsync(string name, string url)
    {
        var known = url.Length > 0;
        await Launcher.LaunchUriAsync(new Uri(known ? url : Services.OneDriveWebSession.StartUrl));
        App.MainWindow.ShowStatus(known
            ? $"“{name}” is open in OneDrive: share it from there."
            : $"“{name}” is in OneDrive: open it under Albums there to share it.");
    }
}
