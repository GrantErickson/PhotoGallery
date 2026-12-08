using System.Text.RegularExpressions;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Metadata;
using PhotoGallery.Core.Similarity;

namespace PhotoGallery.Core.Media;

/// <summary>A photo or video as dating sees it: where it is, its shape, and its date and where that came from.</summary>
public sealed record DatedFile(long Id, string Path, long Taken, DateSource Source, int Width, int Height, int? UtcOffset = null)
{
    /// <summary>No date of its own (only the file's time, or an estimate): one to date.</summary>
    public bool NeedsDate => Source == DateSource.FileModified || Source.IsEstimate();
}

/// <summary>A date worked out for a file without one (local wall clock, Unix seconds like Media.DateTaken).</summary>
public sealed record DateEstimate(long Id, long Taken, int? UtcOffset, DateSource Source, long? FromId);

/// <summary>
/// Dates for photos and videos that don't have one of their own: no date inside, none in the name (scans, pictures
/// saved from messages or the web, copies made with the metadata stripped). They'd otherwise go by the file's time,
/// which is when it was copied or downloaded, often years later. From the surest clue to the least:
/// <list type="number">
/// <item>A copy of a photo that has its date (<see cref="FindCopies"/>): the same picture, the same shape, saved again
/// (another size or format, or a "(2)" name). It takes the original's date, and sits next to it.</item>
/// <item>Its numbered neighbours in the folder (IMG_0041 and IMG_0043 for IMG_0042, or IMG_0042.MOV): between their
/// dates, when they're no more than two days apart.</item>
/// <item>A day in its folder's name ("2011-09-24"): noon that day, when the folder's dated photos were taken then (a
/// folder Windows imported to is named for the day of the import).</item>
/// </list>
/// A year folder ("Camera Roll\2001") has the last word: a clue that would put it in another year is passed over.
/// <para>
/// Tried on the library by hiding the dates of photos that have them: the numbered neighbours were within a day 99.6% of
/// the time. Photos that only look alike (the most similar ones, without being the same picture) were within a day only
/// half the time and years out a third of it, so they aren't a clue, and neither is location: a file that lost its
/// date lost its location with it (9 of 7,300).
/// </para>
/// </summary>
public static partial class DateEstimator
{
    /// <summary>How alike (CLIP cosine) a copy must look; small pictures of different scenes reach 0.95.</summary>
    public const double CopySimilarity = 0.96;
    /// <summary>How far a copy's shape (long side ÷ short side) may be from its original's: a crop isn't a copy.</summary>
    public const double ShapeTolerance = 0.01;
    /// <summary>How many numbers away a neighbour may be.</summary>
    public const int NumberGap = 10;
    /// <summary>How far apart the neighbours before and after may be (seconds): further, and no one can say when between.</summary>
    public const long NeighbourSpan = 2 * 86400;

    /// <summary>The dates for the files that need one and have a clue (those without keep what they have).</summary>
    /// <param name="files">The library (files with their own dates are what the others are dated from).</param>
    /// <param name="copies">Each file's original, from <see cref="FindCopies"/>.</param>
    public static List<DateEstimate> Estimate(IReadOnlyList<DatedFile> files, IReadOnlyDictionary<long, long> copies)
    {
        var byId = files.ToDictionary(f => f.Id);
        var series = Series(files);
        var folders = files.Where(f => f.Source.IsOwn())
            .GroupBy(f => System.IO.Path.GetDirectoryName(f.Path) ?? "", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(f => f.Taken).ToList(), StringComparer.OrdinalIgnoreCase);
        var estimates = new List<DateEstimate>();
        foreach (var file in files.Where(f => f.NeedsDate))
        {
            var year = YearOf(file.Path);
            var estimate = InYear(FromCopy(file, copies, byId), year)
                           ?? InYear(Between(file, series), year)
                           ?? InYear(FromFolder(file, folders), year);
            if (estimate is not null) estimates.Add(estimate);
        }
        return estimates;
    }

    private static DateEstimate? InYear(DateEstimate? estimate, int? year) =>
        estimate is null || year is null || DateTime.UnixEpoch.AddSeconds(estimate.Taken).Year == year ? estimate : null;

    private static DateEstimate? FromCopy(DatedFile file, IReadOnlyDictionary<long, long> copies, Dictionary<long, DatedFile> byId) =>
        copies.TryGetValue(file.Id, out var id) && byId.TryGetValue(id, out var original) && original.Source.IsOwn()
            ? new DateEstimate(file.Id, original.Taken, original.UtcOffset, DateSource.EstimatedFromCopy, original.Id)
            : null;

    /// <summary>Files with their own dates and a number at the end of the name, by folder and what comes before the number.</summary>
    private static Dictionary<string, List<(int Number, DatedFile File)>> Series(IReadOnlyList<DatedFile> files)
    {
        var series = new Dictionary<string, List<(int, DatedFile)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.Where(f => f.Source.IsOwn()))
            if (Numbered(file) is { } numbered)
            {
                if (!series.TryGetValue(numbered.Key, out var list)) series[numbered.Key] = list = [];
                list.Add((numbered.Number, file));
            }
        foreach (var list in series.Values) list.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return series;
    }

    private static (string Key, int Number)? Numbered(DatedFile file)
    {
        var m = NumberedRegex().Match(System.IO.Path.GetFileNameWithoutExtension(file.Path));
        return m.Success
            ? (System.IO.Path.GetDirectoryName(file.Path) + "\n" + m.Groups["p"].Value, int.Parse(m.Groups["n"].Value, System.Globalization.CultureInfo.InvariantCulture))
            : null;
    }

    /// <summary>
    /// Between the nearest numbered neighbours with dates of their own, one each side (one with the same number, the
    /// other half of a Live Photo say, is both), by number.
    /// </summary>
    private static DateEstimate? Between(DatedFile file, Dictionary<string, List<(int Number, DatedFile File)>> series)
    {
        if (Numbered(file) is not { } numbered || !series.TryGetValue(numbered.Key, out var list)) return null;
        var n = numbered.Number;
        (int Number, DatedFile File)? before = null, after = null;
        foreach (var entry in list)
        {
            if (entry.Number <= n && n - entry.Number <= NumberGap) before = entry;
            if (entry.Number >= n && entry.Number - n <= NumberGap) { after = entry; break; }
        }
        if (before is not { } b || after is not { } a) return null;
        var span = a.File.Taken - b.File.Taken;
        if (span is < 0 or > NeighbourSpan) return null; // out of order, or days apart: no telling when between
        var taken = a.Number == b.Number ? b.File.Taken : b.File.Taken + span * (n - b.Number) / (a.Number - b.Number);
        var nearer = n - b.Number <= a.Number - n ? b.File : a.File;
        return new DateEstimate(file.Id, taken, nearer.UtcOffset, DateSource.EstimatedFromNeighbours, nearer.Id);
    }

    /// <summary>
    /// Noon on the day its folder is named for, when the photos there that have their own dates were mostly taken that
    /// day (give or take one), and its own time isn't on it already. Photos imported in Windows go in a folder named
    /// for the day they were imported ("2016-09-03 001"), with photos from months before: the photos in it show it.
    /// </summary>
    private static DateEstimate? FromFolder(DatedFile file, Dictionary<string, List<long>> folders)
    {
        var dir = System.IO.Path.GetDirectoryName(file.Path) ?? "";
        if (FileNameDates.ParseDay(System.IO.Path.GetFileName(dir)) is not { } day) return null;
        if (file.Source == DateSource.FileModified && DateOnly.FromDateTime(DateTime.UnixEpoch.AddSeconds(file.Taken)) == day) return null;
        var noon = MediaRepository.ToUnix(day.ToDateTime(new TimeOnly(12, 0)));
        if (!folders.TryGetValue(dir, out var dates) || dates.Count(t => Math.Abs(t - noon) <= 36 * 3600) * 2 < dates.Count) return null;
        return new DateEstimate(file.Id, noon, null, DateSource.EstimatedFromFolder, null);
    }

    /// <summary>
    /// The year its folders say it's from: the nearest named for a year alone ("Camera Roll\2001"). Not a day's folder:
    /// an import's is named for the day it was imported, not taken.
    /// </summary>
    internal static int? YearOf(string path)
    {
        foreach (var folder in Folders(path))
            if (YearRegex().IsMatch(folder)) return int.Parse(folder, System.Globalization.CultureInfo.InvariantCulture);
        return null;
    }

    /// <summary>The names of the folders it's in, the nearest first.</summary>
    private static IEnumerable<string> Folders(string path)
    {
        for (var dir = System.IO.Path.GetDirectoryName(path); !string.IsNullOrEmpty(dir); dir = System.IO.Path.GetDirectoryName(dir))
            if (System.IO.Path.GetFileName(dir) is { Length: > 0 } name) yield return name;
    }

    /// <summary>
    /// The copies among the files that need a date: each one's original, a file with its own date that is the same
    /// picture (embeddings at least <see cref="CopySimilarity"/> alike), the same shape, and saved again rather than
    /// shot again (another size or format, or a copy's name: two same-size shots alike are a burst). The most alike wins.
    /// </summary>
    public static Dictionary<long, long> FindCopies(IReadOnlyList<DatedFile> files, SimilarityIndex index)
    {
        var targets = files.Where(f => f.NeedsDate && f.Width > 0 && f.Height > 0 && index.Contains(f.Id)).ToList();
        if (targets.Count == 0) return [];
        var vectors = targets.Select(t => index.VectorOf(t.Id).ToArray()).ToArray();
        var byShape = new Dictionary<int, List<int>>();
        for (var i = 0; i < targets.Count; i++)
        {
            var shape = ShapeBucket(targets[i]);
            if (!byShape.TryGetValue(shape, out var list)) byShape[shape] = list = [];
            list.Add(i);
        }
        var dated = files.Where(f => f.Source.IsOwn() && f.Width > 0 && f.Height > 0).ToDictionary(f => f.Id);
        var threshold = (int)Math.Ceiling(CopySimilarity * 127 * 127);
        var best = new (long Id, int Score)[targets.Count];
        var gate = new Lock();
        index.VisitAll((id, vector) =>
        {
            if (!dated.TryGetValue(id, out var original)) return;
            var shape = ShapeBucket(original);
            for (var bucket = shape - 1; bucket <= shape + 1; bucket++)
            {
                if (!byShape.TryGetValue(bucket, out var list)) continue;
                foreach (var i in list)
                {
                    var score = Embedding.Dot(vectors[i], vector);
                    if (score < threshold || !IsCopy(targets[i], original)) continue;
                    lock (gate)
                        if (score > best[i].Score || score == best[i].Score && id < best[i].Id) best[i] = (id, score);
                }
            }
        });
        var copies = new Dictionary<long, long>();
        for (var i = 0; i < targets.Count; i++)
            if (best[i].Id != 0) copies[targets[i].Id] = best[i].Id;
        return copies;
    }

    /// <summary>The same shape and saved again: another size or format, or a copy's name.</summary>
    internal static bool IsCopy(DatedFile copy, DatedFile original)
    {
        if (Math.Abs(Math.Log(Shape(copy) / Shape(original))) > Math.Log(1 + ShapeTolerance)) return false;
        return (long)copy.Width * copy.Height != (long)original.Width * original.Height
               || !string.Equals(System.IO.Path.GetExtension(copy.Path), System.IO.Path.GetExtension(original.Path), StringComparison.OrdinalIgnoreCase)
               || Duplicates.DuplicateFinder.IsCopyName(System.IO.Path.GetFileName(copy.Path))
               || Duplicates.DuplicateFinder.IsCopyName(System.IO.Path.GetFileName(original.Path));
    }

    /// <summary>Long side over short side (turned or not, a copy is the same shape).</summary>
    private static double Shape(DatedFile file) => (double)Math.Max(file.Width, file.Height) / Math.Min(file.Width, file.Height);

    /// <summary>Shapes in steps of 1%: a copy's is in its original's step or the next one either side.</summary>
    private static int ShapeBucket(DatedFile file) => (int)Math.Floor(Math.Log(Shape(file)) / Math.Log(1 + ShapeTolerance));

    /// <summary>A name ending in a number of 3 to 5 digits (IMG_0042, jvn011, 2009-12-12 064), and what comes before it.</summary>
    [GeneratedRegex(@"^(?<p>(?:.*\D)?)(?<n>\d{3,5})$")]
    private static partial Regex NumberedRegex();

    [GeneratedRegex(@"^(?:19|20)\d\d$")]
    private static partial Regex YearRegex();
}
