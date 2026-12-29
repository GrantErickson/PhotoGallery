using Dapper;

namespace PhotoGallery.Core.Data;

public sealed class AlbumRow
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public long Created { get; init; }
    public long? CoverMediaId { get; init; }
    public long Count { get; init; }
}

public sealed class TagRow
{
    public long Id { get; init; }
    public string Name { get; init; } = "";
    public long Count { get; init; }
    /// <summary>0 = added in this app, 1 = OneDrive.</summary>
    public int Source { get; init; }
    public Cloud.TagType TagType { get; init; }

    public bool IsUserTag => Source == 0;
}

/// <summary>User-curated collections: albums (ordered) and tags.</summary>
public sealed class CollectionRepository(GalleryDatabase database)
{
    // ---------- Albums ----------

    public List<AlbumRow> GetAlbums()
    {
        using var db = database.Open();
        return db.Query<AlbumRow>(
            """
            SELECT a.Id, a.Name, a.Created,
                   coalesce(a.CoverMediaId, (SELECT MediaId FROM AlbumMedia WHERE AlbumId = a.Id ORDER BY SortOrder LIMIT 1)) AS CoverMediaId,
                   (SELECT count(*) FROM AlbumMedia WHERE AlbumId = a.Id) AS Count
            FROM Albums a ORDER BY a.Name COLLATE NOCASE
            """).AsList();
    }

    /// <summary>
    /// Makes an album. Its id is never one an album deleted here still has in OneDrive's publishing (SQLite would hand
    /// out the highest id again), or the new album would take over that one in OneDrive, with whoever it's shared with;
    /// nor one another computer sharing the library could make (<see cref="Sync.SyncIds.New"/>).
    /// </summary>
    public long CreateAlbum(string name)
    {
        using var db = database.Open();
        return db.ExecuteScalar<long>(InsertAlbum, new { id = Sync.SyncIds.New(), name = name.Trim() });
    }

    /// <summary>Makes an album named @name and returns its id (see <see cref="CreateAlbum"/> for why the id is chosen so).</summary>
    internal const string InsertAlbum =
        """
        INSERT INTO Albums (Id, Name, Created) VALUES (
            max(@id, (SELECT coalesce(max(Id), 0) + 1 FROM (SELECT Id FROM Albums UNION ALL SELECT AlbumId FROM PublishedAlbums UNION ALL SELECT AlbumId FROM AlbumsToPublish))),
            @name, unixepoch())
        RETURNING Id
        """;

    public void RenameAlbum(long albumId, string name)
    {
        using var db = database.Open();
        db.Execute("UPDATE Albums SET Name = @name WHERE Id = @albumId", new { albumId, name = name.Trim() });
    }

    /// <summary>Deletes an album (its photos stay). One in OneDrive stays chosen for publishing until it's taken back from there.</summary>
    public void DeleteAlbum(long albumId)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        db.Execute("DELETE FROM Albums WHERE Id = @albumId", new { albumId }, tx);
        db.Execute(
            """
            DELETE FROM AlbumsToPublish WHERE AlbumId = @albumId AND AlbumId NOT IN (SELECT AlbumId FROM PublishedAlbums);
            DELETE FROM PublishRefusals WHERE Kind = 'album' AND Key = @albumId AND Key NOT IN (SELECT AlbumId FROM PublishedAlbums);
            """, new { albumId }, tx);
        tx.Commit();
    }

    /// <summary>Appends items to the end of the album, skipping ones already in it.</summary>
    public void AddToAlbum(long albumId, IEnumerable<long> mediaIds)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var next = db.ExecuteScalar<long>("SELECT coalesce(max(SortOrder), 0) FROM AlbumMedia WHERE AlbumId = @albumId", new { albumId }, tx);
        foreach (var mediaId in mediaIds)
            next += db.Execute("INSERT OR IGNORE INTO AlbumMedia (AlbumId, MediaId, SortOrder) VALUES (@albumId, @mediaId, @order)",
                new { albumId, mediaId, order = next + 1 }, tx);
        tx.Commit();
    }

    public void RemoveFromAlbum(long albumId, IEnumerable<long> mediaIds)
    {
        using var db = database.Open();
        db.Execute("DELETE FROM AlbumMedia WHERE AlbumId = @albumId AND MediaId IN @mediaIds", new { albumId, mediaIds });
    }

    /// <summary>Moves one item to a new position (0-based) and renumbers the album.</summary>
    public void MoveInAlbum(long albumId, long mediaId, int newIndex)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var order = db.Query<long>("SELECT MediaId FROM AlbumMedia WHERE AlbumId = @albumId ORDER BY SortOrder", new { albumId }, tx).AsList();
        if (order.Remove(mediaId))
        {
            order.Insert(Math.Clamp(newIndex, 0, order.Count), mediaId);
            for (var i = 0; i < order.Count; i++)
                db.Execute("UPDATE AlbumMedia SET SortOrder = @i WHERE AlbumId = @albumId AND MediaId = @m", new { i = i + 1, albumId, m = order[i] }, tx);
        }
        tx.Commit();
    }

    /// <summary>Rewrites the album's order to match <paramref name="orderedMediaIds"/> (after a drag-and-drop).</summary>
    public void SetAlbumOrder(long albumId, IReadOnlyList<long> orderedMediaIds)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        for (var i = 0; i < orderedMediaIds.Count; i++)
            db.Execute("UPDATE AlbumMedia SET SortOrder = @order WHERE AlbumId = @albumId AND MediaId = @mediaId",
                new { order = i + 1, albumId, mediaId = orderedMediaIds[i] }, tx);
        tx.Commit();
    }

    public List<long> GetAlbumsContaining(long mediaId)
    {
        using var db = database.Open();
        return db.Query<long>("SELECT AlbumId FROM AlbumMedia WHERE MediaId = @mediaId", new { mediaId }).AsList();
    }

    // ---------- Tags (user tags; Source = 0) ----------

    public List<TagRow> GetTags()
    {
        using var db = database.Open();
        return db.Query<TagRow>(
            """
            SELECT t.Id, t.Name, t.Source, t.TagType, count(mt.MediaId) AS Count
            FROM Tags t LEFT JOIN MediaTags mt ON mt.TagId = t.Id
            GROUP BY t.Id ORDER BY t.Name COLLATE NOCASE
            """).AsList();
    }

    /// <summary>Tags added in this app (for suggestions when tagging).</summary>
    public List<TagRow> GetUserTags() => GetTags().Where(t => t.IsUserTag).ToList();

    /// <summary>
    /// Tag names to offer while tagging. With no text: the tags added in this app, then OneDrive's, each most used
    /// first. With text: every tag containing it, those starting with it first, then this app's.
    /// </summary>
    public List<string> SuggestTagNames(string text, int count = 10)
    {
        text = text.Trim();
        var tags = GetTags();
        var offered = text.Length == 0
            ? tags.OrderBy(t => t.IsUserTag ? 0 : 1).ThenByDescending(t => t.Count)
            : tags.Where(t => t.Name.Contains(text, StringComparison.CurrentCultureIgnoreCase))
                .OrderBy(t => t.Name.StartsWith(text, StringComparison.CurrentCultureIgnoreCase) ? 0 : 1)
                .ThenBy(t => t.IsUserTag ? 0 : 1);
        return offered.Select(t => t.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).Take(count).ToList();
    }

    public List<TagRow> GetTagsFor(long mediaId)
    {
        using var db = database.Open();
        return db.Query<TagRow>(
            "SELECT t.Id, t.Name, t.Source, t.TagType, 0 AS Count FROM Tags t JOIN MediaTags mt ON mt.TagId = t.Id WHERE mt.MediaId = @mediaId ORDER BY t.Source, t.TagType, t.Name COLLATE NOCASE",
            new { mediaId }).AsList();
    }

    public void AddTag(IEnumerable<long> mediaIds, string name)
    {
        name = name.Trim();
        if (name.Length == 0) return;
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var tagId = db.ExecuteScalar<long>(
            "INSERT INTO Tags (Id, Name, Source, TagType) VALUES (@id, @name, 0, 0) ON CONFLICT(Name, Source) DO UPDATE SET Name = Name RETURNING Id",
            new { id = Sync.SyncIds.ForTag(db, tx, name, 0), name }, tx);
        var ids = mediaIds.ToList();
        foreach (var mediaId in ids)
            db.Execute("INSERT OR IGNORE INTO MediaTags (MediaId, TagId) VALUES (@mediaId, @tagId)", new { mediaId, tagId }, tx);
        SearchIndex.RefreshTags(db, tx, ids);
        tx.Commit();
    }

    public void RemoveTag(IEnumerable<long> mediaIds, long tagId)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var ids = mediaIds.ToList();
        db.Execute("DELETE FROM MediaTags WHERE TagId = @tagId AND MediaId IN @ids", new { tagId, ids }, tx);
        db.Execute("DELETE FROM Tags WHERE Id = @tagId AND Source = 0 AND NOT EXISTS (SELECT 1 FROM MediaTags WHERE TagId = @tagId)", new { tagId }, tx);
        SearchIndex.RefreshTags(db, tx, ids);
        tx.Commit();
    }
}
