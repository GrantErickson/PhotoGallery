using Dapper;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Imaging;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// A shared library's thumbnails, so a computer can show photos it doesn't have. Each computer puts the thumbnails it
/// made from photos on its disk into packs in its folder (<c>computers\&lt;id&gt;\thumbs\000001.pack</c>: the JPEGs one after
/// another, up to <see cref="PackSize"/>, never edited), and the shared ThumbPacks table says which pack holds each
/// photo's, where, and which file and edit it shows. Only a thumbnail no pack has as the photo is now goes into a pack,
/// so computers seldom pack the same one; one made again (an edit, a changed file) goes into a new pack.
/// </summary>
public sealed class ThumbPacks(GalleryDatabase database, LibraryFolder folder, string thumbnails)
{
    public const int PackSize = 1000;

    public string PackPath(string computer, long pack) => Path.Combine(folder.Thumbs(computer), $"{pack:D6}.pack");

    // Classes, not records: with no rows SQLite gives a computed column no type, and Dapper maps a record only by exact types.
    private sealed class Waiting { public long Id { get; init; } public long FileSize { get; init; } public long FileModified { get; init; } public long Edited { get; init; } }

    /// <summary>Photos here whose thumbnail no pack has as they are now (the file and its edit).</summary>
    private const string WaitingSql =
        """
        SELECT m.Id, m.FileSize, m.FileModified, coalesce(e.Modified, 0) AS Edited
        FROM Media m LEFT JOIN ThumbPacks t ON t.MediaId = m.Id LEFT JOIN Edits e ON e.MediaId = m.Id
        WHERE m.OnlineOnly = 0
          AND (t.MediaId IS NULL OR t.FileSize <> m.FileSize OR t.FileModified <> m.FileModified OR t.Edited <> coalesce(e.Modified, 0))
        ORDER BY m.Id
        """;

    /// <summary>
    /// Packs the thumbnails this computer made that no pack has as their photos are now (only of photos on its disk: any
    /// other was taken from a pack), at most <paramref name="maxPacks"/> packs of them at a time. Returns how many went into packs.
    /// </summary>
    public int Write(CancellationToken ct = default, int maxPacks = int.MaxValue)
    {
        string me;
        List<Waiting> waiting;
        using (var db = database.Open())
        {
            me = db.ExecuteScalar<string?>("SELECT Value FROM _SyncMeta WHERE Key = 'Computer'") ?? throw new InvalidOperationException("This library isn't shared");
            waiting = db.Query<Waiting>(WaitingSql).AsList();
        }
        var written = 0;
        foreach (var chunk in waiting.Where(w => ThumbnailCache.HasCurrent(thumbnails, w.Id)).Chunk(PackSize).Take(maxPacks))
        {
            ct.ThrowIfCancellationRequested();
            var number = NextPack(me);
            var target = PackPath(me, number);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var temp = Path.Combine(Path.GetDirectoryName(target)!, $"~{Path.GetFileName(target)}.partial"); // readers skip it
            var entries = new List<(Waiting Photo, long Offset, int Length)>();
            using (var output = File.Create(temp))
                foreach (var photo in chunk)
                {
                    byte[] jpeg;
                    try { jpeg = File.ReadAllBytes(ThumbnailCache.PathIn(thumbnails, photo.Id)); }
                    catch (IOException) { continue; } // made again meanwhile
                    entries.Add((photo, output.Position, jpeg.Length));
                    output.Write(jpeg);
                }
            if (entries.Count == 0)
            {
                File.Delete(temp);
                continue;
            }
            File.Move(temp, target);

            using var db = database.Open();
            using var tx = db.BeginTransaction();
            foreach (var (photo, offset, length) in entries)
                db.Execute(
                    """
                    INSERT INTO ThumbPacks (MediaId, Computer, Pack, Offset, Length, FileSize, FileModified, Edited)
                    SELECT @Id, @me, @number, @offset, @length, @FileSize, @FileModified, @Edited WHERE EXISTS (SELECT 1 FROM Media WHERE Id = @Id)
                    ON CONFLICT (MediaId) DO UPDATE SET Computer = excluded.Computer, Pack = excluded.Pack, Offset = excluded.Offset,
                        Length = excluded.Length, FileSize = excluded.FileSize, FileModified = excluded.FileModified, Edited = excluded.Edited
                    """, new { photo.Id, me, number, offset, length, photo.FileSize, photo.FileModified, photo.Edited }, tx);
            tx.Commit();
            written += entries.Count;
        }
        return written;
    }

    private long NextPack(string me)
    {
        var dir = folder.Thumbs(me);
        if (!Directory.Exists(dir)) return 1;
        var highest = Directory.EnumerateFiles(dir, "*.pack")
            .Select(p => long.TryParse(Path.GetFileNameWithoutExtension(p), out var n) ? n : 0)
            .DefaultIfEmpty(0).Max();
        return highest + 1;
    }

    private sealed class Entry { public string Computer { get; init; } = ""; public long Pack { get; init; } public long Offset { get; init; } public long Length { get; init; } public bool Current { get; init; } }

    /// <summary>
    /// A photo's thumbnail from a pack, and whether it shows the photo as it is now; null if no pack has one, or its pack
    /// isn't here yet. A pack only in OneDrive is downloaded by reading it.
    /// </summary>
    public async Task<(byte[] Jpeg, bool Current)?> ReadAsync(long id, CancellationToken ct = default)
    {
        Entry? entry;
        using (var db = database.Open())
            entry = db.QueryFirstOrDefault<Entry>(
                """
                SELECT t.Computer, t.Pack, t.Offset, t.Length,
                       t.FileSize = m.FileSize AND t.FileModified = m.FileModified AND t.Edited = coalesce(e.Modified, 0) AS Current
                FROM ThumbPacks t JOIN Media m ON m.Id = t.MediaId LEFT JOIN Edits e ON e.MediaId = t.MediaId
                WHERE t.MediaId = @id
                """, new { id });
        if (entry is null) return null;
        var path = PackPath(entry.Computer, entry.Pack);
        if (!File.Exists(path)) return null;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
            var jpeg = new byte[(int)entry.Length];
            var read = 0;
            while (read < jpeg.Length)
            {
                var n = await RandomAccess.ReadAsync(handle, jpeg.AsMemory(read), entry.Offset + read, ct);
                if (n == 0) return null; // shorter than the table says: not all of it here
                read += n;
            }
            return jpeg is [0xFF, 0xD8, ..] ? (jpeg, entry.Current) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
