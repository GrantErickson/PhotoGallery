using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Data;

public sealed record IndexedFile(long Id, long FileSize, long FileModified, bool OnlineOnly = false, DateSource DateSource = DateSource.Exif);

public sealed class FolderRow
{
    public long Id { get; init; }
    public long? ParentId { get; init; }
    public string Path { get; init; } = "";
    public string Name { get; init; } = "";
}

public sealed class LibraryStats
{
    /// <summary>Everything the library shows: photos, videos and screenshots, without the video halves of Live Photos.</summary>
    public long Total { get; init; }
    public long Photos { get; init; }
    public long Videos { get; init; }
    public long Screenshots { get; init; }
    /// <summary>Photos that are records of things (receipts, documents, screens…), not screenshots.</summary>
    public long UtilityShots { get; init; }
    public long LocalPairs { get; init; }
    public long Embedded { get; init; }
    public long Cloud { get; init; }
}

public sealed class MediaRepository(GalleryDatabase database)
{
    private const string SummaryColumns =
        "m.Id, m.Kind, m.DateTaken, m.Motion, m.Rating, m.DurationMs, m.IsScreenshot, EXISTS (SELECT 1 FROM Edits e WHERE e.MediaId = m.Id) AS IsEdited, " +
        "m.DerivedFromId IS NOT NULL AS IsDerived, m.Quality, m.MomentId, " +
        "(SELECT CAST(round((min(f.BoxX) + max(f.BoxX + f.BoxW)) * 5000) AS INTEGER) * 100000 + CAST(round((min(f.BoxY) + max(f.BoxY + f.BoxH)) * 5000) AS INTEGER) " +
        "FROM MediaFaces f WHERE f.MediaId = m.Id AND f.BoxX IS NOT NULL) AS FaceFocus";

    // ---------- Indexing ----------

    public Dictionary<string, IndexedFile> GetIndexState()
    {
        using var db = database.Open();
        var rows = db.Query<(string Path, long Id, long FileSize, long FileModified, long OnlineOnly, long DateSource)>(
            "SELECT Path, Id, FileSize, FileModified, OnlineOnly, DateSource FROM Media");
        var map = new Dictionary<string, IndexedFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in rows) map[r.Path] = new IndexedFile(r.Id, r.FileSize, r.FileModified, r.OnlineOnly != 0, (DateSource)r.DateSource);
        return map;
    }

    /// <summary>A photo's size in pixels as the library read it; 0 × 0 when it isn't known (or there's no such photo).</summary>
    public (int Width, int Height) GetSize(long id)
    {
        using var db = database.Open();
        return db.QueryFirstOrDefault<(int, int)>("SELECT COALESCE(Width, 0), COALESCE(Height, 0) FROM Media WHERE Id = @id", new { id });
    }

    public string? GetSyncValue(string key)
    {
        using var db = database.Open();
        return db.ExecuteScalar<string?>("SELECT Value FROM SyncState WHERE Key = @key", new { key });
    }

    public void SetSyncValue(string key, string? value)
    {
        using var db = database.Open();
        db.Execute("INSERT INTO SyncState (Key, Value) VALUES (@key, @value) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value", new { key, value });
    }

    /// <summary>
    /// Notes that these files are only in OneDrive now, not on this computer's disk (their space was freed up), so nothing
    /// reads them and makes OneDrive download them. Each computer's own: not a change for the others.
    /// </summary>
    public void MarkOnlineOnly(IReadOnlyCollection<long> ids)
    {
        if (ids.Count == 0) return;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        foreach (var chunk in ids.Chunk(500)) db.Execute("UPDATE Media SET OnlineOnly = 1 WHERE Id IN @chunk", new { chunk }, tx);
        tx.Commit();
    }

    public Dictionary<string, long> GetFolderIds()
    {
        using var db = database.Open();
        return db.Query<(string Path, long Id)>("SELECT Path, Id FROM Folders")
            .ToDictionary(r => r.Path, r => r.Id, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Returns the id of the folder, creating it and any missing ancestors up to (and including) <paramref name="root"/>.</summary>
    public long EnsureFolder(SqliteConnection db, SqliteTransaction tx, Dictionary<string, long> cache, string folder, string root)
    {
        folder = Path.TrimEndingDirectorySeparator(folder);
        if (cache.TryGetValue(folder, out var id)) return id;

        long? parentId = null;
        var isRoot = string.Equals(folder, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
        if (!isRoot && Path.GetDirectoryName(folder) is { } parent)
            parentId = EnsureFolder(db, tx, cache, parent, root);

        var name = isRoot ? folder : Path.GetFileName(folder);
        // In a shared library, an id made from the path: another computer adding the same folder makes the same row.
        id = db.ExecuteScalar<long>(
            """
            INSERT INTO Folders (Id, ParentId, Path, Name) VALUES (@newId, @parentId, @folder, @name)
            ON CONFLICT(Path) DO UPDATE SET ParentId = excluded.ParentId
            RETURNING Id
            """, new { newId = Sync.SyncIds.ForFolder(db, tx, folder, database.Paths), parentId, folder, name }, tx);
        cache[folder] = id;
        return id;
    }

    /// <summary>
    /// Inserts or updates files by path. Rating, album membership and tags survive a re-index, and so does an estimated
    /// (or removed) location unless the file now has its own. A file with no date of its own keeps an estimated date, and
    /// otherwise the earliest it was given: changing a file (OneDrive rewrites its time when it's made a favorite there)
    /// doesn't move it in the timeline. A video at the same size is the same video (<see cref="SameFile"/>): what was
    /// worked out from it, and put in OneDrive for it, stays.
    /// </summary>
    public void Upsert(SqliteConnection db, SqliteTransaction tx, MediaItem item, string folderPath)
    {
        // In a shared library a new file gets an id made from its path, so another computer adding it makes the same row
        // (0, unshared: the next number).
        item.Id = Sync.SyncIds.ForMedia(db, tx, item.Path, database.Paths) ?? 0;
        item.Id = db.ExecuteScalar<long>(
            $"""
            INSERT INTO Media (Id, FolderId, Path, FileName, FileSize, FileModified, Kind, DateTaken, UtcOffset, DateSource, Width,
                               Height, Orientation, DurationMs, CameraMake, CameraModel, Latitude, Longitude, IsScreenshot,
                               ContentId, MotionOffset, MotionLength, Motion, OnlineOnly)
            VALUES (nullif(@Id, 0), @FolderId, @Path, @FileName, @FileSize, @FileModified, @Kind, @DateTaken, @UtcOffset, @DateSource, @Width,
                    @Height, @Orientation, @DurationMs, @CameraMake, @CameraModel, @Latitude, @Longitude, @IsScreenshot,
                    @ContentId, @MotionOffset, @MotionLength, @Motion, @OnlineOnly)
            ON CONFLICT(Path) DO UPDATE SET
                QuickHash = CASE WHEN {SameFile} THEN Media.QuickHash END,
                PerceptualHash = CASE WHEN {SameFile} THEN Media.PerceptualHash END,
                Sharpness = CASE WHEN {SameFile} THEN Media.Sharpness END,
                Utility = CASE WHEN {SameFile} THEN Media.Utility END,
                Quality = CASE WHEN {SameFile} THEN Media.Quality END,
                PoiId = CASE WHEN excluded.Latitude IS NULL AND Media.LocationSource <> 0
                               OR Media.Latitude IS excluded.Latitude AND Media.Longitude IS excluded.Longitude THEN Media.PoiId END,
                FolderId = excluded.FolderId, FileName = excluded.FileName, FileSize = excluded.FileSize,
                FileModified = excluded.FileModified, Kind = excluded.Kind,
                -- A date set by hand (7) stays, whatever the file says. No date in the file: an estimate (4-6) stays (until
                -- estimated again), and the file's own time never moves later.
                DateTaken = CASE WHEN Media.DateSource = 7 THEN Media.DateTaken
                                 WHEN excluded.DateSource <> 0 THEN excluded.DateTaken
                                 WHEN Media.DateSource BETWEEN 4 AND 6 THEN Media.DateTaken
                                 WHEN Media.DateSource = 0 THEN min(Media.DateTaken, excluded.DateTaken)
                                 ELSE excluded.DateTaken END,
                UtcOffset = CASE WHEN Media.DateSource = 7 OR excluded.DateSource = 0 AND Media.DateSource BETWEEN 4 AND 6
                                 THEN Media.UtcOffset ELSE excluded.UtcOffset END,
                DateSource = CASE WHEN Media.DateSource = 7 OR excluded.DateSource = 0 AND Media.DateSource BETWEEN 4 AND 6
                                  THEN Media.DateSource ELSE excluded.DateSource END,
                DateFromId = CASE WHEN excluded.DateSource = 0 AND Media.DateSource BETWEEN 4 AND 6 THEN Media.DateFromId END,
                Width = excluded.Width, Height = excluded.Height,
                Orientation = excluded.Orientation, DurationMs = excluded.DurationMs, CameraMake = excluded.CameraMake,
                CameraModel = excluded.CameraModel,
                -- The file's GPS wins; without any, an estimated location (or a removed one) stays until it's estimated again.
                Latitude = CASE WHEN excluded.Latitude IS NULL AND Media.LocationSource <> 0 THEN Media.Latitude ELSE excluded.Latitude END,
                Longitude = CASE WHEN excluded.Latitude IS NULL AND Media.LocationSource <> 0 THEN Media.Longitude ELSE excluded.Longitude END,
                LocationSource = CASE WHEN excluded.Latitude IS NULL THEN Media.LocationSource ELSE 0 END,
                LocationAccuracy = CASE WHEN excluded.Latitude IS NULL THEN Media.LocationAccuracy END,
                LocationFromId = CASE WHEN excluded.Latitude IS NULL THEN Media.LocationFromId END,
                IsScreenshot = excluded.IsScreenshot, ContentId = excluded.ContentId,
                MotionOffset = excluded.MotionOffset, MotionLength = excluded.MotionLength, OnlineOnly = excluded.OnlineOnly,
                -- Pairing/cloud state is owned by RecomputeMotion; only embedded motion comes from the file itself.
                Motion = CASE WHEN excluded.MotionLength > 0 THEN 2 WHEN Media.Motion = 2 THEN 0 ELSE Media.Motion END
            RETURNING Id
            """, item, tx);

        PlaceRepository.Refile(db, tx, item.Id);
        db.Execute(
            """
            UPDATE Transcripts SET FileModified = @FileModified WHERE MediaId = @Id AND @Kind = 2 AND FileSize = @FileSize AND FileModified <> @FileModified;
            UPDATE PhotoText SET FileModified = @FileModified WHERE MediaId = @Id AND @Kind = 2 AND FileSize = @FileSize AND FileModified <> @FileModified;
            UPDATE Embeddings SET FileModified = @FileModified WHERE MediaId = @Id AND @Kind = 2 AND FileSize = @FileSize AND FileModified <> @FileModified;
            UPDATE ThumbPacks SET FileModified = @FileModified WHERE MediaId = @Id AND @Kind = 2 AND FileSize = @FileSize AND FileModified <> @FileModified;
            UPDATE PublishedCaptions SET FileModified = @FileModified WHERE MediaId = @Id AND @Kind = 2 AND FileSize = @FileSize AND FileModified <> @FileModified;
            DELETE FROM Transcripts WHERE MediaId = @Id AND (FileSize <> @FileSize OR FileModified <> @FileModified);
            DELETE FROM PhotoText WHERE MediaId = @Id AND (FileSize <> @FileSize OR FileModified <> @FileModified);
            DELETE FROM Embeddings WHERE MediaId = @Id AND (FileSize <> @FileSize OR FileModified <> @FileModified);
            DELETE FROM MediaFts WHERE rowid = @Id;
            INSERT INTO MediaFts (rowid, Name, Folder, Tags, Camera, Speech, PhotoText)
            VALUES (@Id, @FileName, @folderPath,
                    trim(coalesce((SELECT group_concat(t.Name, ' ') FROM MediaTags mt JOIN Tags t ON t.Id = mt.TagId WHERE mt.MediaId = @Id), '') || ' ' ||
                         coalesce((SELECT group_concat(pp.Name, ' ') FROM MediaFaces f JOIN People pp ON pp.Id = f.PersonId WHERE f.MediaId = @Id AND pp.Name IS NOT NULL), '') || ' ' ||
                         coalesce((SELECT group_concat(pl.Name, ' ') FROM MediaPlaces mp JOIN Places pl ON pl.Id = mp.PlaceId WHERE mp.MediaId = @Id), '') || ' ' ||
                         coalesce((SELECT po.Name || ' ' || po.Kind FROM Media mm JOIN Pois po ON po.Id = mm.PoiId WHERE mm.Id = @Id), '')),
                    trim(coalesce(@CameraMake, '') || ' ' || coalesce(@CameraModel, '')),
                    (SELECT Text FROM Transcripts WHERE MediaId = @Id),
                    (SELECT nullif(Text, '') FROM PhotoText WHERE MediaId = @Id));
            """, new { item.Id, item.FileName, folderPath, item.CameraMake, item.CameraModel, item.FileSize, item.FileModified, item.Kind }, tx);
    }

    /// <summary>
    /// The row's file is the one indexed before: the same size and time, or for a video the same size alone. OneDrive
    /// gives a video a new time when it changes its own details of it (captions published there), and a video's picture
    /// or sound doesn't change without its size changing. A photo can (turned on its side, one byte), so it goes by both.
    /// </summary>
    private const string SameFile =
        "Media.FileSize = excluded.FileSize AND (Media.FileModified = excluded.FileModified OR Media.Kind = 2 AND excluded.Kind = 2)";

    /// <summary>
    /// The file is about to be replaced by one with the same picture and sound in less space (a compressed video): the row
    /// takes on the new size and date, and what was worked out from the old file (transcript, text, what it looks like)
    /// stays valid for it, so nothing is done again. Hashes of the bytes are dropped. False, with nothing changed, if
    /// the row isn't at the old size and date any more.
    /// </summary>
    /// <param name="samePicture">Only the file's details changed (a date written into it): the picture's hash, its
    /// thumbnail and the captions published for it stay valid too.</param>
    public bool CarryOverFileChange(long id, long oldSize, long oldModified, long newSize, long newModified, bool samePicture = false)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var args = new { id, oldSize, oldModified, newSize, newModified };
        if (db.Execute(
                $"""
                UPDATE Media SET FileSize = @newSize, FileModified = @newModified, QuickHash = NULL{(samePicture ? "" : ", PerceptualHash = NULL")}
                WHERE Id = @id AND FileSize = @oldSize AND FileModified = @oldModified
                """, args, tx) == 0)
            return false;
        string[] tables = samePicture
            ? ["Transcripts", "PhotoText", "Embeddings", "ThumbPacks", "PublishedCaptions"]
            : ["Transcripts", "PhotoText", "Embeddings"];
        foreach (var table in tables)
            db.Execute($"""
                UPDATE {table} SET FileSize = @newSize, FileModified = @newModified
                WHERE MediaId = @id AND FileSize = @oldSize AND FileModified = @oldModified
                """, args, tx);
        tx.Commit();
        return true;
    }

    /// <summary>Takes items out of the library (their tags, faces, album entries and so on go with them).</summary>
    public void Remove(IReadOnlyCollection<long> ids)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        Delete(db, tx, ids);
        tx.Commit();
    }

    /// <summary>
    /// Raised when items leave the library (deleted here, gone from disk, or a folder removed), so anything cached by
    /// id can be dropped: SQLite hands the ids of the newest removed rows to the next new files.
    /// </summary>
    public event Action<IReadOnlyCollection<long>>? Removed;

    public void Delete(SqliteConnection db, SqliteTransaction tx, IEnumerable<long> ids)
    {
        var list = ids.ToList();
        foreach (var chunk in list.Chunk(500))
        {
            db.Execute("DELETE FROM MediaFts WHERE rowid IN @chunk", new { chunk }, tx);
            db.Execute("DELETE FROM Media WHERE Id IN @chunk", new { chunk }, tx);
        }
        if (list.Count > 0) Removed?.Invoke(list);
    }

    /// <summary>Forgets everything under a library root that was removed from settings (files are untouched).</summary>
    public void RemoveRoot(string root)
    {
        root = Indexing.LibraryIndexer.LongPath(root); // paths are stored in long form
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        using (var db = database.Open())
        using (var tx = db.BeginTransaction())
        {
            var ids = db.Query<long>("SELECT Id FROM Media WHERE substr(Path, 1, length(@prefix)) = @prefix COLLATE NOCASE", new { prefix }, tx);
            Delete(db, tx, ids);
            db.Execute("DELETE FROM Folders WHERE Path = @root COLLATE NOCASE OR substr(Path, 1, length(@prefix)) = @prefix COLLATE NOCASE",
                new { root = Path.TrimEndingDirectorySeparator(root), prefix }, tx);
            tx.Commit();
        }
        RecomputeMotion();
    }

    /// <summary>
    /// Recomputes Live Photo / motion state for the whole library:
    /// local JPG/HEIC + MOV pairs by Apple content identifier (MOV is hidden from the grid),
    /// Android embedded motion, and iPhone stills whose video only exists in OneDrive: the ones OneDrive says are Live
    /// Photos (CloudLive) or, until it has said, stills with an Apple content identifier (which many plain photos have too).
    /// </summary>
    /// <remarks>
    /// Works out every row's state first and writes only the rows it changes: a shared library notes every write as a
    /// change for the other computers, and this runs after each indexing pass.
    /// </remarks>
    public void RecomputeMotion()
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        db.Execute(
            """
            CREATE TEMP TABLE IF NOT EXISTS Pairs (StillId INTEGER PRIMARY KEY, VideoId INTEGER);
            DELETE FROM Pairs;
            INSERT INTO Pairs (StillId, VideoId)
            SELECT s.Id,
                   (SELECT v.Id FROM Media v
                     WHERE v.ContentId = s.ContentId AND v.Kind = 2 AND v.DurationMs <= 10000 AND v.DerivedFromId IS NULL
                     ORDER BY (v.FolderId = s.FolderId) DESC, v.Id LIMIT 1)
            FROM Media s
            WHERE s.Kind IN (1, 3) AND s.ContentId IS NOT NULL;
            DELETE FROM Pairs WHERE VideoId IS NULL;

            -- Each row as it should be. Motion 1-3 are worked out again from scratch (Base: 0 for them); other values
            -- (CloudMissing, said by OneDrive) stay. A still in a pair is a LocalPair pointing at its video; a video in
            -- one is hidden, pointing at its first still; embedded motion, then OneDrive's Live Photos, for the rest.
            CREATE TEMP TABLE IF NOT EXISTS MotionState (Id INTEGER PRIMARY KEY, Motion INTEGER, PairedId INTEGER, IsHidden INTEGER);
            DELETE FROM MotionState;
            INSERT INTO MotionState (Id, Motion, PairedId, IsHidden)
            SELECT m.Id,
                   CASE WHEN ps.StillId IS NOT NULL THEN 1
                        WHEN b.Base = 0 AND m.MotionLength > 0 THEN 2
                        WHEN b.Base = 0 AND m.Kind = 1 AND pv.VideoId IS NULL
                             AND (m.CloudLive = 1 OR m.CloudLive IS NULL AND m.ContentId IS NOT NULL) THEN 3
                        ELSE b.Base END,
                   coalesce(ps.VideoId, pv.StillId),
                   CASE WHEN pv.VideoId IS NOT NULL THEN 1 WHEN m.IsHidden = 1 THEN 0 ELSE m.IsHidden END
            FROM Media m
            JOIN (SELECT Id, CASE WHEN Motion IN (1, 2, 3) THEN 0 ELSE Motion END AS Base FROM Media) b ON b.Id = m.Id
            LEFT JOIN Pairs ps ON ps.StillId = m.Id
            LEFT JOIN (SELECT VideoId, min(StillId) AS StillId FROM Pairs GROUP BY VideoId) pv ON pv.VideoId = m.Id;

            UPDATE Media SET Motion = s.Motion, PairedId = s.PairedId, IsHidden = s.IsHidden
              FROM MotionState s
             WHERE s.Id = Media.Id
               AND (Media.Motion IS NOT s.Motion OR Media.PairedId IS NOT s.PairedId OR Media.IsHidden IS NOT s.IsHidden);
            """, transaction: tx);
        tx.Commit();
    }

    // ---------- Browsing ----------

    public List<MediaSummary> Query(MediaFilter filter)
    {
        var (sql, parameters) = BuildQuery(filter, SummaryColumns);
        using var db = database.Open();
        var items = db.Query<MediaSummary>(sql, parameters).AsList();
        return filter is { OnePerMoment: true, MomentId: null } ? BestOfEachMoment(db, items) : items;
    }

    /// <summary>Just the ids and moments of what <see cref="Query"/> lists (without one per moment), in its order: light enough to load beside it.</summary>
    public List<(long Id, long? MomentId)> QueryKeys(MediaFilter filter)
    {
        var (sql, parameters) = BuildQuery(filter, "m.Id, m.MomentId");
        using var db = database.Open();
        return db.Query<(long, long?)>(sql, parameters).AsList();
    }

    public long Count(MediaFilter filter)
    {
        if (filter is { OnePerMoment: true, MomentId: null }) return Query(filter).Count;
        var (sql, parameters) = BuildQuery(filter, "count(*)", ordered: false);
        using var db = database.Open();
        return db.ExecuteScalar<long>(sql, parameters);
    }

    /// <summary>
    /// Of the photos of each moment that are in the list, only the best (the highest rated, then the best looking, then
    /// the first listed), where it is in the list, with its moment's size: a photo hidden by the other filters doesn't
    /// stand for its moment, but the size counts every photo of it (they're all shown when the moment is opened).
    /// </summary>
    private static List<MediaSummary> BestOfEachMoment(SqliteConnection db, List<MediaSummary> items)
    {
        var best = new Dictionary<long, MediaSummary>();
        foreach (var item in items)
            if (item.MomentId is { } moment && (!best.TryGetValue(moment, out var current) || Better(item, current)))
                best[moment] = item;
        if (best.Count == 0) return items;
        // A few moments (an opened gap): just theirs; else all of them at once.
        var sizes = (best.Count <= 500
                ? db.Query<(long Moment, int Size)>(
                    "SELECT MomentId, count(*) FROM Media WHERE MomentId IN @moments AND IsHidden = 0 GROUP BY MomentId", new { moments = best.Keys })
                : db.Query<(long Moment, int Size)>(
                    "SELECT MomentId, count(*) FROM Media WHERE MomentId IS NOT NULL AND IsHidden = 0 GROUP BY MomentId"))
            .ToDictionary(s => s.Moment, s => s.Size);
        var kept = new List<MediaSummary>(items.Count);
        foreach (var item in items)
        {
            if (item.MomentId is { } moment)
            {
                if (!ReferenceEquals(best[moment], item)) continue;
                item.MomentSize = sizes.GetValueOrDefault(moment, 1);
            }
            kept.Add(item);
        }
        return kept;

        static bool Better(MediaSummary a, MediaSummary b) =>
            a.Rating != b.Rating ? a.Rating > b.Rating : (a.Quality ?? 0) > (b.Quality ?? 0);
    }

    /// <summary>
    /// A screenshot or a utility shot (a receipt, a document, a screen…), unless chosen otherwise by hand: the photos
    /// that are records of things rather than memories. Utility scores come from <see cref="Similarity.UtilityShots"/>.
    /// </summary>
    internal static readonly string Clutter =
        $"coalesce(m.UtilityOverride, m.IsScreenshot = 1 OR m.Utility >= {Similarity.UtilityShots.Threshold.ToString(System.Globalization.CultureInfo.InvariantCulture)}, 0) = 1";

    /// <summary><see cref="Similarity.PhotoQuality.Rank"/> in SQL: the level a photo's stars give it, or else its score.</summary>
    private static readonly string QualityRank = string.Create(System.Globalization.CultureInfo.InvariantCulture,
        $"CASE WHEN m.Rating >= 3 THEN m.Rating - 2 WHEN m.Rating > 0 THEN -1 WHEN m.Quality >= {Similarity.PhotoQuality.Best} THEN 3 " +
        $"WHEN m.Quality >= {Similarity.PhotoQuality.Great} THEN 2 WHEN m.Quality >= {Similarity.PhotoQuality.Good} THEN 1 ELSE 0 END");

    internal static (string Sql, DynamicParameters Parameters) BuildQuery(MediaFilter f, string columns, bool ordered = true)
    {
        var p = new DynamicParameters();
        var sql = new StringBuilder($"SELECT {columns} FROM ");
        if (f.Ids is { } ids)
        {
            // json_each avoids SQLite's parameter limit for big lists, and its key keeps their order. CROSS JOIN makes
            // the list the outer loop (looked up by id); left to the planner it scanned the library once per id.
            sql.Append("json_each(@idsJson) listed CROSS JOIN Media m ON m.Id = listed.value");
            p.Add("idsJson", System.Text.Json.JsonSerializer.Serialize(ids));
        }
        else sql.Append("Media m");
        if (f.AlbumId is { } albumId)
        {
            sql.Append(" JOIN AlbumMedia am ON am.MediaId = m.Id AND am.AlbumId = @albumId");
            p.Add("albumId", albumId);
        }
        sql.Append(" WHERE m.IsHidden = 0");

        switch (f.Kinds)
        {
            case KindFilter.Photos: sql.Append(" AND m.Kind IN (1, 3)"); break;
            case KindFilter.Videos: sql.Append(" AND m.Kind = 2"); break;
        }
        // Screenshots and utility shots are left out of the main flow, but always shown when browsing a folder or album.
        if (f.ScreenshotsOnly) sql.Append($" AND {Clutter}");
        else if (!f.IncludeScreenshots && f.FolderId is null && f.AlbumId is null) sql.Append($" AND NOT {Clutter}");
        if (f.MotionOnly) sql.Append(" AND m.Motion IN (1, 2, 3)");
        if (f.EditedOnly) sql.Append(" AND m.Id IN (SELECT MediaId FROM Edits)");
        if (f.SharpnessBelow is { } sharpness)
        {
            sql.Append(" AND m.Sharpness >= 0 AND m.Sharpness < @sharpness");
            p.Add("sharpness", sharpness);
        }
        if (f.MinRating > 0)
        {
            sql.Append(" AND m.Rating >= @minRating");
            p.Add("minRating", f.MinRating);
        }
        if (f.MinQuality is { } quality)
        {
            // A photo you've rated goes by its stars, the rest by how good they look.
            sql.Append(" AND (CASE WHEN m.Rating > 0 THEN m.Rating >= @minStars ELSE m.Quality >= @minQuality END)");
            p.Add("minQuality", quality);
            p.Add("minStars", Similarity.PhotoQuality.StarsFor(quality));
        }
        if (f.FolderId is { } folderId)
        {
            if (f.IncludeSubfolders)
                sql.Append("""
                     AND m.FolderId IN (WITH RECURSIVE sub(Id) AS (SELECT @folderId UNION ALL
                       SELECT f.Id FROM Folders f JOIN sub ON f.ParentId = sub.Id) SELECT Id FROM sub)
                    """);
            else
                sql.Append(" AND m.FolderId = @folderId");
            p.Add("folderId", folderId);
        }
        if (f.TagId is { } tagId)
        {
            sql.Append(" AND m.Id IN (SELECT MediaId FROM MediaTags WHERE TagId = @tagId)");
            p.Add("tagId", tagId);
        }
        if (f.PlaceId is { } placeId)
        {
            sql.Append(" AND m.Id IN (SELECT MediaId FROM MediaPlaces WHERE PlaceId = @placeId)");
            p.Add("placeId", placeId);
        }
        if (f.MomentId is { } momentId)
        {
            sql.Append(" AND m.MomentId = @momentId");
            p.Add("momentId", momentId);
        }
        if (f.PersonId is { } personId)
        {
            sql.Append(" AND m.Id IN (SELECT MediaId FROM MediaFaces WHERE PersonId = @personId)");
            p.Add("personId", personId);
        }
        var n = 0;
        foreach (var person in f.People ?? [])
        {
            sql.Append($" AND m.Id IN (SELECT MediaId FROM MediaFaces WHERE PersonId = @person{n})");
            p.Add($"person{n++}", person);
        }
        if (ToFtsQuery(f.Text) is { } fts)
        {
            sql.Append(" AND m.Id IN (SELECT rowid FROM MediaFts WHERE MediaFts MATCH @fts)");
            p.Add("fts", fts);
        }
        if (f.From is { } from)
        {
            sql.Append(" AND m.DateTaken >= @from");
            p.Add("from", ToUnix(from));
        }
        if (f.To is { } to)
        {
            sql.Append(" AND m.DateTaken < @to");
            p.Add("to", ToUnix(to));
        }
        if (f.MonthDay is { } monthDay)
        {
            sql.Append(" AND strftime('%m-%d', m.DateTaken, 'unixepoch') = @monthDay");
            p.Add("monthDay", $"{monthDay.Month:00}-{monthDay.Day:00}");
        }
        if (f.Bounds is { } bounds)
        {
            var (south, west, north, east) = bounds;
            sql.Append(" AND m.Latitude BETWEEN @south AND @north AND m.Longitude BETWEEN @west AND @east");
            p.AddDynamicParams(new { south, west, north, east });
        }
        if (f.Located) sql.Append(" AND m.Latitude IS NOT NULL");

        if (ordered)
            sql.Append(f.Order == MediaOrder.BestLooking ? $" ORDER BY {QualityRank} DESC, m.Quality IS NULL, m.Quality DESC, m.DateTaken DESC, m.Id DESC"
                : f.AlbumId is not null ? " ORDER BY am.SortOrder, m.DateTaken"
                : f.Order == MediaOrder.Blurriest ? " ORDER BY m.Sharpness, m.DateTaken DESC"
                : f.Order == MediaOrder.Listed && f.Ids is not null ? " ORDER BY listed.key"
                : f.Order == MediaOrder.Oldest ? " ORDER BY m.DateTaken, m.Id"
                : " ORDER BY m.DateTaken DESC, m.Id DESC");
        return (sql.ToString(), p);
    }

    /// <summary>Items whose words match (names, folders, tags, people, places, cameras, text, speech), best match first.</summary>
    public List<long> SearchWords(string text, int limit = 20_000)
    {
        if (ToFtsQuery(text) is not { } fts) return [];
        using var db = database.Open();
        return db.Query<long>("SELECT rowid FROM MediaFts WHERE MediaFts MATCH @fts ORDER BY rank LIMIT @limit", new { fts, limit }).AsList();
    }

    /// <summary>Each word becomes a quoted prefix term; all terms must match.</summary>
    internal static string? ToFtsQuery(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var terms = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Replace("\"", ""))
            .Where(t => t.Length > 0)
            .Select(t => $"\"{t}\"*");
        var query = string.Join(' ', terms);
        return query.Length == 0 ? null : query;
    }

    public static long ToUnix(DateTime local) => (long)(DateTime.SpecifyKind(local, DateTimeKind.Utc) - DateTime.UnixEpoch).TotalSeconds;

    public MediaItem? Get(long id)
    {
        using var db = database.Open();
        return db.QuerySingleOrDefault<MediaItem>("SELECT * FROM Media WHERE Id = @id", new { id });
    }

    /// <summary>OneDrive's name for where the photo was taken ("Medical Lake, WA"), if it has one.</summary>
    public string? GetPlaceTag(long id)
    {
        using var db = database.Open();
        return db.ExecuteScalar<string?>(
            "SELECT t.Name FROM MediaTags mt JOIN Tags t ON t.Id = mt.TagId WHERE mt.MediaId = @id AND t.TagType = 3 ORDER BY length(t.Name) DESC LIMIT 1", new { id });
    }

    public string? GetPath(long id)
    {
        using var db = database.Open();
        return db.ExecuteScalar<string?>("SELECT Path FROM Media WHERE Id = @id", new { id });
    }

    public string? GetFolderPath(long folderId)
    {
        using var db = database.Open();
        return db.ExecuteScalar<string?>("SELECT Path FROM Folders WHERE Id = @folderId", new { folderId });
    }

    public List<FolderRow> GetFolders()
    {
        using var db = database.Open();
        return db.Query<FolderRow>("SELECT Id, ParentId, Path, Name FROM Folders ORDER BY Path").AsList();
    }

    /// <summary>
    /// Every located photo/video (not screenshots or utility shots) for the map: id, latitude, longitude, and whether
    /// the location is only an estimate.
    /// </summary>
    public List<(long Id, double Latitude, double Longitude, bool Approximate)> GetGeoPoints()
    {
        using var db = database.Open();
        return db.Query<(long, double, double, bool)>(
            $"SELECT m.Id, m.Latitude, m.Longitude, m.LocationSource = 1 FROM Media m WHERE m.Latitude IS NOT NULL AND m.Longitude IS NOT NULL AND m.IsHidden = 0 AND NOT {Clutter}").AsList();
    }

    /// <summary>Where every photo and video with a location was taken (their own or an estimated one), screenshots and utility shots too.</summary>
    public List<(long Id, double Latitude, double Longitude)> GetLocations()
    {
        using var db = database.Open();
        return db.Query<(long, double, double)>(
            "SELECT Id, Latitude, Longitude FROM Media WHERE Latitude IS NOT NULL AND Longitude IS NOT NULL AND IsHidden = 0").AsList();
    }

    /// <summary>These items, newest first.</summary>
    public List<long> NewestFirst(IEnumerable<long> ids)
    {
        using var db = database.Open();
        return db.Query<long>(
            "SELECT m.Id FROM json_each(@ids) listed CROSS JOIN Media m ON m.Id = listed.value WHERE m.IsHidden = 0 ORDER BY m.DateTaken DESC, m.Id DESC",
            new { ids = System.Text.Json.JsonSerializer.Serialize(ids) }).AsList();
    }

    public void SetRating(IEnumerable<long> ids, int rating)
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET Rating = @rating WHERE Id IN @ids", new { rating = Math.Clamp(rating, 0, 5), ids });
    }

    public void SetDerivedFrom(long id, long originalId)
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET DerivedFromId = @originalId WHERE Id = @id", new { id, originalId });
    }

    public void SetOneDriveItemId(long id, string itemId)
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET OneDriveItemId = @itemId WHERE Id = @id", new { id, itemId });
    }

    /// <summary>Photos whose sharpness hasn't been measured (newest first).</summary>
    public List<(long Id, string Path)> GetSharpnessBacklog(int count)
    {
        using var db = database.Open();
        return db.Query<(long, string)>(
            """
            SELECT Id, Path FROM Media
            WHERE Sharpness IS NULL AND Kind IN (1, 3) AND IsHidden = 0 AND OnlineOnly = 0
            ORDER BY DateTaken DESC LIMIT @count
            """, new { count }).AsList();
    }

    /// <summary>Stores sharpness scores (-1 = couldn't be measured).</summary>
    public void SetSharpness(IReadOnlyCollection<(long Id, double Score)> scores)
    {
        if (scores.Count == 0) return;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        foreach (var (id, score) in scores)
            db.Execute("UPDATE Media SET Sharpness = @score WHERE Id = @id", new { id, score = Math.Round(score, 2) }, tx);
        tx.Commit();
    }

    /// <summary>Photos measured so far, how many there are to measure, and how many look blurry.</summary>
    public (long Done, long Total, long Blurry) GetSharpnessProgress()
    {
        using var db = database.Open();
        return db.QuerySingle<(long, long, long)>(
            """
            SELECT coalesce(sum(Sharpness IS NOT NULL), 0), count(*), coalesce(sum(Sharpness >= 0 AND Sharpness < @blurry), 0)
            FROM Media WHERE Kind IN (1, 3) AND IsHidden = 0 AND OnlineOnly = 0
            """, new { blurry = Imaging.Sharpness.BlurryBelow });
    }

    /// <summary>Photos with an embedding of their current file (videos aren't utility shots).</summary>
    private static readonly string Scorable =
        $"""
        FROM Media m JOIN Embeddings e ON e.MediaId = m.Id AND e.FileSize = m.FileSize AND e.FileModified = m.FileModified
                                        AND length(e.Vector) = {Similarity.Embedding.Dimensions}
        WHERE m.IsHidden = 0 AND m.Kind IN (1, 3)
        """;

    /// <summary>
    /// Photos with an embedding but no utility score yet (or all of them), with the other hints: how many words were
    /// read in them (text in photos) and how many faces OneDrive found.
    /// </summary>
    public List<(long Id, int Words, int Faces)> GetUtilityBacklog(bool scoredToo = false)
    {
        using var db = database.Open();
        return db.Query<(long, int, int)>(
            $"""
            SELECT m.Id,
                   coalesce((SELECT CASE WHEN p.Text = '' THEN 0
                                         ELSE length(replace(p.Text, char(10), ' ')) - length(replace(replace(p.Text, char(10), ' '), ' ', '')) + 1 END
                             FROM PhotoText p WHERE p.MediaId = m.Id), 0),
                   (SELECT count(*) FROM MediaFaces f WHERE f.MediaId = m.Id)
            {Scorable}{(scoredToo ? "" : " AND m.Utility IS NULL")}
            """).AsList();
    }

    public void SetUtility(IReadOnlyCollection<(long Id, double Score)> scores)
    {
        if (scores.Count == 0) return;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        foreach (var (id, score) in scores)
            db.Execute("UPDATE Media SET Utility = @score WHERE Id = @id", new { id, score = Math.Round(score, 4) }, tx);
        tx.Commit();
    }

    /// <summary>Forgets every utility score (the way of scoring changed): they're worked out again.</summary>
    public void ResetUtility()
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET Utility = NULL WHERE Utility IS NOT NULL");
    }

    /// <summary>Chosen by hand: true a utility shot (left out like screenshots), false not one (even a screenshot), null as found.</summary>
    public void SetUtilityOverride(IEnumerable<long> ids, bool? utility)
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET UtilityOverride = @value WHERE Id IN @ids", new { ids, value = utility is null ? (int?)null : utility.Value ? 1 : 0 });
    }

    /// <summary>Of these, how many are utility shots (screenshots included) and how many of them were chosen by hand.</summary>
    public (long Utility, long Chosen) GetUtilityState(IReadOnlyCollection<long> ids)
    {
        using var db = database.Open();
        return db.QuerySingle<(long, long)>(
            $"""
            SELECT coalesce(sum({Clutter}), 0), coalesce(sum(m.UtilityOverride IS NOT NULL), 0)
            FROM json_each(@ids) listed CROSS JOIN Media m ON m.Id = listed.value
            """, new { ids = System.Text.Json.JsonSerializer.Serialize(ids) });
    }

    /// <summary>Photos scored, photos there are to score (those with an embedding), and how many are utility shots.</summary>
    public (long Done, long Total, long Utility) GetUtilityProgress()
    {
        using var db = database.Open();
        return db.QuerySingle<(long, long, long)>(
            $"""
            SELECT coalesce(sum(m.Utility IS NOT NULL), 0), count(*), coalesce(sum(m.IsScreenshot = 0 AND {Clutter}), 0)
            {Scorable}
            """);
    }

    /// <summary>Photos and videos with an embedding of their current file (a video's is of its thumbnail).</summary>
    private static readonly string Embedded =
        $"""
        FROM Media m JOIN Embeddings e ON e.MediaId = m.Id AND e.FileSize = m.FileSize AND e.FileModified = m.FileModified
                                        AND length(e.Vector) = {Similarity.Embedding.Dimensions}
        WHERE m.IsHidden = 0
        """;

    /// <summary>Items with an embedding but no quality score yet (<see cref="Similarity.PhotoQuality"/>).</summary>
    public List<long> GetQualityBacklog()
    {
        using var db = database.Open();
        return db.Query<long>($"SELECT m.Id {Embedded} AND m.Quality IS NULL").AsList();
    }

    public void SetQuality(IReadOnlyCollection<(long Id, double Score)> scores)
    {
        if (scores.Count == 0) return;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        foreach (var (id, score) in scores)
            db.Execute("UPDATE Media SET Quality = @score WHERE Id = @id", new { id, score = Math.Round(score, 3) }, tx);
        tx.Commit();
    }

    /// <summary>Forgets every quality score (the way of scoring changed): they're worked out again.</summary>
    public void ResetQuality()
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET Quality = NULL WHERE Quality IS NOT NULL");
    }

    /// <summary>
    /// Items scored for quality, items there are to score (those with an embedding), and how many of those in the
    /// timeline (not utility shots) are great or better, and best.
    /// </summary>
    public (long Done, long Total, long Great, long Best) GetQualityProgress()
    {
        using var db = database.Open();
        return db.QuerySingle<(long, long, long, long)>(
            $"""
            SELECT coalesce(sum(m.Quality IS NOT NULL), 0), count(*),
                   coalesce(sum(m.Quality >= @great AND NOT {Clutter}), 0), coalesce(sum(m.Quality >= @best AND NOT {Clutter}), 0)
            {Embedded}
            """, new { great = Similarity.PhotoQuality.Great, best = Similarity.PhotoQuality.Best });
    }

    /// <summary>Every photo (not videos), in the order taken: what <see cref="Similarity.Moments"/> groups.</summary>
    public List<(long Id, long Taken)> GetMomentCandidates()
    {
        using var db = database.Open();
        return db.Query<(long, long)>("SELECT Id, DateTaken FROM Media WHERE IsHidden = 0 AND Kind IN (1, 3) ORDER BY DateTaken, Id").AsList();
    }

    /// <summary>
    /// Sets every photo's moment: the ones given join theirs, every other photo is on its own. Only what changed is
    /// written; returns how many photos changed.
    /// </summary>
    public int SetMoments(IReadOnlyDictionary<long, long> moments)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var current = db.Query<(long Id, long Moment)>("SELECT Id, MomentId FROM Media WHERE MomentId IS NOT NULL", transaction: tx)
            .ToDictionary(c => c.Id, c => c.Moment);
        var changed = 0;
        foreach (var (id, moment) in moments)
            if (!current.TryGetValue(id, out var was) || was != moment)
                changed += db.Execute("UPDATE Media SET MomentId = @moment WHERE Id = @id", new { id, moment }, tx);
        foreach (var id in current.Keys)
            if (!moments.ContainsKey(id))
                changed += db.Execute("UPDATE Media SET MomentId = NULL WHERE Id = @id", new { id }, tx);
        tx.Commit();
        return changed;
    }

    /// <summary>How many photos a moment has.</summary>
    public int GetMomentSize(long momentId)
    {
        using var db = database.Open();
        return db.ExecuteScalar<int>("SELECT count(*) FROM Media WHERE MomentId = @momentId AND IsHidden = 0", new { momentId });
    }

    /// <summary>Moments in the timeline (not utility shots), and how many photos are in them.</summary>
    public (long Moments, long Photos) GetMomentStats()
    {
        using var db = database.Open();
        return db.QuerySingle<(long, long)>(
            $"SELECT count(DISTINCT m.MomentId), count(m.MomentId) FROM Media m WHERE m.MomentId IS NOT NULL AND m.IsHidden = 0 AND NOT {Clutter}");
    }

    public void SetMotion(long id, MotionSource motion)
    {
        using var db = database.Open();
        db.Execute("UPDATE Media SET Motion = @motion WHERE Id = @id", new { id, motion });
    }

    public long CountEdited()
    {
        using var db = database.Open();
        return db.ExecuteScalar<long>("SELECT count(*) FROM Edits");
    }

    public LibraryStats GetStats()
    {
        using var db = database.Open();
        return db.QuerySingle<LibraryStats>(
            $"""
            SELECT
              coalesce(sum(NOT (m.Kind = 2 AND m.IsHidden = 1)), 0) AS Total,
              coalesce(sum(m.Kind IN (1, 3) AND m.IsScreenshot = 0), 0) AS Photos,
              coalesce(sum(m.Kind = 2 AND m.IsHidden = 0), 0) AS Videos,
              coalesce(sum(m.IsScreenshot), 0) AS Screenshots,
              coalesce(sum(m.IsScreenshot = 0 AND {Clutter}), 0) AS UtilityShots,
              coalesce(sum(m.Motion = 1), 0) AS LocalPairs,
              coalesce(sum(m.Motion = 2), 0) AS Embedded,
              coalesce(sum(m.Motion = 3), 0) AS Cloud
            FROM Media m
            """);
    }
}
