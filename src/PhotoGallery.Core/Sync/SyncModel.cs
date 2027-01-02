using System.Globalization;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// When (milliseconds since 1970, by that computer's clock) and on which computer something happened. Later wins; at the
/// same time, the computer whose id sorts later, so every computer decides the same way.
/// </summary>
public readonly record struct Stamp(long Clock, string Computer) : IComparable<Stamp>
{
    public int CompareTo(Stamp other)
    {
        var c = Clock.CompareTo(other.Clock);
        return c != 0 ? c : string.CompareOrdinal(Computer, other.Computer);
    }

    public static bool operator >(Stamp a, Stamp b) => a.CompareTo(b) > 0;
    public static bool operator <(Stamp a, Stamp b) => a.CompareTo(b) < 0;

    /// <summary>The later of two, either of which may be missing.</summary>
    public static Stamp? Max(Stamp? a, Stamp? b) => a is not { } x ? b : b is not { } y ? a : x > y ? x : y;

    /// <summary>As the files write it: <c>2026-12-29T10:14:03.512Z Kitchen-3f2a</c>.</summary>
    public override string ToString() => $"{Time(Clock)} {Computer}";

    public static Stamp Parse(string text)
    {
        var space = text.IndexOf(' ');
        if (space <= 0) throw new FormatException($"Not a stamp: {text}");
        return new Stamp(ParseTime(text[..space]), text[(space + 1)..]);
    }

    /// <summary>A time as the files write it (UTC, to the millisecond).</summary>
    public static string Time(long clock) =>
        DateTimeOffset.FromUnixTimeMilliseconds(clock).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    public static long ParseTime(string text) =>
        DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal).ToUnixTimeMilliseconds();
}

/// <summary>What a <see cref="SyncReplica.SyncAsync"/> did, so the app can show it and refresh what changed.</summary>
public sealed class SyncResult
{
    /// <summary>Changes written to this computer's change files.</summary>
    public int Written { get; set; }

    /// <summary>Batches of changes read from other computers, and the changes in them taken in here.</summary>
    public int BatchesRead { get; set; }
    public int Read { get; set; }

    /// <summary>Changes that couldn't be written here (see the log).</summary>
    public int Skipped { get; set; }

    /// <summary>Items that changed (or arrived), and items that left the library.</summary>
    public HashSet<long> Media { get; } = [];
    public HashSet<long> Removed { get; } = [];

    /// <summary>Items whose thumbnail is out of date here: edited elsewhere, or another computer packed a newer one.</summary>
    public HashSet<long> Thumbnails { get; } = [];

    /// <summary>Items whose embedding changed or went (for the similarity index in memory).</summary>
    public HashSet<long> Embeddings { get; } = [];

    /// <summary>People who changed, or whose faces did: the picture kept of each here may be out of date.</summary>
    public HashSet<long> People { get; } = [];

    public HashSet<string> Tables { get; } = new(StringComparer.Ordinal);

    /// <summary>Computers that write a newer format than this version reads: it needs updating to take in their changes.</summary>
    public HashSet<string> NewerFormat { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Computers whose next change file is gone (deleted once a full copy had it): this computer was away too long, and
    /// must be rebuilt from the latest copy.
    /// </summary>
    public HashSet<string> Behind { get; } = new(StringComparer.Ordinal);

    public bool Changed => Read > 0;
}
