using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PhotoGallery.App.Services;
using PhotoGallery.Core.Media;

namespace PhotoGallery.App;

/// <summary>
/// Changing when photos and videos were taken: one, or several at once, moved by the same amount (a camera whose clock
/// was wrong) or all given one date (scans). The new dates win over the files' own, go to the other computers, and are
/// written into the files by the computer in charge.
/// </summary>
public static class ChangingDates
{
    private static AppServices S => App.Services;

    /// <summary>Asks for the new date or dates and sets them; true if any changed.</summary>
    public static async Task<bool> ChangeAsync(XamlRoot root, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return false;
        var items = await Task.Run(() => ids.Distinct().Select(S.Media.Get).OfType<MediaItem>()
            .OrderBy(i => i.DateTaken).ThenBy(i => i.Id).ToList());
        if (items.Count == 0) return false;
        var first = items[0];
        var several = items.Count > 1;
        var canPutBack = items.Count(i => i.DateSource == DateSource.Set && i.DateBefore is not null);

        var panel = new StackPanel { Spacing = 12, MaxWidth = 460 };
        var last = items[^1];
        panel.Children.Add(Text(!several
            ? $"Now {first.TakenLocal.ToString("dddd, MMMM d, yyyy  h:mm:ss tt", CultureInfo.CurrentCulture)}{Source(first)}."
            : first.TakenLocal.Date == last.TakenLocal.Date
                ? $"Now on {Day(first)}, from {Time(first)} to {Time(last)}."
                : $"Now from {Day(first)} to {Day(last)}."));

        RadioButton? shift = null, setAll = null;
        if (several)
        {
            shift = new RadioButton { Content = "Move them all by the same amount (a camera whose clock was wrong)", IsChecked = true, GroupName = "how" };
            setAll = new RadioButton { Content = "Give them all the same date (scans, or a clock that was never set)", GroupName = "how" };
            panel.Children.Add(new StackPanel { Children = { shift, setAll } });
        }

        var prompt = Text("");
        panel.Children.Add(prompt);
        var noon = first.TakenLocal.Date.AddHours(12);
        var date = new DatePicker
        {
            Date = new DateTimeOffset(noon, TimeZoneInfo.Local.GetUtcOffset(noon)),
            MinYear = new DateTimeOffset(new DateTime(1900, 1, 1, 12, 0, 0), TimeZoneInfo.Local.GetUtcOffset(new DateTime(1900, 1, 1))),
            MaxYear = DateTimeOffset.Now,
        };
        var time = new TimePicker { Time = first.TakenLocal.TimeOfDay - TimeSpan.FromSeconds(first.TakenLocal.Second), MinuteIncrement = 1 };
        panel.Children.Add(new StackPanel { Spacing = 8, Children = { date, time } });
        var summary = Text("");
        panel.Children.Add(summary);
        panel.Children.Add(Text(WhereWritten(items) + (canPutBack == 0 ? ""
            : canPutBack == 1 && !several ? " Put back gives it the date it had before it was changed here."
            : canPutBack == items.Count ? " Put back gives them the dates they had before they were changed here."
            : $" Put back gives the {canPutBack:N0} of them changed here the dates they had before."), secondary: true));

        // The chosen moment, keeping the first one's seconds (the pickers have none).
        long Chosen() => (long)(date.Date.LocalDateTime.Date + time.Time - DateTime.UnixEpoch).TotalSeconds + first.TakenLocal.Second;

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            Title = several ? $"Change the dates of {items.Count:N0} {What(items)}?" : "Change the date taken?",
            Content = new ScrollViewer { Content = panel, MaxHeight = 520 },
            PrimaryButtonText = "Change",
            SecondaryButtonText = canPutBack == 0 ? "" : "Put back",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        dialog.CloseOnEscape();

        void Update()
        {
            var moving = setAll?.IsChecked != true;
            prompt.Text = !several ? "Taken on:"
                : moving ? $"The first of them, {first.FileName}, was taken on:"
                : "Taken on (they keep their order, a second apart):";
            var by = Chosen() - first.DateTaken;
            // Files' dates are read only from 1900 to now (anything else is a clock that was never set), so the new ones must be too.
            var (earliest, latest) = moving ? (first.DateTaken + by, items[^1].DateTaken + by) : (Chosen(), Chosen() + items.Count - 1);
            var tooEarly = earliest < (long)(new DateTime(1900, 1, 1) - DateTime.UnixEpoch).TotalSeconds;
            var tooLate = latest > (long)(DateTime.Now.AddDays(1) - DateTime.UnixEpoch).TotalSeconds;
            summary.Text = tooEarly ? (several && moving ? "That would put some of them before 1900, which files can't hold." : "Files can't hold a date before 1900.")
                : tooLate ? (several && moving ? "That would put some of them in the future." : "That's in the future.")
                : !several ? (by == 0 ? "" : $"That's {DateChanges.Describe(by)}.")
                : moving ? (by == 0 ? "" : $"All {items.Count:N0} move {DateChanges.Describe(by)}.")
                : "";
            summary.Visibility = Format.Visible(summary.Text.Length > 0);
            dialog.IsPrimaryButtonEnabled = !tooEarly && !tooLate;
        }
        date.DateChanged += (_, _) => Update();
        time.TimeChanged += (_, _) => Update();
        if (shift is not null) shift.Checked += (_, _) => Update();
        if (setAll is not null) setAll.Checked += (_, _) => Update();
        Update();

        var answer = await dialog.ShowAsync();
        if (answer == ContentDialogResult.None) return false;

        int changed;
        if (answer == ContentDialogResult.Secondary)
        {
            var chosen = items.Where(i => i.DateSource == DateSource.Set && i.DateBefore is not null).Select(i => i.Id).ToList();
            changed = await Task.Run(() => S.Dates.PutBack(chosen));
        }
        else
        {
            var taken = Chosen();
            var now = items.Select(i => (i.Id, i.DateTaken)).ToList();
            var changes = setAll?.IsChecked == true ? DateChanges.SetAll(now, taken) : DateChanges.Shift(now, first.Id, taken);
            changed = await Task.Run(() => S.Dates.SetDates(changes));
        }
        if (changed > 0)
        {
            S.DateWriting.Nudge();
            S.Similar.Nudge(); // estimated dates and moments go by the others' dates
            _ = Task.Run(S.Indexing.EstimateLocations); // approximate locations go by the time
        }
        App.MainWindow.ShowStatus(Changed(changed, answer == ContentDialogResult.Secondary));
        return changed > 0;
    }

    /// <summary>What became of the dates being written into their files (said once a batch is done).</summary>
    public static string Written(int written, IReadOnlyDictionary<string, int> kept)
    {
        var parts = new List<string>();
        if (written > 0) parts.Add(written == 1 ? "Wrote the new date into its file." : $"Wrote the new dates into {written:N0} files.");
        if (kept.Count > 0)
        {
            var count = kept.Values.Sum();
            var why = string.Join("; ", kept.OrderByDescending(k => k.Value).Select(k => kept.Count == 1 ? k.Key : $"{k.Value:N0}: {k.Key}"));
            parts.Add(count == 1 ? $"One date is kept in Photo Gallery only: {why}." : $"{count:N0} dates are kept in Photo Gallery only: {why}.");
        }
        return string.Join(" ", parts);
    }

    private static string Changed(int changed, bool putBack)
    {
        if (changed == 0) return putBack ? "None of them had a date to put back." : "They already had that date.";
        var what = putBack
            ? changed == 1 ? "Put back the original date" : $"Put back {changed:N0} original dates"
            : changed == 1 ? "Changed the date" : $"Changed {changed:N0} dates";
        return S.Sharing.InCharge
            ? $"{what}; writing {(changed == 1 ? "it" : "them")} into the {(changed == 1 ? "file" : "files")}…"
            : $"{what}. {InChargeName()} writes {(changed == 1 ? "it" : "them")} into the {(changed == 1 ? "file" : "files")}.";
    }

    /// <summary>Which files take the new date, and which computer writes it.</summary>
    private static string WhereWritten(IReadOnlyList<MediaItem> items)
    {
        var text = (S.Sharing.InCharge ? "The new date is also written into the file" : $"{InChargeName()}, the computer in charge, also writes the new date into the file")
                   + ", with nothing else in it changed: JPEG, HEIC, PNG, TIFF and raw photos, and MOV and MP4 videos. "
                   + "Other kinds keep it in Photo Gallery only. A Live Photo's video moves with its photo.";
        if (items.Any(i => S.Settings.ToOneDrivePath(i.Path) is not null)) text += " OneDrive then uploads the changed files again.";
        return text;
    }

    private static string InChargeName()
    {
        var id = S.Sharing.InChargeId();
        return S.Sharing.Computers().FirstOrDefault(c => c.Id == id)?.Name ?? "The computer in charge";
    }

    private static string Day(MediaItem item) => item.TakenLocal.ToString("MMMM d, yyyy", CultureInfo.CurrentCulture);

    private static string Time(MediaItem item) => item.TakenLocal.ToString("h:mm tt", CultureInfo.CurrentCulture);

    /// <summary>"photos", "videos" or "photos and videos".</summary>
    private static string What(IReadOnlyList<MediaItem> items) =>
        items.All(i => i.Kind == MediaKind.Video) ? "videos" : items.Any(i => i.Kind == MediaKind.Video) ? "photos and videos" : "photos";

    private static string Source(MediaItem item) => item.DateSource switch
    {
        DateSource.Set => item.DateBefore is { } before
            ? $" (changed here; it was {DateTime.UnixEpoch.AddSeconds(before).ToString("MMMM d, yyyy  h:mm tt", CultureInfo.CurrentCulture)})"
            : " (changed here)",
        DateSource.FileModified => " (the file's date: it has none of its own)",
        DateSource.FileName => " (from its name)",
        var s when s.IsEstimate() => " (estimated)",
        _ => "",
    };

    private static TextBlock Text(string text, bool secondary = false)
    {
        var block = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
        if (secondary)
        {
            block.Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"];
            block.Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
        }
        return block;
    }
}
