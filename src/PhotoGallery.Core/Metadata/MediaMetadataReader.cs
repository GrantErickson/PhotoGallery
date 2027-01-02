using System.Globalization;
using MetadataExtractor;
using MetadataExtractor.Formats.Exif;
using MetadataExtractor.Formats.Exif.Makernotes;
using MetadataExtractor.Formats.Heif;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Metadata;

public sealed class MediaMetadata
{
    public DateTime? Taken { get; set; }
    public DateSource DateSource { get; set; }
    /// <summary>The name says only the day (<see cref="Taken"/> is noon on it).</summary>
    public bool DayOnly { get; set; }
    /// <summary>How far the clock that dated it was ahead of UTC (minutes), when the file says.</summary>
    public int? UtcOffset { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int Orientation { get; set; }
    public long DurationMs { get; set; }
    public string? Make { get; set; }
    public string? Model { get; set; }
    public double? Latitude { get; set; }
    public double? Longitude { get; set; }
    /// <summary>Apple Live Photo content identifier (still MakerNote or MOV metadata).</summary>
    public string? ContentId { get; set; }
    public long MotionOffset { get; set; }
    public long MotionLength { get; set; }
    /// <summary>iOS writes EXIF UserComment "Screenshot" on screenshots.</summary>
    public bool ScreenshotHint { get; set; }
}

/// <summary>Extracts the metadata the gallery indexes. Never throws for a bad file; returns what it could read.</summary>
public static class MediaMetadataReader
{
    /// <param name="fileName">The name to take a date from when the file has none (a copy being checked goes by the original's).</param>
    public static MediaMetadata Read(string path, MediaKind kind, string? fileName = null)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
            return Read(stream, path, kind, fileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Read(Stream.Null, path, kind, fileName); // the name's date, if it has one
        }
    }

    /// <summary>The same from the file's content in <paramref name="stream"/> (a new version of it, say, not yet saved).</summary>
    /// <param name="path">The file's name and type.</param>
    public static MediaMetadata Read(Stream stream, string path, MediaKind kind, string? fileName = null)
    {
        fileName ??= Path.GetFileName(path);
        var result = new MediaMetadata();
        try
        {
            if (stream.Length > 0)
            {
                if (kind == MediaKind.Video)
                    ReadVideo(stream, path, result);
                else
                    ReadImage(stream, path, result);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ImageProcessingException or ArgumentException or InvalidOperationException or IndexOutOfRangeException or OverflowException or FormatException or NotSupportedException)
        {
            // Corrupt or unsupported: fall through to the name/mtime date below.
        }

        if (result.Taken is null) FromName(fileName, result);
        else if (result is { Taken: { } taken, UtcOffset: null } && FileNameDates.ParseUtc(fileName) is { } utc)
            result.UtcOffset = OffsetBetween(taken, utc);
        return result;
    }

    /// <summary>The date in the name, if it has one: a moment, or a day alone (noon on it, <see cref="MediaMetadata.DayOnly"/>).</summary>
    private static void FromName(string fileName, MediaMetadata result)
    {
        if (FileNameDates.Parse(fileName) is { } fromName && IsPlausible(fromName))
            (result.Taken, result.DateSource) = (fromName, DateSource.FileName);
        else if (FileNameDates.ParseDay(fileName) is { } day && day.ToDateTime(Noon) is var noon && IsPlausible(noon))
            (result.Taken, result.DateSource, result.DayOnly) = (noon, DateSource.FileName, true);
    }

    private static readonly TimeOnly Noon = new(12, 0);

    /// <summary>
    /// The clock's zone from its time and the real time (a name in UTC): a whole number of quarter hours, else
    /// (the name isn't the moment it was taken) none.
    /// </summary>
    internal static int? OffsetBetween(DateTime clock, DateTime utc)
    {
        var seconds = (clock - utc).TotalSeconds;
        var minutes = (int)Math.Round(seconds / 900) * 15;
        return Math.Abs(seconds - minutes * 60) <= 120 && minutes is >= -12 * 60 and <= 14 * 60 ? minutes : null;
    }

    /// <summary>Metadata for a file whose content must not be read (cloud-only placeholder): the name's date only.</summary>
    public static MediaMetadata FromNameOnly(string path)
    {
        var result = new MediaMetadata();
        FromName(Path.GetFileName(path), result);
        return result;
    }

    private static void ReadVideo(Stream stream, string path, MediaMetadata result)
    {
        if (!MediaFormats.IsQuickTimeFamily(path) || QuickTimeReader.Read(stream) is not { } qt) return;

        result.DurationMs = qt.DurationMs;
        result.Width = qt.Width;
        result.Height = qt.Height;
        result.ContentId = qt.ContentIdentifier;
        result.Make = qt.Make;
        result.Model = qt.Model;
        result.Latitude = qt.Latitude;
        result.Longitude = qt.Longitude;
        if (qt.AppleCreationDate is { } apple && IsPlausible(apple.DateTime))
            (result.Taken, result.DateSource, result.UtcOffset) = (apple.DateTime, DateSource.Container, (int)apple.Offset.TotalMinutes); // wall clock where it was shot
        else if (qt.CreatedUtc is { } utc && IsPlausible(utc.ToLocalTime()))
            (result.Taken, result.DateSource, result.UtcOffset) = (utc.ToLocalTime(), DateSource.Container, (int)TimeZoneInfo.Local.GetUtcOffset(utc).TotalMinutes);
    }

    private static void ReadImage(Stream stream, string path, MediaMetadata result)
    {
        var directories = ImageMetadataReader.ReadMetadata(stream);

        var ifd0 = directories.OfType<ExifIfd0Directory>().FirstOrDefault();
        var sub = directories.OfType<ExifSubIfdDirectory>().FirstOrDefault();

        if (sub is not null && sub.TryGetDateTime(ExifDirectoryBase.TagDateTimeOriginal, out var taken) && IsPlausible(taken))
            (result.Taken, result.DateSource, result.UtcOffset) = (taken, DateSource.Exif, ParseOffset(sub.GetString(ExifDirectoryBase.TagTimeZoneOriginal)));
        else if (ifd0 is not null && ifd0.TryGetDateTime(ExifDirectoryBase.TagDateTime, out taken) && IsPlausible(taken))
            (result.Taken, result.DateSource, result.UtcOffset) = (taken, DateSource.Exif, ParseOffset(sub?.GetString(ExifDirectoryBase.TagTimeZone)));

        if (sub?.GetDescription(ExifDirectoryBase.TagUserComment) is { } comment && comment.Contains("Screenshot", StringComparison.OrdinalIgnoreCase))
            result.ScreenshotHint = true;

        if (ifd0 is not null)
        {
            result.Make = Clean(ifd0.GetString(ExifDirectoryBase.TagMake));
            result.Model = Clean(ifd0.GetString(ExifDirectoryBase.TagModel));
            if (ifd0.TryGetInt32(ExifDirectoryBase.TagOrientation, out var orientation)) result.Orientation = orientation;
        }

        if (HeicPicture(directories) is var (heicWidth, heicHeight))
            (result.Width, result.Height) = (heicWidth, heicHeight);
        else
        {
            (result.Width, result.Height) = FindDimensions(directories, sub);
            // EXIF orientations 5-8 are rotated 90/270 degrees; store display dimensions.
            if (result.Orientation is >= 5 and <= 8) (result.Width, result.Height) = (result.Height, result.Width);
        }

        var gps = directories.OfType<GpsDirectory>().FirstOrDefault()?.GetGeoLocation();
        if (gps is { IsZero: false } g && !double.IsNaN(g.Latitude))
            (result.Latitude, result.Longitude) = (g.Latitude, g.Longitude);

        result.ContentId = Clean(directories.OfType<AppleMakernoteDirectory>().FirstOrDefault()
            ?.GetString(AppleMakernoteDirectory.TagContentIdentifier));

        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".jpg" or ".jpeg" or ".heic" && MotionPhotoLocator.Locate(stream) is var (offset, length))
            (result.MotionOffset, result.MotionLength) = (offset, length);
    }

    /// <summary>
    /// A HEIC's picture as it's shown: the size of its main picture, turned as the file says. Its EXIF keeps the
    /// size the camera took even after the phone crops it (a 16:9 shot, an edit), so it isn't asked.
    /// </summary>
    private static (int Width, int Height)? HeicPicture(IReadOnlyList<MetadataExtractor.Directory> directories)
    {
        var main = directories.OfType<HeicImagePropertiesDirectory>().FirstOrDefault(d =>
            d.TryGetInt32(HeicImagePropertiesDirectory.TagImageWidth, out var w) && w > 0 &&
            d.TryGetInt32(HeicImagePropertiesDirectory.TagImageHeight, out var h) && h > 0);
        if (main is null) return null;
        var (width, height) = (main.GetInt32(HeicImagePropertiesDirectory.TagImageWidth), main.GetInt32(HeicImagePropertiesDirectory.TagImageHeight));
        return main.TryGetInt32(HeicImagePropertiesDirectory.TagRotation, out var turned) && turned is 90 or 270 ? (height, width) : (width, height);
    }

    private static (int, int) FindDimensions(IReadOnlyList<MetadataExtractor.Directory> directories, ExifSubIfdDirectory? sub)
    {
        if (sub is not null && sub.TryGetInt32(ExifDirectoryBase.TagExifImageWidth, out var w) &&
            sub.TryGetInt32(ExifDirectoryBase.TagExifImageHeight, out var h) && w > 0 && h > 0)
            return (w, h);

        // Fall back to the largest "Image Width/Height" any format directory reports (JPEG, PNG, HEIC ispe, BMP, GIF...).
        var best = (0, 0);
        foreach (var dir in directories)
        {
            int? dw = null, dh = null;
            foreach (var tag in dir.Tags)
            {
                if (tag.Name.EndsWith("Image Width", StringComparison.Ordinal) && dir.TryGetInt32(tag.Type, out var tw)) dw = tw;
                else if (tag.Name.EndsWith("Image Height", StringComparison.Ordinal) && dir.TryGetInt32(tag.Type, out var th)) dh = th;
            }
            if (dw is > 0 && dh is > 0 && (long)dw.Value * dh.Value > (long)best.Item1 * best.Item2)
                best = (dw.Value, dh.Value);
        }
        return best;
    }

    /// <summary>EXIF's OffsetTime tags: "-07:00", "+05:30"; null for anything else.</summary>
    internal static int? ParseOffset(string? value)
    {
        value = value?.Trim('\0', ' ');
        if (value is not { Length: 6 } || value[0] is not ('+' or '-') || value[3] != ':'
            || !int.TryParse(value.AsSpan(1, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var hours)
            || !int.TryParse(value.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var minutes)
            || minutes >= 60)
            return null;
        var offset = (hours * 60 + minutes) * (value[0] == '-' ? -1 : 1);
        return offset is >= -12 * 60 and <= 14 * 60 ? offset : null;
    }

    /// <summary>Rejects corrupt dates (the library has JPEGs whose EXIF says 3913) so the next source is used.</summary>
    internal static bool IsPlausible(DateTime taken) => taken.Year >= 1900 && taken <= DateTime.Now.AddDays(2);

    private static string? Clean(string? s)
    {
        s = s?.Trim('\0', ' ');
        return string.IsNullOrEmpty(s) ? null : s;
    }
}
