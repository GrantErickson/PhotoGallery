using Microsoft.UI.Xaml.Controls;
using PhotoGallery.Core.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace PhotoGallery.App;

/// <summary>
/// Starts an email with photos and videos attached, for the user to write and send: they're handed to Windows' Share
/// window, where Outlook takes them into a new message. The new Outlook takes attachments from other apps no other way:
/// it doesn't do Simple MAPI (Windows' "Send to › Mail recipient"), which opens the classic Outlook instead. The files
/// are the ones Copy hands over (see <see cref="Handoff"/>), or smaller JPEGs of the photos when asked for.
/// </summary>
public static class Emailing
{
    /// <summary>Longest side of a photo made smaller to email: sharp on any screen, and many fit in one message.</summary>
    public const int SmallerSize = 2048;

    private static CancellationTokenSource? _making;
    private static (IReadOnlyList<StorageFile> Files, string Title)? _pending;
    private static bool _listening;

    /// <summary>"Smaller" and "Full size", for a menu or a button's flyout, each emailing the items <paramref name="ids"/> gives.</summary>
    public static void AddMenuItems(IList<MenuFlyoutItemBase> menu, Func<IReadOnlyList<long>> ids)
    {
        var smaller = new MenuFlyoutItem { Text = "Smaller, quick to send" };
        smaller.Click += (_, _) => _ = StartAsync(ids(), smaller: true);
        ToolTipService.SetToolTip(smaller, $"Photos up to {SmallerSize:N0} pixels across: sharp on any screen, and many fit in one email. Videos go as they are.");
        menu.Add(smaller);
        var full = new MenuFlyoutItem { Text = "Full size" };
        full.Click += (_, _) => _ = StartAsync(ids(), smaller: false);
        ToolTipService.SetToolTip(full, "As big as they are, to print or edit; a few big photos can fill an email");
        menu.Add(full);
    }

    /// <summary>Email ▸ Smaller, Full size: for a right-click menu.</summary>
    public static MenuFlyoutSubItem SubMenu(Func<IReadOnlyList<long>> ids)
    {
        var menu = new MenuFlyoutSubItem { Text = "Email", Icon = new SymbolIcon(Symbol.Mail) };
        AddMenuItems(menu.Items, ids);
        return menu;
    }

    /// <summary>Gets the files ready (any JPEGs made) and opens the Share window with them, over the main window.</summary>
    public static async Task StartAsync(IReadOnlyList<long> ids, bool smaller)
    {
        if (ids.Count == 0) return;
        _making?.Cancel();
        var cts = _making = new CancellationTokenSource();
        try
        {
            var items = await Handoff.ItemsAsync(ids);
            var progress = new Progress<int>(done =>
            {
                if (!cts.IsCancellationRequested)
                    App.MainWindow.ShowStatus(items.Count == 1 ? "Getting it ready to email…" : $"Getting {done + 1:N0} of {items.Count:N0} ready to email…", sticky: true);
            });
            var (files, failed) = await Handoff.FilesAsync(items, progress, cts.Token, smaller ? SmallerSize : 0);
            if (files.Count == 0)
            {
                App.MainWindow.ShowStatus(items.Count <= 1 ? "Couldn't attach it: the file can't be read" : "Couldn't attach them: the files can't be read");
                return;
            }
            var storage = await Handoff.StorageFilesAsync(files);
            cts.Token.ThrowIfCancellationRequested();

            _pending = (storage, Title(items, files, failed));
            var window = App.MainWindow.Handle;
            if (!_listening)
            {
                DataTransferManagerInterop.GetForWindow(window).DataRequested += OnDataRequested;
                _listening = true;
            }
            DataTransferManagerInterop.ShowShareUIForWindow(window);
            App.MainWindow.ShowStatus(failed > 0
                ? $"{failed:N0} of them couldn't be read and are left out. Choose Outlook to start the email."
                : "Choose Outlook to start the email");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            PhotoGallery.Core.Log.Error("Email failed", ex);
            App.MainWindow.ShowStatus($"Couldn't start the email: {ex.Message}");
        }
    }

    /// <summary>The Share window asks for what it's sharing: the files got ready last.</summary>
    private static void OnDataRequested(DataTransferManager sender, DataRequestedEventArgs args)
    {
        if (_pending is not { } pending)
        {
            args.Request.FailWithDisplayText("There's nothing to share.");
            return;
        }
        var data = args.Request.Data;
        data.RequestedOperation = DataPackageOperation.Copy;
        data.Properties.Title = pending.Title;
        data.SetStorageItems(pending.Files);
    }

    /// <summary>Shown at the top of the Share window: the file's name, or how many photos and videos.</summary>
    private static string Title(IReadOnlyList<MediaItem> items, IReadOnlyList<string> files, int failed)
    {
        if (files.Count == 1) return Path.GetFileName(files[0]);
        if (failed > 0) return $"{files.Count:N0} items";
        var videos = items.Count(i => i.Kind == MediaKind.Video);
        var photos = items.Count - videos;
        return (photos, videos) switch
        {
            (_, 0) => $"{photos:N0} photos",
            (0, _) => $"{videos:N0} videos",
            _ => $"{Count(photos, "photo")} and {Count(videos, "video")}",
        };

        static string Count(int n, string what) => n == 1 ? $"1 {what}" : $"{n:N0} {what}s";
    }
}
