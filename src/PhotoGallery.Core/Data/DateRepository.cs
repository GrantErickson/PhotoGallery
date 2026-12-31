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
                WHERE Id = @Id AND (DateSource = 0 OR DateSource BETWEEN 4 AND 6)
                  AND NOT (DateTaken = @Taken AND UtcOffset IS @UtcOffset AND DateSource = @Source AND DateFromId IS @FromId)
                """, new { e.Id, e.Taken, e.UtcOffset, Source = (int)e.Source, e.FromId }, tx);
        tx.Commit();
        return changed;
    }

    /// <summary>
    /// Gives photos and videos the dates chosen for them (Unix seconds, local wall clock, like Media.DateTaken): kept
    /// whatever their files say, and written into the files by the computer in charge. The first time one's changed,
    /// the date it had is kept, to put back (<see cref="PutBack"/>). A Live Photo's video moves with its photo, by as
    /// much. Returns how many changed (videos that moved with their photos not counted).
    /// </summary>
    public int SetDates(IReadOnlyCollection<DateChange> changes)
    {
        if (changes.Count == 0) return 0;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var chosen = changes.ToDictionary(c => c.Id, c => c.Taken);
        var all = new Dictionary<long, long>(chosen);
        foreach (var chunk in chosen.Keys.Chunk(500))
            foreach (var pair in db.Query<(long Still, long StillTaken, long Video, long VideoTaken)>(
                         """
                         SELECT s.Id, s.DateTaken, v.Id, v.DateTaken FROM Media s JOIN Media v ON v.Id = s.PairedId
                         WHERE s.Id IN @chunk AND s.Motion = 1 AND v.Kind = 2
                         """, new { chunk }, tx))
                if (!chosen.ContainsKey(pair.Video))
                    all[pair.Video] = pair.VideoTaken + (chosen[pair.Still] - pair.StillTaken);

        var changed = 0;
        foreach (var (id, taken) in all)
        {
            var n = db.Execute(
                """
                UPDATE Media SET
                    DateBefore = CASE WHEN DateSource = 7 THEN DateBefore ELSE DateTaken END,
                    UtcOffsetBefore = CASE WHEN DateSource = 7 THEN UtcOffsetBefore ELSE UtcOffset END,
                    DateSourceBefore = CASE WHEN DateSource = 7 THEN DateSourceBefore ELSE DateSource END,
                    DateTaken = @taken, DateSource = 7, DateFromId = NULL, DateWrite = 1
                WHERE Id = @id AND NOT (DateTaken = @taken AND DateSource IN (2, 3, 7)) -- has it already (its file does, if its own)
                """, new { id, taken }, tx);
            if (chosen.ContainsKey(id)) changed += n;
        }
        tx.Commit();
        return changed;
    }

    /// <summary>
    /// Puts back the dates photos had before they were changed by hand (and their Live Photo videos'), to be written
    /// into their files again. One the file held itself (EXIF, a video's own) is its own again; one it didn't (from its
    /// name, an estimate) stays set, so the file and the library keep agreeing. Returns how many changed.
    /// </summary>
    public int PutBack(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return 0;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var changed = 0;
        foreach (var chunk in ids.Chunk(500))
        {
            var videos = db.Query<long>(
                "SELECT PairedId FROM Media WHERE Id IN @chunk AND Motion = 1 AND PairedId IS NOT NULL", new { chunk }, tx).AsList();
            var counted = chunk.ToHashSet();
            foreach (var batch in new[] { chunk, videos.Where(v => !counted.Contains(v)).ToArray() })
            {
                if (batch.Length == 0) continue;
                var n = db.Execute(
                    """
                    UPDATE Media SET
                        DateTaken = DateBefore, UtcOffset = UtcOffsetBefore,
                        DateSource = CASE WHEN DateSourceBefore IN (2, 3) THEN DateSourceBefore ELSE 7 END,
                        DateBefore = CASE WHEN DateSourceBefore IN (2, 3) THEN NULL ELSE DateBefore END,
                        UtcOffsetBefore = CASE WHEN DateSourceBefore IN (2, 3) THEN NULL ELSE UtcOffsetBefore END,
                        DateSourceBefore = CASE WHEN DateSourceBefore IN (2, 3) THEN NULL ELSE DateSourceBefore END,
                        DateWrite = 1
                    WHERE Id IN @batch AND DateSource = 7 AND DateBefore IS NOT NULL
                    """, new { batch }, tx);
                if (batch == chunk) changed += n;
            }
        }
        tx.Commit();
        return changed;
    }

    /// <summary>Dates set by hand waiting to be written into their files, but not <paramref name="skip"/> (tried just now).</summary>
    public List<MediaItem> Waiting(int limit, IReadOnlyCollection<long>? skip = null)
    {
        using var db = database.Open();
        return skip is { Count: > 0 }
            ? db.Query<MediaItem>("SELECT * FROM Media WHERE DateWrite = 1 AND Id NOT IN @skip ORDER BY Id LIMIT @limit", new { limit, skip }).AsList()
            : db.Query<MediaItem>("SELECT * FROM Media WHERE DateWrite = 1 ORDER BY Id LIMIT @limit", new { limit }).AsList();
    }

    public int CountWaiting()
    {
        using var db = database.Open();
        return db.ExecuteScalar<int>("SELECT count(*) FROM Media WHERE DateWrite = 1");
    }

    /// <summary>
    /// Notes what became of writing <paramref name="taken"/> into the file: in it, or kept here only. Nothing changes
    /// if the date was changed again meanwhile (that one's still to be written).
    /// </summary>
    public bool Finish(long id, long taken, DateWrite state)
    {
        using var db = database.Open();
        return db.Execute("UPDATE Media SET DateWrite = @state WHERE Id = @id AND DateWrite = 1 AND DateTaken = @taken",
            new { id, taken, state = (int)state }) > 0;
    }

    /// <summary>A date set by hand to be written into the file again (it was replaced by one made before, say: a compressed video).</summary>
    public void WriteAgain(long id)
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET DateWrite = 1 WHERE Id = @id AND DateSource = 7 AND DateWrite <> 1", new { id });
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
