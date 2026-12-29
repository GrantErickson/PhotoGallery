using Dapper;

namespace PhotoGallery.Core.Data;

/// <summary>A video whose captions should be in OneDrive but aren't (or are out of date), with what was published before.</summary>
public sealed class CaptionJob
{
    public long MediaId { get; init; }
    public string ItemId { get; init; } = "";
    public string FileName { get; init; } = "";
    public long FileSize { get; init; }
    public long FileModified { get; init; }
    public string TranscriptUtc { get; init; } = "";
    public string? Language { get; init; }
    public string Segments { get; init; } = "[]";
    public string? OldItemId { get; init; }
    public string? OldTrackId { get; init; }
    public string? OldTranscriptUtc { get; init; }
}

/// <summary>Something published to (or wanted in) OneDrive for one photo: a tag name, a favorite, a caption track.</summary>
public sealed class PublishedItem
{
    public long MediaId { get; init; }
    public string ItemId { get; init; } = "";
    /// <summary>The tag's name, or the caption track's id.</summary>
    public string Name { get; init; } = "";
}

public sealed class AlbumWanted
{
    public long AlbumId { get; init; }
    public string Name { get; init; } = "";
    public long? CoverMediaId { get; init; }
    /// <summary>Put in OneDrive on its own (an album's Share), so it goes even with Settings › Albums off.</summary>
    public bool Chosen { get; init; }
}

/// <summary>A photo in an album here (wanted in OneDrive's), or one published to OneDrive's (with the album's own id for its copy).</summary>
public sealed class AlbumMemberRow
{
    public long AlbumId { get; init; }
    public long MediaId { get; init; }
    public string ItemId { get; init; } = "";
    public string FileName { get; init; } = "";
    public long FileSize { get; init; }
    public string? ChildId { get; set; }
}

public sealed record PublishedAlbum(long AlbumId, string OneDriveAlbumId, string Name, long? CoverMediaId);

/// <summary>
/// An album here linked with one in OneDrive. <see cref="Name"/> is the name both last had (the album's name here is
/// <see cref="NameHere"/>); not <see cref="Here"/>: deleted here, with OneDrive's still to be taken back.
/// </summary>
public sealed record AlbumLink(long AlbumId, string OneDriveAlbumId, string Name, string NameHere, bool Here, bool Chosen);

/// <summary>A photo here that might be the one an album copy in OneDrive was made from.</summary>
public sealed class MediaCandidate
{
    public long Id { get; init; }
    public string FileName { get; init; } = "";
    public long FileSize { get; init; }
    public string Path { get; init; } = "";
    public string? OneDriveItemId { get; init; }
}

/// <param name="AlbumsChosen">Albums put in OneDrive on their own (Share), published yet or not.</param>
public sealed record PublishStatus(int Captions, int CaptionsToGo, int TaggedItems, int Favorites, int Albums, int Refused, string? LastRefusal,
    int AlbumsChosen = 0);

/// <summary>
/// What should be in OneDrive (from the library) and what was published there (Settings › Publish to OneDrive), so
/// <see cref="Cloud.OneDrivePublisher"/> sends only the difference and only ever changes what it put there.
/// </summary>
public sealed class PublishRepository(GalleryDatabase database)
{
    public const string CaptionKind = "caption", TagsKind = "tags", FavoriteKind = "favorite", AlbumKind = "album";

    // ---------- Captions ----------

    private const string CaptionsWanted =
        """
        FROM Transcripts t JOIN Media m ON m.Id = t.MediaId
        LEFT JOIN PublishedCaptions p ON p.MediaId = m.Id
        WHERE m.Kind = 2 AND m.OneDriveItemId IS NOT NULL AND t.Status = 0 AND t.Text <> ''
          AND t.FileSize = m.FileSize AND t.FileModified = m.FileModified
          AND (p.MediaId IS NULL OR p.ItemId <> m.OneDriveItemId OR p.TranscriptUtc <> t.CreatedUtc
               OR p.FileSize <> m.FileSize OR p.FileModified <> m.FileModified)
          AND NOT EXISTS (SELECT 1 FROM PublishRefusals r WHERE r.Kind = 'caption' AND r.Key = m.Id)
        """;

    /// <summary>
    /// Videos with speech whose captions aren't in OneDrive as they should be, newest first; with
    /// <paramref name="inAlbumsOnly"/>, only those in albums.
    /// </summary>
    public List<CaptionJob> GetCaptionsToPublish(int count, bool inAlbumsOnly = false)
    {
        using var db = database.Open();
        return db.Query<CaptionJob>(
            $"""
            SELECT m.Id AS MediaId, m.OneDriveItemId AS ItemId, m.FileName, m.FileSize, m.FileModified, t.CreatedUtc AS TranscriptUtc,
                   t.Language, t.Segments, p.ItemId AS OldItemId, p.TrackId AS OldTrackId, p.TranscriptUtc AS OldTranscriptUtc
            {CaptionsWanted}
              {(inAlbumsOnly ? "AND EXISTS (SELECT 1 FROM AlbumMedia am WHERE am.MediaId = m.Id)" : "")}
            ORDER BY m.DateTaken DESC LIMIT @count
            """, new { count }).AsList();
    }

    /// <summary>
    /// Published captions whose transcript is gone, or (for the file as it is now) has no speech after all. One made for
    /// an earlier version of the file is left until the transcript catches up.
    /// </summary>
    public List<PublishedItem> GetCaptionsToTakeBack()
    {
        using var db = database.Open();
        return db.Query<PublishedItem>(
            """
            SELECT p.MediaId, p.ItemId, p.TrackId AS Name FROM PublishedCaptions p JOIN Media m ON m.Id = p.MediaId
            LEFT JOIN Transcripts t ON t.MediaId = p.MediaId
            WHERE (t.MediaId IS NULL OR (t.FileSize = m.FileSize AND t.FileModified = m.FileModified AND (t.Status <> 0 OR t.Text = '')))
              AND NOT EXISTS (SELECT 1 FROM PublishRefusals r WHERE r.Kind = 'caption' AND r.Key = p.MediaId)
            """).AsList();
    }

    /// <summary>The captions now in OneDrive for this video (an empty track id: nothing worth showing, so none).</summary>
    public void SaveCaption(CaptionJob job, string trackId)
    {
        using var db = database.Open();
        db.Execute(
            """
            INSERT OR REPLACE INTO PublishedCaptions (MediaId, ItemId, TrackId, TranscriptUtc, FileSize, FileModified)
            VALUES (@MediaId, @ItemId, @trackId, @TranscriptUtc, @FileSize, @FileModified)
            """, new { job.MediaId, job.ItemId, trackId, job.TranscriptUtc, job.FileSize, job.FileModified });
    }

    public void ForgetCaption(long mediaId)
    {
        using var db = database.Open();
        db.Execute("DELETE FROM PublishedCaptions WHERE MediaId = @mediaId", new { mediaId });
    }

    // ---------- Tags ----------

    /// <summary>Tags added here (not OneDrive's), on photos OneDrive has.</summary>
    public List<PublishedItem> GetWantedTags()
    {
        using var db = database.Open();
        return db.Query<PublishedItem>(
            """
            SELECT m.Id AS MediaId, m.OneDriveItemId AS ItemId, t.Name FROM MediaTags mt
            JOIN Tags t ON t.Id = mt.TagId JOIN Media m ON m.Id = mt.MediaId
            WHERE t.Source = 0 AND m.OneDriveItemId IS NOT NULL
            """).AsList();
    }

    public List<PublishedItem> GetPublishedTags()
    {
        using var db = database.Open();
        return db.Query<PublishedItem>("SELECT MediaId, ItemId, Name FROM PublishedTags").AsList();
    }

    /// <summary>The tags now in OneDrive for this photo, from here.</summary>
    public void SetPublishedTags(long mediaId, string itemId, IEnumerable<string> names)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        db.Execute("DELETE FROM PublishedTags WHERE MediaId = @mediaId", new { mediaId }, tx);
        foreach (var name in names)
            db.Execute("INSERT OR IGNORE INTO PublishedTags (MediaId, Name, ItemId) VALUES (@mediaId, @name, @itemId)", new { mediaId, name, itemId }, tx);
        tx.Commit();
    }

    // ---------- Favorites ----------

    /// <summary>Photos rated at least <paramref name="minStars"/>, which OneDrive has.</summary>
    public List<PublishedItem> GetWantedFavorites(int minStars)
    {
        using var db = database.Open();
        return db.Query<PublishedItem>("SELECT Id AS MediaId, OneDriveItemId AS ItemId FROM Media WHERE Rating >= @minStars AND OneDriveItemId IS NOT NULL",
            new { minStars = Math.Max(1, minStars) }).AsList();
    }

    public List<PublishedItem> GetPublishedFavorites()
    {
        using var db = database.Open();
        return db.Query<PublishedItem>("SELECT MediaId, ItemId FROM PublishedFavorites").AsList();
    }

    public void AddPublishedFavorites(IEnumerable<PublishedItem> items)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        foreach (var item in items)
            db.Execute("INSERT OR REPLACE INTO PublishedFavorites (MediaId, ItemId) VALUES (@MediaId, @ItemId)", item, tx);
        tx.Commit();
    }

    public void RemovePublishedFavorites(IEnumerable<long> mediaIds)
    {
        using var db = database.Open();
        db.Execute("DELETE FROM PublishedFavorites WHERE MediaId IN @mediaIds", new { mediaIds });
    }

    // ---------- Albums ----------

    /// <summary>Every album here, each marked if it was chosen to go to OneDrive on its own.</summary>
    public List<AlbumWanted> GetWantedAlbums()
    {
        using var db = database.Open();
        return db.Query<AlbumWanted>(
            "SELECT a.Id AS AlbumId, a.Name, a.CoverMediaId, c.AlbumId IS NOT NULL AS Chosen FROM Albums a LEFT JOIN AlbumsToPublish c ON c.AlbumId = a.Id")
            .AsList();
    }

    /// <summary>
    /// Puts an album in OneDrive on its own (Share), with Settings › Albums on or off. Asked for, so an album OneDrive
    /// turned down (deleted there) is tried again.
    /// </summary>
    public void ChooseAlbum(long albumId)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        db.Execute("INSERT OR IGNORE INTO AlbumsToPublish (AlbumId) VALUES (@albumId)", new { albumId }, tx);
        db.Execute("DELETE FROM PublishRefusals WHERE Kind = 'album' AND Key = @albumId", new { albumId }, tx);
        tx.Commit();
    }

    /// <summary>Albums chosen to go to OneDrive on their own, including ones deleted here whose OneDrive album is still to be taken back.</summary>
    public HashSet<long> GetChosenAlbumIds()
    {
        using var db = database.Open();
        return db.Query<long>("SELECT AlbumId FROM AlbumsToPublish").ToHashSet();
    }

    public bool HasChosenAlbums()
    {
        using var db = database.Open();
        return db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM AlbumsToPublish)");
    }

    public bool IsChosen(long albumId)
    {
        using var db = database.Open();
        return db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM AlbumsToPublish WHERE AlbumId = @albumId)", new { albumId });
    }

    public PublishedAlbum? GetPublishedAlbum(long albumId) => GetPublishedAlbums(albumId).FirstOrDefault();

    /// <summary>How many photos an album has, and how many of them OneDrive has (only those can go in OneDrive's album).</summary>
    public (int Photos, int InOneDrive) GetAlbumCoverage(long albumId)
    {
        using var db = database.Open();
        return db.QuerySingle<(int, int)>(
            "SELECT count(*), count(m.OneDriveItemId) FROM AlbumMedia am JOIN Media m ON m.Id = am.MediaId WHERE am.AlbumId = @albumId", new { albumId });
    }

    /// <summary>Why OneDrive turned the album down, if it did (it's left alone until tried again).</summary>
    public string? GetAlbumRefusal(long albumId)
    {
        using var db = database.Open();
        return db.ExecuteScalar<string?>("SELECT Error FROM PublishRefusals WHERE Kind = 'album' AND Key = @albumId", new { albumId });
    }

    /// <summary>Photos in albums here, in album order, that OneDrive has.</summary>
    public List<AlbumMemberRow> GetWantedAlbumMembers()
    {
        using var db = database.Open();
        return db.Query<AlbumMemberRow>(
            """
            SELECT am.AlbumId, m.Id AS MediaId, m.OneDriveItemId AS ItemId, m.FileName, m.FileSize FROM AlbumMedia am
            JOIN Media m ON m.Id = am.MediaId WHERE m.OneDriveItemId IS NOT NULL ORDER BY am.AlbumId, am.SortOrder
            """).AsList();
    }

    public List<PublishedAlbum> GetPublishedAlbums() => GetPublishedAlbums(null);

    private List<PublishedAlbum> GetPublishedAlbums(long? albumId)
    {
        using var db = database.Open();
        return db.Query<(long, string, string, long?)>(
                "SELECT AlbumId, OneDriveAlbumId, Name, CoverMediaId FROM PublishedAlbums WHERE @albumId IS NULL OR AlbumId = @albumId", new { albumId })
            .Select(r => new PublishedAlbum(r.Item1, r.Item2, r.Item3, r.Item4)).ToList();
    }

    public List<AlbumMemberRow> GetPublishedAlbumMembers()
    {
        using var db = database.Open();
        return db.Query<AlbumMemberRow>("SELECT AlbumId, MediaId, ItemId, FileName, FileSize, ChildId FROM PublishedAlbumMedia").AsList();
    }

    public void SaveAlbum(PublishedAlbum album)
    {
        using var db = database.Open();
        db.Execute(
            "INSERT OR REPLACE INTO PublishedAlbums (AlbumId, OneDriveAlbumId, Name, CoverMediaId) VALUES (@AlbumId, @OneDriveAlbumId, @Name, @CoverMediaId)",
            album);
    }

    /// <summary>
    /// Forgets an album's publishing (deleted in OneDrive, or taken back from it); also that it was chosen, once the
    /// album is gone here too.
    /// </summary>
    public void ForgetAlbum(long albumId)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        db.Execute("DELETE FROM PublishedAlbumMedia WHERE AlbumId = @albumId", new { albumId }, tx);
        db.Execute("DELETE FROM PublishedAlbums WHERE AlbumId = @albumId", new { albumId }, tx);
        db.Execute("DELETE FROM AlbumsToPublish WHERE AlbumId = @albumId AND NOT EXISTS (SELECT 1 FROM Albums WHERE Id = @albumId)", new { albumId }, tx);
        tx.Commit();
    }

    public void AddAlbumMembers(IEnumerable<AlbumMemberRow> members)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        foreach (var m in members)
            db.Execute(
                """
                INSERT OR REPLACE INTO PublishedAlbumMedia (AlbumId, MediaId, ItemId, FileName, FileSize, ChildId)
                VALUES (@AlbumId, @MediaId, @ItemId, @FileName, @FileSize, NULL)
                """, m, tx);
        tx.Commit();
    }

    public void RemoveAlbumMembers(long albumId, IEnumerable<long> mediaIds)
    {
        using var db = database.Open();
        db.Execute("DELETE FROM PublishedAlbumMedia WHERE AlbumId = @albumId AND MediaId IN @mediaIds", new { albumId, mediaIds });
    }

    /// <summary>The album's own ids for the copies of these photos, once found.</summary>
    public void SetChildIds(long albumId, IReadOnlyDictionary<long, string> childIds)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        foreach (var (mediaId, childId) in childIds)
            db.Execute("UPDATE PublishedAlbumMedia SET ChildId = @childId WHERE AlbumId = @albumId AND MediaId = @mediaId", new { albumId, mediaId, childId }, tx);
        tx.Commit();
    }

    // ---------- Albums linked with OneDrive (Cloud.OneDriveAlbumSync) ----------

    public List<AlbumLink> GetAlbumLinks()
    {
        using var db = database.Open();
        return db.Query<(long, string, string, string?, long)>(
                """
                SELECT p.AlbumId, p.OneDriveAlbumId, p.Name, a.Name, c.AlbumId IS NOT NULL FROM PublishedAlbums p
                LEFT JOIN Albums a ON a.Id = p.AlbumId LEFT JOIN AlbumsToPublish c ON c.AlbumId = p.AlbumId
                """)
            .Select(r => new AlbumLink(r.Item1, r.Item2, r.Item3, r.Item4 ?? r.Item3, r.Item4 is not null, r.Item5 != 0)).ToList();
    }

    /// <summary>The photos OneDrive's album and this one last both had, with the album's own ids for their copies where known.</summary>
    public List<AlbumMemberRow> GetPublishedAlbumMembers(long albumId)
    {
        using var db = database.Open();
        return db.Query<AlbumMemberRow>("SELECT AlbumId, MediaId, ItemId, FileName, FileSize, ChildId FROM PublishedAlbumMedia WHERE AlbumId = @albumId",
            new { albumId }).AsList();
    }

    public HashSet<long> GetAlbumMediaIds(long albumId)
    {
        using var db = database.Open();
        return db.Query<long>("SELECT MediaId FROM AlbumMedia WHERE AlbumId = @albumId", new { albumId }).ToHashSet();
    }

    /// <summary>Photos and videos of exactly this size (to match an album copy in OneDrive by its name and size).</summary>
    public List<MediaCandidate> GetMediaOfSize(long size)
    {
        using var db = database.Open();
        return db.Query<MediaCandidate>("SELECT Id, FileName, FileSize, Path, OneDriveItemId FROM Media WHERE FileSize = @size", new { size }).AsList();
    }

    /// <summary>
    /// Makes an album here for one made in OneDrive, linked with it and kept in step from then on (as if shared from
    /// here). Null if it's linked already.
    /// </summary>
    public long? ImportAlbum(string oneDriveAlbumId, string name)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        if (db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM PublishedAlbums WHERE OneDriveAlbumId = @oneDriveAlbumId)", new { oneDriveAlbumId }, tx))
            return null;
        var albumId = db.ExecuteScalar<long>(CollectionRepository.InsertAlbum, new { id = Sync.SyncIds.New(), name }, tx);
        db.Execute("INSERT INTO PublishedAlbums (AlbumId, OneDriveAlbumId, Name, CoverMediaId) VALUES (@albumId, @oneDriveAlbumId, @name, NULL)",
            new { albumId, oneDriveAlbumId, name }, tx);
        db.Execute("INSERT OR IGNORE INTO AlbumsToPublish (AlbumId) VALUES (@albumId)", new { albumId }, tx);
        tx.Commit();
        return albumId;
    }

    /// <summary>
    /// Makes what changed in a linked album in OneDrive here too, and records that both have it now: the album's own ids
    /// for copies found, photos taken out, photos put in (at the end, with the copy each came as), and a new name.
    /// Nothing if the album's been deleted here meanwhile.
    /// </summary>
    public void ApplyAlbumChangesFromOneDrive(long albumId, IReadOnlyDictionary<long, string> childIds, IReadOnlyCollection<long> removed,
        IReadOnlyList<AlbumMemberRow> added, string? name)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        if (!db.ExecuteScalar<bool>("SELECT EXISTS (SELECT 1 FROM Albums WHERE Id = @albumId)", new { albumId }, tx)) return;
        foreach (var (mediaId, childId) in childIds)
            db.Execute("UPDATE PublishedAlbumMedia SET ChildId = @childId WHERE AlbumId = @albumId AND MediaId = @mediaId", new { albumId, mediaId, childId }, tx);
        if (removed.Count > 0)
            db.Execute(
                """
                DELETE FROM AlbumMedia WHERE AlbumId = @albumId AND MediaId IN @removed;
                DELETE FROM PublishedAlbumMedia WHERE AlbumId = @albumId AND MediaId IN @removed;
                """, new { albumId, removed }, tx);
        var next = db.ExecuteScalar<long>("SELECT coalesce(max(SortOrder), 0) FROM AlbumMedia WHERE AlbumId = @albumId", new { albumId }, tx);
        foreach (var m in added)
        {
            next += db.Execute("INSERT OR IGNORE INTO AlbumMedia (AlbumId, MediaId, SortOrder) VALUES (@albumId, @MediaId, @order)",
                new { albumId, m.MediaId, order = next + 1 }, tx);
            db.Execute(
                """
                INSERT OR REPLACE INTO PublishedAlbumMedia (AlbumId, MediaId, ItemId, FileName, FileSize, ChildId)
                VALUES (@albumId, @MediaId, @ItemId, @FileName, @FileSize, @ChildId)
                """, new { albumId, m.MediaId, m.ItemId, m.FileName, m.FileSize, m.ChildId }, tx);
            db.Execute("UPDATE Media SET OneDriveItemId = @ItemId WHERE Id = @MediaId AND OneDriveItemId IS NULL", new { m.MediaId, m.ItemId }, tx);
        }
        if (name is not null)
            db.Execute(
                """
                UPDATE Albums SET Name = @name WHERE Id = @albumId;
                UPDATE PublishedAlbums SET Name = @name WHERE AlbumId = @albumId;
                """, new { albumId, name }, tx);
        tx.Commit();
    }

    /// <summary>A linked album deleted in OneDrive: deleted here too (its photos stay), with everything about its publishing.</summary>
    public void DeleteAlbumDeletedInOneDrive(long albumId)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        db.Execute(
            """
            DELETE FROM Albums WHERE Id = @albumId;
            DELETE FROM PublishedAlbumMedia WHERE AlbumId = @albumId;
            DELETE FROM PublishedAlbums WHERE AlbumId = @albumId;
            DELETE FROM AlbumsToPublish WHERE AlbumId = @albumId;
            DELETE FROM PublishRefusals WHERE Kind = 'album' AND Key = @albumId;
            """, new { albumId }, tx);
        tx.Commit();
    }

    /// <summary>Each linked album's OneDrive id and what both last had (name and copies), to tell when publishing has changed it.</summary>
    public Dictionary<long, (string OneDriveAlbumId, string Signature)> GetAlbumSignatures()
    {
        using var db = database.Open();
        return db.Query<(long AlbumId, string OneDriveAlbumId, string Signature)>(
                """
                SELECT p.AlbumId, p.OneDriveAlbumId, p.Name || '|' || coalesce((SELECT group_concat(x, ',') FROM (
                    SELECT MediaId || ':' || coalesce(ChildId, '') AS x FROM PublishedAlbumMedia WHERE AlbumId = p.AlbumId ORDER BY MediaId)), '')
                FROM PublishedAlbums p
                """)
            .ToDictionary(r => r.AlbumId, r => (r.OneDriveAlbumId, r.Signature));
    }

    // ---------- Refusals and status ----------

    /// <summary>OneDrive turned this down: it's left alone until the user tries again.</summary>
    public void Refuse(string kind, long key, string error)
    {
        using var db = database.Open();
        db.Execute("INSERT OR REPLACE INTO PublishRefusals (Kind, Key, Error, Created) VALUES (@kind, @key, @error, unixepoch())", new { kind, key, error });
    }

    public HashSet<long> GetRefused(string kind)
    {
        using var db = database.Open();
        return db.Query<long>("SELECT Key FROM PublishRefusals WHERE Kind = @kind", new { kind }).ToHashSet();
    }

    /// <summary>Everything OneDrive turned down is tried again on the next pass.</summary>
    public void RetryRefused()
    {
        using var db = database.Open();
        db.Execute("DELETE FROM PublishRefusals");
    }

    public PublishStatus GetStatus()
    {
        using var db = database.Open();
        var counts = db.QuerySingle<(int Captions, int Tagged, int Favorites, int Albums, int Refused, int Chosen)>(
            """
            SELECT (SELECT count(*) FROM PublishedCaptions WHERE TrackId <> ''), (SELECT count(DISTINCT MediaId) FROM PublishedTags),
                   (SELECT count(*) FROM PublishedFavorites), (SELECT count(*) FROM PublishedAlbums), (SELECT count(*) FROM PublishRefusals),
                   (SELECT count(*) FROM AlbumsToPublish)
            """);
        var toGo = db.ExecuteScalar<int>($"SELECT count(*) {CaptionsWanted}");
        var last = db.ExecuteScalar<string?>("SELECT Error FROM PublishRefusals ORDER BY Created DESC LIMIT 1");
        return new PublishStatus(counts.Captions, toGo, counts.Tagged, counts.Favorites, counts.Albums, counts.Refused, last, counts.Chosen);
    }
}
