using Dapper;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Imaging;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// A shared library's thumbnails, so a computer can show photos it doesn't have. Each computer puts the thumbnails it
/// made from photos on its disk into packs in its folder (<c>computers\&lt;id&gt;\thumbs\000001.pack</c>: the JPEGs one after
/// another, up to <see cref="PackSize"/>, never edited), and the shared ThumbPacks table says which pack holds each
/// photo's, where, and which file and edit it shows. Only a thumbnail no pack has as the photo is now goes into a pack,
/// so computers seldom pack the same one; one made again (an edit, a changed file) goes into a new pack, and a pack no
/// thumbnail is in any more goes once every computer knows (<see cref="Prune"/>).
/// </summary>
public sealed class ThumbPacks(GalleryDatabase database, LibraryFolder folder, string thumbnails)
{
    public const int PackSize = 1000;

    public string PackPath(string computer, long pack) => Path.Combine(folder.Thumbs(computer), $"{pack:D6}.pack");

    // Classes, not records: with no rows SQLite gives a computed column no type, and Dapper maps a record only by exact types.
    private sealed class Waiting { public long Id { get; init; } public long FileSize { get; init; } public long FileModified { get; init; } public long Edited { get; init; } }

    /// <summary>
    /// Photos here whose thumbnail no pack has as they are now (the file and its edit), or whose pack was this computer's
    /// and isn't there any more (<c>@packs</c>: its packs, as JSON).
    /// </summary>
    private const string WaitingSql =
        """
        SELECT m.Id, m.FileSize, m.FileModified, coalesce(e.Modified, 0) AS Edited
        FROM Media m LEFT JOIN ThumbPacks t ON t.MediaId = m.Id LEFT JOIN Edits e ON e.MediaId = m.Id
        WHERE m.OnlineOnly = 0
          AND (t.MediaId IS NULL OR t.FileSize <> m.FileSize OR t.FileModified <> m.FileModified OR t.Edited <> coalesce(e.Modified, 0)
               OR t.Computer = @me AND t.Pack NOT IN (SELECT value FROM json_each(@packs)))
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
            me = Me(db);
            var packs = System.Text.Json.JsonSerializer.Serialize(OwnPacks(me).Select(p => p.Number));
            waiting = db.Query<Waiting>(WaitingSql, new { me, packs }).AsList();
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
            // Made again rather than changed: a change carries only the columns that differ, so one packed on two
            // computers at once would merge into this one's pack number with that one's name (a pack that isn't there).
            // A row made again carries them all at one time, and the later one wins whole.
            foreach (var (photo, offset, length) in entries)
                db.Execute(
                    """
                    DELETE FROM ThumbPacks WHERE MediaId = @Id;
                    INSERT INTO ThumbPacks (MediaId, Computer, Pack, Offset, Length, FileSize, FileModified, Edited)
                    SELECT @Id, @me, @number, @offset, @length, @FileSize, @FileModified, @Edited WHERE EXISTS (SELECT 1 FROM Media WHERE Id = @Id);
                    """, new { photo.Id, me, number, offset, length, photo.FileSize, photo.FileModified, photo.Edited }, tx);
            tx.Commit();
            written += entries.Count;
        }
        return written;
    }

    private long NextPack(string me) => OwnPacks(me).Select(p => p.Number).DefaultIfEmpty(0).Max() + 1;

    internal static string Me(Microsoft.Data.Sqlite.SqliteConnection db) =>
        db.ExecuteScalar<string?>("SELECT Value FROM _SyncMeta WHERE Key = 'Computer'") ?? throw new InvalidOperationException("This library isn't shared");

    /// <summary>This computer's packs in the folder, by number.</summary>
    private List<(long Number, string Path)> OwnPacks(string me) => PacksIn(folder.Thumbs(me));

    /// <summary>The packs in a folder, by number.</summary>
    internal static List<(long Number, string Path)> PacksIn(string dir)
    {
        if (!Directory.Exists(dir)) return [];
        return Directory.EnumerateFiles(dir, "*.pack")
            .Where(p => Path.GetExtension(p).Equals(".pack", StringComparison.OrdinalIgnoreCase))
            .Select(p => (Number: long.TryParse(Path.GetFileNameWithoutExtension(p), out var n) ? n : 0, Path: p))
            .Where(p => p.Number > 0)
            .OrderBy(p => p.Number)
            .ToList();
    }

    /// <summary>
    /// Lets this computer's packs go that no thumbnail is in any more: no row here refers to one, nothing about thumbnails
    /// waits to be written out from here, and every other computer heard from within <see cref="SyncReplica.KeepChanges"/>
    /// has taken in all this one has (its changes, and the others' it has read), so no row there refers to one either. The
    /// newest stays, so its number isn't used again. Only this computer writes or removes its packs.
    /// </summary>
    public SyncReplica.PruneResult Prune() => Prune(database, folder, "ThumbPacks", folder.Thumbs);

    /// <summary>The same for any table of packs: its rows name a Computer and a Pack, and its packs are in a folder of each computer's.</summary>
    internal static SyncReplica.PruneResult Prune(GalleryDatabase database, LibraryFolder folder, string table, Func<string, string> packFolder)
    {
        string me;
        long lastFile;
        Dictionary<string, long> read;
        HashSet<long> used;
        bool pending;
        using (var db = database.Open())
        {
            me = Me(db);
            lastFile = (db.ExecuteScalar<long?>("SELECT Value FROM _SyncMeta WHERE Key = 'NextFile'") ?? 1) - 1;
            read = db.Query<(string Key, long Value)>("SELECT Key, Value FROM _SyncMeta WHERE Key LIKE 'Read:%'")
                .ToDictionary(r => r.Key[5..], r => r.Value, StringComparer.Ordinal);
            used = db.Query<long>($"SELECT DISTINCT Pack FROM {table} WHERE Computer = @me", new { me }).ToHashSet();
            pending = db.ExecuteScalar<long>("SELECT count(*) FROM _SyncLog WHERE Tbl = @table", new { table }) > 0;
        }
        var packs = PacksIn(packFolder(me));
        var unused = packs.SkipLast(1).Where(p => !used.Contains(p.Number)).ToList();
        if (unused.Count == 0) return new(0, 0, 0, []);

        var waitingFor = new List<string>();
        foreach (var other in folder.ComputerIds().Where(c => c != me).Order(StringComparer.Ordinal))
        {
            var info = folder.ReadComputer(other);
            if (info is not null && info.Written < DateTimeOffset.UtcNow - SyncReplica.KeepChanges) continue;
            var caughtUp = info is not null && info.Read.GetValueOrDefault(me) >= lastFile &&
                           read.Where(r => r.Key != other && r.Key != me).All(r => info.Read.GetValueOrDefault(r.Key) >= r.Value);
            if (!caughtUp) waitingFor.Add(info?.Name ?? other);
        }
        if (pending || waitingFor.Count > 0) return new(0, 0, unused.Count, waitingFor);

        int removed = 0;
        long bytes = 0;
        foreach (var (_, path) in unused)
            try
            {
                var size = new FileInfo(path).Length;
                File.Delete(path);
                removed++;
                bytes += size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return new(removed, bytes, unused.Count - removed, []);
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
