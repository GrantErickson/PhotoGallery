namespace PhotoGallery.Core.Media;

/// <summary>A date chosen by hand for a photo or video (Unix seconds, local wall clock, like Media.DateTaken).</summary>
public sealed record DateChange(long Id, long Taken);

/// <summary>New dates for photos chosen together: moved by the same amount, or all given one date.</summary>
public static class DateChanges
{
    /// <summary>
    /// Each moved by as much as <paramref name="anchorId"/> moves to <paramref name="anchorTaken"/>: a camera whose clock
    /// was wrong. They keep their order and the time between them.
    /// </summary>
    public static List<DateChange> Shift(IReadOnlyList<(long Id, long Taken)> items, long anchorId, long anchorTaken)
    {
        var anchor = items.First(i => i.Id == anchorId);
        var by = anchorTaken - anchor.Taken;
        return items.Select(i => new DateChange(i.Id, i.Taken + by)).ToList();
    }

    /// <summary>
    /// All on <paramref name="taken"/>, a second apart in the order they're in now (oldest first), so they stay in it:
    /// scans, or photos whose clock was never set.
    /// </summary>
    public static List<DateChange> SetAll(IReadOnlyList<(long Id, long Taken)> items, long taken) =>
        items.OrderBy(i => i.Taken).ThenBy(i => i.Id).Select((i, n) => new DateChange(i.Id, taken + n)).ToList();

    /// <summary>How far a shift moves them, in words: "2 years, 3 days and 4 hours later".</summary>
    public static string Describe(long seconds)
    {
        if (seconds == 0) return "not at all";
        var later = seconds > 0;
        var span = TimeSpan.FromSeconds(Math.Abs(seconds));
        var start = new DateTime(2001, 1, 1);
        // Whole years and months first (from a fixed day, so a "year" is a year), then days, hours and minutes.
        var end = later ? start + span : start;
        var from = later ? start : start - span;
        var parts = new List<string>();
        var years = 0;
        while (from.AddYears(years + 1) <= end) years++;
        var cursor = from.AddYears(years);
        var months = 0;
        while (cursor.AddMonths(months + 1) <= end) months++;
        cursor = cursor.AddMonths(months);
        var rest = end - cursor;
        void Add(int n, string unit)
        {
            if (n > 0) parts.Add(n == 1 ? $"1 {unit}" : $"{n:N0} {unit}s");
        }
        Add(years, "year");
        Add(months, "month");
        Add(rest.Days, "day");
        Add(rest.Hours, "hour");
        Add(rest.Minutes, "minute");
        Add(rest.Seconds, "second");
        var text = parts.Count switch
        {
            1 => parts[0],
            _ => string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1],
        };
        return text + (later ? " later" : " earlier");
    }
}
