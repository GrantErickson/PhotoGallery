using Dapper;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Similarity;

namespace PhotoGallery.Core.Data;

/// <summary>
/// Dates for photos and videos without one of their own (<see cref="DateEstimator"/>), kept in Media.DateTaken with an
/// estimated DateSource and DateFromId, so the timeline and everything else go by them. Never written to the files.
/// </summary>
public sealed class DateRepository(GalleryDatabase database)
{
    /// <summary>
    /// Estimates a date for every photo and video that has none of its own and a clue to one (screenshots aside: their
    /// file's time is when they were taken); returns how many changed. An estimate with no clue left stays as it was.
    /// </summary>
    /// <param name="index">Embeddings, to find copies of photos that have their dates; without it, copies aren't looked for.</param>
    public int EstimateAll(SimilarityIndex? index)
    {
        List<DatedFile> files;
        using (var db = database.Open())
            files = db.Query<Row>(
                    "SELECT Id, Path, DateTaken, DateSource, Width, Height, UtcOffset FROM Media WHERE IsHidden = 0 AND IsScreenshot = 0")
                .Select(r => new DatedFile(r.Id, r.Path, r.DateTaken, (DateSource)r.DateSource, (int)r.Width, (int)r.Height, (int?)r.UtcOffset))
                .ToList();
        var copies = index is null ? [] : DateEstimator.FindCopies(files, index);
        return Save(DateEstimator.Estimate(files, copies));
    }

    /// <summary>Stores the estimates that differ from what's there (on files still without a date of their own); returns how many.</summary>
    public int Save(IReadOnlyCollection<DateEstimate> estimates)
    {
        if (estimates.Count == 0) return 0;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var changed = 0;
        foreach (var e in estimates)
            changed += db.Execute(
                """
                UPDATE Media SET DateTaken = @Taken, UtcOffset = @UtcOffset, DateSource = @Source, DateFromId = @FromId
                WHERE Id = @Id AND (DateSource = 0 OR DateSource >= 4)
                  AND NOT (DateTaken = @Taken AND UtcOffset IS @UtcOffset AND DateSource = @Source AND DateFromId IS @FromId)
                """, new { e.Id, e.Taken, e.UtcOffset, Source = (int)e.Source, e.FromId }, tx);
        tx.Commit();
        return changed;
    }

    private sealed class Row
    {
        public long Id { get; init; }
        public string Path { get; init; } = "";
        public long DateTaken { get; init; }
        public long DateSource { get; init; }
        public long Width { get; init; }
        public long Height { get; init; }
        public long? UtcOffset { get; init; }
    }
}
