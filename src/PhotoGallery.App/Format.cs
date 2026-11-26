using Microsoft.UI.Xaml;
using PhotoGallery.Core.Media;

namespace PhotoGallery.App;

/// <summary>Static helpers for x:Bind in templates.</summary>
public static class Format
{
    public static Visibility IsVideo(MediaKind kind) => kind == MediaKind.Video ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility HasMotion(MotionSource motion) =>
        motion is MotionSource.LocalPair or MotionSource.Embedded or MotionSource.Cloud ? Visibility.Visible : Visibility.Collapsed;

    public static string TagSource(int source) => source == 0 ? "Your tag" : "Tag from OneDrive";

    /// <summary>"Thu 25" for the day marker on the first tile of each day.</summary>
    public static string Day(long unixLocal) =>
        DateTime.UnixEpoch.AddSeconds(unixLocal).ToString("ddd d", System.Globalization.CultureInfo.CurrentCulture);

    public static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility HasRating(int rating) => rating > 0 ? Visibility.Visible : Visibility.Collapsed;

    public static string Stars(int rating) => new('★', Math.Clamp(rating, 0, 5));

    public static string Duration(long ms)
    {
        var t = TimeSpan.FromMilliseconds(ms);
        return t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    /// <summary>A rough length of time: "a few minutes", "40 minutes", "2 hours", "9½ hours".</summary>
    public static string Roughly(TimeSpan t) => t.TotalMinutes switch
    {
        < 5 => "a few minutes",
        < 55 => $"{Math.Round(t.TotalMinutes / 5) * 5:0} minutes",
        < 90 => "an hour",
        < 600 => Math.Round(t.TotalHours * 2) / 2 is var h && h % 1 != 0 ? $"{Math.Floor(h):0}½ hours" : $"{t.TotalHours:0} hours",
        _ => $"{t.TotalHours:0} hours",
    };

    public static string FileSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):F1} GB",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):F1} MB",
        >= 1L << 10 => $"{bytes / 1024.0:F0} KB",
        _ => $"{bytes} B",
    };

    public static string Distance(double meters) => meters switch
    {
        >= 100_000 => $"{meters / 1000:N0} km",
        >= 1000 => $"{meters / 1000:0.#} km",
        _ => $"{meters:0} m",
    };
}
