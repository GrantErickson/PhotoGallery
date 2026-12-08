namespace PhotoGallery.Core.Media;

public enum MediaKind
{
    Photo = 1,
    Video = 2,
    Raw = 3,
}

/// <summary>How a still's motion (Live Photo / Motion Photo) can be played, if at all.</summary>
public enum MotionSource
{
    None = 0,
    /// <summary>iPhone still paired with a local .MOV by Apple content identifier.</summary>
    LocalPair = 1,
    /// <summary>Android motion photo: MP4 embedded at <c>MotionOffset</c>/<c>MotionLength</c> in the file.</summary>
    Embedded = 2,
    /// <summary>iPhone Live Photo whose video exists only in OneDrive (Graph content?format=video).</summary>
    Cloud = 3,
    /// <summary>Looked like a Live Photo but OneDrive had no video for it.</summary>
    CloudMissing = 4,
}

/// <summary>Where an item's DateTaken came from.</summary>
public enum DateSource
{
    /// <summary>The file has no date: the earliest its file said (created or last written), never moved later.</summary>
    FileModified = 0,
    /// <summary>A date in the file's name (a day alone, as in "Wedding 2000-06-01.mp4", is taken at noon).</summary>
    FileName = 1,
    Container = 2,
    Exif = 3,
    /// <summary>
    /// Estimated (<see cref="DateEstimator"/>; the file has no date, and nothing is written to it): a copy of a photo
    /// that has its own date (DateFromId), which it takes.
    /// </summary>
    EstimatedFromCopy = 4,
    /// <summary>Estimated: between the photos numbered before and after it in its folder (DateFromId the nearer).</summary>
    EstimatedFromNeighbours = 5,
    /// <summary>Estimated: noon on the day its folder's name says ("2011-09-24").</summary>
    EstimatedFromFolder = 6,
}

public static class DateSources
{
    /// <summary>Worked out by <see cref="DateEstimator"/>, not read from the file.</summary>
    public static bool IsEstimate(this DateSource source) => source >= DateSource.EstimatedFromCopy;

    /// <summary>Read from the file itself (its metadata or its name): a date others can be dated from.</summary>
    public static bool IsOwn(this DateSource source) => source is DateSource.FileName or DateSource.Container or DateSource.Exif;
}

/// <summary>Where an item's Latitude/Longitude came from.</summary>
public enum LocationSource
{
    /// <summary>The file's own GPS (or no location at all).</summary>
    File = 0,
    /// <summary>Estimated from a located photo taken around the same time (<see cref="Places.LocationEstimator"/>); never written to files.</summary>
    Estimated = 1,
    /// <summary>An estimate removed by hand: no location, and none is estimated again.</summary>
    Removed = 2,
}
