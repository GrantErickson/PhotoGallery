using Dapper;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// A shared library's pictures of people (the square crops of their faces), so every computer shows the same one and
/// none has to open a photo it doesn't have to make its own. The computer that makes a picture adds it to a pack in its
/// folder (<c>computers\&lt;id&gt;\faces\000001.pack</c>: the JPEGs one after another, added to at the end up to
/// <see cref="PackBytes"/>), and the shared FacePacks table says which pack holds each person's, where, the photo it was
/// made from and what chose that photo then (<see cref="BasisSql"/>). A picture is out of date once another photo is
/// chosen for the person, or the photo it shows is no longer of them; a computer that can makes it again. A pack no
/// picture is in any more goes once every computer knows (<see cref="Prune"/>).
/// </summary>
public sealed class FacePacks(GalleryDatabase database, LibraryFolder folder)
{
    public const long PackBytes = 8 * 1024 * 1024;

    /// <summary>What chose a person's picture: the photo chosen by hand, and the one OneDrive names.</summary>
    private const string BasisSql = "(coalesce(p.CoverMediaId, 0) || '/' || coalesce(p.OneDriveCoverItemId, ''))";

    private readonly Lock _writing = new();

    public string PackPath(string computer, long pack) => Path.Combine(folder.Faces(computer), $"{pack:D6}.pack");

    /// <summary>
    /// Shares the picture this computer made of a person from one of their photos. False if it couldn't be (the person
    /// or photo went meanwhile, or the pack can't be written now): the picture stays this computer's own.
    /// </summary>
    public bool Add(long personId, long mediaId, byte[] jpeg)
    {
        lock (_writing)
        {
            using var db = database.Open();
            var me = ThumbPacks.Me(db);
            var packs = ThumbPacks.PacksIn(folder.Faces(me));
            var number = packs.Count == 0 ? 1 : packs[^1].Number;
            if (packs.Count > 0 && new FileInfo(packs[^1].Path).Length >= PackBytes) number++;
            long offset;
            try
            {
                offset = Append(PackPath(me, number), jpeg);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // In use (OneDrive sending it, say): a new pack rather than waiting.
                try { offset = Append(PackPath(me, ++number), jpeg); }
                catch (Exception again) when (again is IOException or UnauthorizedAccessException) { return false; }
            }
            // Made again rather than changed, as in ThumbPacks: the later one wins whole.
            return db.Execute(
                $"""
                DELETE FROM FacePacks WHERE PersonId = @personId;
                INSERT INTO FacePacks (PersonId, Computer, Pack, Offset, Length, MediaId, Basis)
                SELECT p.Id, @me, @number, @offset, @length, @mediaId, {BasisSql} FROM People p
                WHERE p.Id = @personId AND EXISTS (SELECT 1 FROM Media WHERE Id = @mediaId);
                """, new { personId, mediaId, me, number, offset, length = jpeg.Length }) > 0
                && db.ExecuteScalar<long>("SELECT count(*) FROM FacePacks WHERE PersonId = @personId", new { personId }) > 0;
        }
    }

    private static long Append(string path, byte[] jpeg)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        var offset = output.Position;
        output.Write(jpeg);
        return offset;
    }

    private sealed class Entry { public string Computer { get; init; } = ""; public long Pack { get; init; } public long Offset { get; init; } public long Length { get; init; } }

    /// <summary>
    /// A person's shared picture; null if there's none, it's out of date, or its pack isn't here yet. A pack only in
    /// OneDrive is downloaded by reading it.
    /// </summary>
    public async Task<byte[]?> ReadAsync(long personId, CancellationToken ct = default)
    {
        Entry? entry;
        using (var db = database.Open())
            entry = db.QueryFirstOrDefault<Entry>(
                $"""
                SELECT f.Computer, f.Pack, f.Offset, f.Length
                FROM FacePacks f JOIN People p ON p.Id = f.PersonId
                WHERE f.PersonId = @personId AND f.Basis = {BasisSql}
                  AND EXISTS (SELECT 1 FROM MediaFaces mf WHERE mf.MediaId = f.MediaId AND mf.PersonId = f.PersonId)
                """, new { personId });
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
                if (n == 0) return null; // shorter than the table says: not all of it here yet
                read += n;
            }
            return jpeg is [0xFF, 0xD8, ..] ? jpeg : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Lets this computer's packs go that no picture is in any more, as <see cref="ThumbPacks.Prune"/> does.</summary>
    public SyncReplica.PruneResult Prune() => ThumbPacks.Prune(database, folder, "FacePacks", folder.Faces);
}
