using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoGallery.App.Services;
using PhotoGallery.Core.Compression;
using PhotoGallery.Core.Media;

namespace PhotoGallery.App;

/// <summary>
/// Putting videos on the list to be compressed in place: says how much space it should save and how long it should take,
/// and which are left as they are and why, then asks.
/// </summary>
public static class Compressing
{
    private static AppServices S => App.Services;

    public static async Task QueueAsync(XamlRoot root, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return;
        var (videos, chosen, reasons) = await Task.Run(() => Sort(ids));
        if (videos == 0)
        {
            App.MainWindow.ShowStatus("Only videos can be compressed.");
            return;
        }
        if (chosen.Count == 0)
        {
            await Dialogs.InfoAsync(root, videos == 1 ? "This video is left as it is" : "These videos are left as they are", Describe(reasons) + ".");
            return;
        }
        if (S.Compression.FindTools() is null)
        {
            await Dialogs.InfoAsync(root, "Compressing videos needs FFmpeg",
                $"FFmpeg does the compressing, and it isn't on this PC. Install it (in a terminal: {FfmpegTools.InstallCommand}), then try again.");
            return;
        }

        var before = chosen.Sum(i => i.FileSize);
        var after = chosen.Sum(VideoCompression.EstimateBytes);
        var time = TimeSpan.FromTicks(chosen.Sum(i => VideoCompression.EstimateTime(i).Ticks));
        var text =
            $"Now {Format.FileSize(before)}; afterwards about {Format.FileSize(after)}, saving about {Format.FileSize(before - after)}.\n\n" +
            $"They're made HEVC at up to 1080p and 30 frames a second, with HDR kept. The date, place, camera and other details " +
            $"stay in each file, and transcripts, tags and ratings stay with them.\n\n" +
            (chosen.Count == 1 ? "The video is replaced where it is" : "Each video is replaced where it is") +
            (chosen.Any(i => S.Settings.ToOneDrivePath(i.Path) is not null) ? "; OneDrive keeps the previous version in its version history for a while." : ".") +
            $"\n\nIt runs in the background, one video at a time: roughly {Format.Roughly(time)} on this PC. Closing the app pauses it until next time." +
            (reasons.Count > 0 ? $"\n\nLeft as they are: {Describe(reasons)}." : "");

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = chosen.Count == 1 ? "Compress this video?" : $"Compress {chosen.Count:N0} videos?",
            Content = new ScrollViewer { Content = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap }, MaxHeight = 480 },
            PrimaryButtonText = "Compress",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseOnEscape();
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

        var added = await Task.Run(() => S.Compression.Queue(chosen.Select(i => i.Id).ToList()));
        App.MainWindow.ShowStatus(!S.OwnsBackgroundWork
            ? $"{added:N0} videos are on the list; the other open copy of Photo Gallery compresses them."
            : added == 1 ? "Compressing the video in the background…" : $"Compressing {added:N0} videos in the background…");
    }

    /// <summary>The videos among the items, the ones that can be compressed, and why the others can't (reason → count).</summary>
    private static (int Videos, List<MediaItem> Chosen, Dictionary<string, int> Reasons) Sort(IReadOnlyList<long> ids)
    {
        var items = ids.Select(S.Media.Get).OfType<MediaItem>().Where(i => i.Kind == MediaKind.Video).ToList();
        var compressed = S.Compressions.GetCompressed(items.Select(i => i.Id));
        var chosen = new List<MediaItem>();
        var reasons = new Dictionary<string, int>();
        foreach (var item in items)
        {
            var why = compressed.Contains(item.Id) ? "already compressed" : VideoCompression.WhyNot(item);
            if (why is null) chosen.Add(item);
            else reasons[why] = reasons.GetValueOrDefault(why) + 1;
        }
        return (items.Count, chosen, reasons);
    }

    private static string Describe(Dictionary<string, int> reasons) =>
        string.Join(", ", reasons.OrderByDescending(r => r.Value).Select(r => $"{r.Value:N0} {r.Key}"));
}
