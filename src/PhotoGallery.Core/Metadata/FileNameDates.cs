using System.Globalization;
using System.Text.RegularExpressions;

namespace PhotoGallery.Core.Metadata;

/// <summary>Dates encoded in camera/phone file names, used when a file has no embedded date.</summary>
public static partial class FileNameDates
{
    /// <summary>Returns the local wall-clock time encoded in the name, if any.</summary>
    public static DateTime? Parse(string fileName, TimeZoneInfo? localZone = null)
    {
        localZone ??= TimeZoneInfo.Local;

        if (ParseUtc(fileName) is { } utc)
            return TimeZoneInfo.ConvertTimeFromUtc(utc, localZone);

        // Samsung / generic Android and screenshots are local: 20260110_120709, IMG_20200805_181521, Screenshot 2021-03-04 101500.
        var m = LocalNameRegex().Match(fileName);
        if (m.Success && TryBuild(m.Groups["d"].Value, m.Groups["t"].Value, out var local))
            return local;

        m = DashedNameRegex().Match(fileName);
        if (m.Success && TryBuild(m.Groups["d"].Value.Replace("-", ""), m.Groups["t"].Value.Replace(".", "").Replace("-", "").Replace("_", ""), out local))
            return local;

        return null;
    }

    /// <summary>
    /// The UTC time in a OneDrive camera upload's (iOS) or a Pixel's name: 20260924_031147076_iOS, PXL_20240418_181647617.
    /// Against the photo's own clock, it says which time zone that clock was in.
    /// </summary>
    public static DateTime? ParseUtc(string fileName)
    {
        var m = UtcNameRegex().Match(fileName);
        return m.Success && TryBuild(m.Groups["d"].Value, m.Groups["t"].Value, out var utc) ? DateTime.SpecifyKind(utc, DateTimeKind.Utc) : null;
    }

    /// <summary>
    /// A day without a time, as people name files and folders: "Wedding 2000-06-01.mp4", "2009-12-12 064.jpg",
    /// "20020830.bmp", a folder "2011-09-24". Only one: a range ("2002-11 to 2002-12-28") isn't a day.
    /// </summary>
    public static DateOnly? ParseDay(string text)
    {
        var days = DayRegex().Matches(text);
        if (days.Count != 1 || MonthRegex().Count(text) > 1) return null;
        var m = days[0];
        var (year, month, day) = (int.Parse(m.Groups["y"].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture));
        return day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;
    }

    private static bool TryBuild(string date, string time, out DateTime value) =>
        DateTime.TryParseExact(date + time, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
        && value.Year is >= 1990 and <= 2100;

    [GeneratedRegex(@"(?:^PXL_|^)(?<d>\d{8})_(?<t>\d{6})\d{3}(?:_iOS|\.|_)", RegexOptions.IgnoreCase)]
    private static partial Regex UtcNameRegex();

    [GeneratedRegex(@"(?:^|[^\d])(?<d>(?:19|20)\d{6})[_-](?<t>\d{6})(?!\d)")]
    private static partial Regex LocalNameRegex();

    [GeneratedRegex(@"(?<d>(?:19|20)\d{2}-\d{2}-\d{2})[ _T-]+(?<t>\d{2}[.\-_]?\d{2}[.\-_]?\d{2})")]
    private static partial Regex DashedNameRegex();

    /// <summary>A year, month and day, with the same separator between them or none, and no digits either side.</summary>
    [GeneratedRegex(@"(?<!\d)(?<y>(?:19|20)\d\d)(?<s>[-_.]?)(?<m>0[1-9]|1[0-2])\k<s>(?<d>0[1-9]|[12]\d|3[01])(?!\d)")]
    private static partial Regex DayRegex();

    /// <summary>A year and month with a separator: two of them make a range.</summary>
    [GeneratedRegex(@"(?<!\d)(?:19|20)\d\d[-_.](?:0[1-9]|1[0-2])(?!\d)")]
    private static partial Regex MonthRegex();
}
