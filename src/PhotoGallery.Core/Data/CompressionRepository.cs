using Dapper;

namespace PhotoGallery.Core.Data;

public enum CompressionState
{
    Waiting = 0,
    Compressed = 1,
    /// <summary>Not worth it or not possible (already compact, slow motion…); the file is untouched.</summary>
    LeftAsIs = 2,
    /// <summary>Something went wrong; the file is untouched.</summary>
    Failed = 3,
}

public sealed class CompressionRow
{
    public long MediaId { get; init; }
    public CompressionState State { get; init; }
    public long? OriginalSize { get; init; }
    public long? NewSize { get; init; }
    public string? Note { get; init; }
    public string? FileName { get; init; }
}

public sealed record CompressionTotals(int Waiting, int Compressed, long OriginalBytes, long NewBytes, int LeftAsIs, int Failed)
{
    public long SavedBytes => OriginalBytes - NewBytes;
}

/// <summary>Videos to compress in place, one at a time and in the order asked, and what became of each.</summary>
public sealed class CompressionRepository(GalleryDatabase database)
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    /// <summary>
    /// Puts videos on the list (again, if they were left as they were or failed before; compressed ones stay done).
    /// Returns how many are newly waiting.
    /// </summary>
    public int Enqueue(IEnumerable<long> ids)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var now = Now;
        var added = 0;
        foreach (var id in ids)
            added += db.Execute(
                """
                INSERT INTO Compressions (MediaId, State, Queued) SELECT Id, 0, @now FROM Media WHERE Id = @id
                ON CONFLICT(MediaId) DO UPDATE SET State = 0, Queued = excluded.Queued, Finished = NULL, Note = NULL
                WHERE Compressions.State IN (2, 3)
                """, new { id, now }, tx);
        tx.Commit();
        return added;
    }

    /// <summary>The next video to compress (the longest waiting).</summary>
    public long? NextWaiting()
    {
        using var db = database.Open();
        return db.ExecuteScalar<long?>("SELECT MediaId FROM Compressions WHERE State = 0 ORDER BY Queued, MediaId LIMIT 1");
    }

    /// <summary>Can't be done just now (the video is open, say): to the back of the list.</summary>
    public void Postpone(long id, string note)
    {
        using var db = database.Open();
        // After the last one waiting, even if that was put on the list this same second.
        db.Execute(
            """
            UPDATE Compressions SET Queued = max(@now, (SELECT max(Queued) FROM Compressions WHERE State = 0) + 1), Note = @note
            WHERE MediaId = @id AND State = 0
            """, new { id, note, now = Now });
    }

    public void Finish(long id, CompressionState state, long? originalSize = null, long? newSize = null, string? note = null)
    {
        using var db = database.Open();
        db.Execute(
            """
            UPDATE Compressions SET State = @state, Finished = @now, OriginalSize = @originalSize, NewSize = @newSize, Note = @note
            WHERE MediaId = @id
            """, new { id, state = (int)state, originalSize, newSize, note, now = Now });
    }

    /// <summary>Takes the videos not yet done off the list; returns how many.</summary>
    public int CancelWaiting()
    {
        using var db = database.Open();
        return db.Execute("DELETE FROM Compressions WHERE State = 0");
    }

    public int CountWaiting()
    {
        using var db = database.Open();
        return db.ExecuteScalar<int>("SELECT count(*) FROM Compressions WHERE State = 0");
    }

    public CompressionTotals GetTotals()
    {
        using var db = database.Open();
        var row = db.QuerySingle<(long Waiting, long Compressed, long Original, long New, long Left, long Failed)>(
            """
            SELECT coalesce(sum(State = 0), 0), coalesce(sum(State = 1), 0),
                   coalesce(sum(CASE WHEN State = 1 THEN OriginalSize END), 0), coalesce(sum(CASE WHEN State = 1 THEN NewSize END), 0),
                   coalesce(sum(State = 2), 0), coalesce(sum(State = 3), 0)
            FROM Compressions
            """);
        return new CompressionTotals((int)row.Waiting, (int)row.Compressed, row.Original, row.New, (int)row.Left, (int)row.Failed);
    }

    public CompressionRow? Get(long id)
    {
        using var db = database.Open();
        return db.QuerySingleOrDefault<CompressionRow>(
            """
            SELECT c.MediaId, c.State, c.OriginalSize, c.NewSize, c.Note, m.FileName
            FROM Compressions c JOIN Media m ON m.Id = c.MediaId WHERE c.MediaId = @id
            """, new { id });
    }

    /// <summary>Which of these were compressed already.</summary>
    public HashSet<long> GetCompressed(IEnumerable<long> ids)
    {
        using var db = database.Open();
        return db.Query<long>("SELECT MediaId FROM Compressions WHERE State = 1 AND MediaId IN (SELECT value FROM json_each(@ids))",
            new { ids = System.Text.Json.JsonSerializer.Serialize(ids) }).ToHashSet();
    }

    /// <summary>The most recent videos that couldn't be compressed, and why.</summary>
    public List<CompressionRow> GetRecentFailures(int limit)
    {
        using var db = database.Open();
        return db.Query<CompressionRow>(
            """
            SELECT c.MediaId, c.State, c.OriginalSize, c.NewSize, c.Note, m.FileName
            FROM Compressions c JOIN Media m ON m.Id = c.MediaId WHERE c.State = 3
            ORDER BY c.Finished DESC LIMIT @limit
            """, new { limit }).AsList();
    }
}
