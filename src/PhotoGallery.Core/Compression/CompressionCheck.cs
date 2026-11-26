using System.Globalization;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Compression;

/// <summary>
/// Whether a compressed copy kept everything the original had, before it may take the original's place: every metadata
/// tag, and the date, place, camera and shape the gallery reads from it. Each problem is a short sentence.
/// </summary>
internal static class CompressionCheck
{
    /// <summary>Tags that describe the file's container or the program that wrote it, not the video.</summary>
    private static readonly HashSet<string> Ignored = new(StringComparer.Ordinal) { "major_brand", "minor_version", "compatible_brands", "encoder" };

    public static List<string> CompareTags(IReadOnlyDictionary<string, string> before, IReadOnlyDictionary<string, string> after)
    {
        var problems = new List<string>();
        foreach (var (key, value) in before)
        {
            if (Ignored.Contains(key)) continue;
            if (!after.TryGetValue(key, out var kept)) problems.Add($"the {key} tag is missing");
            else if (kept != value) problems.Add($"the {key} tag changed from “{value}” to “{kept}”");
        }
        return problems;
    }

    /// <summary>The original and the copy as the library would index them (the copy read under the original's name and dates).</summary>
    public static List<string> CompareItems(MediaItem before, MediaItem after)
    {
        var problems = new List<string>();
        if (after.DateTaken != before.DateTaken || after.DateSource != before.DateSource)
            problems.Add($"the date taken changed from {Date(before)} to {Date(after)}");
        if (after.UtcOffset != before.UtcOffset)
            problems.Add($"the time zone changed from {before.UtcOffset?.ToString(CultureInfo.InvariantCulture) ?? "none"} to {after.UtcOffset?.ToString(CultureInfo.InvariantCulture) ?? "none"} minutes");
        if (!Same(before.Latitude, after.Latitude) || !Same(before.Longitude, after.Longitude))
            problems.Add($"the location changed from {Place(before)} to {Place(after)}");
        if (after.CameraMake != before.CameraMake || after.CameraModel != before.CameraModel)
            problems.Add($"the camera changed from “{before.CameraMake} {before.CameraModel}” to “{after.CameraMake} {after.CameraModel}”");
        if (after.ContentId != before.ContentId) problems.Add("the Live Photo identifier changed");
        if (before.Width > 0 && before.Height > 0)
        {
            if (after.Width <= 0 || after.Height <= 0) problems.Add("its picture size can't be read");
            else if (before.Width >= before.Height != after.Width >= after.Height ||
                     Math.Abs((double)before.Width / before.Height - (double)after.Width / after.Height) > 0.02 * before.Width / before.Height)
                problems.Add($"its shape changed from {before.Width}×{before.Height} to {after.Width}×{after.Height}");
        }
        if (before.DurationMs > 0 && Math.Abs(after.DurationMs - before.DurationMs) > Math.Max(1000, before.DurationMs / 100))
            problems.Add($"its length changed from {before.DurationMs / 1000.0:0.0} s to {after.DurationMs / 1000.0:0.0} s");
        return problems;
    }

    private static bool Same(double? a, double? b) => a is null ? b is null : b is not null && Math.Abs(a.Value - b.Value) < 1e-6;

    private static string Date(MediaItem item) => item.TakenLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + $" ({item.DateSource})";

    private static string Place(MediaItem item) =>
        item.Latitude is { } lat && item.Longitude is { } lon ? string.Create(CultureInfo.InvariantCulture, $"{lat:F6}, {lon:F6}") : "none";
}
