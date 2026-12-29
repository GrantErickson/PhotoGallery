using Dapper;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// Which photos the computer in charge of a shared library removes when it doesn't find their files on its disk. One it
/// had on its disk is gone: removed now. One it never had may still be on its way (another computer added it, and its
/// change file came before OneDrive brought the photo): removed only once it has been missing here for
/// <see cref="Wait"/>, as it must have been deleted before it got here. <c>_SyncMissing</c> notes since when.
/// </summary>
internal static class MissingFiles
{
    public static readonly TimeSpan Wait = TimeSpan.FromDays(7);

    public static List<long> ToRemove(GalleryDatabase database, IReadOnlyCollection<IndexedFile> gone)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var since = db.Query<(long MediaId, long Since)>("SELECT MediaId, Since FROM _SyncMissing", transaction: tx)
            .ToDictionary(r => r.MediaId, r => r.Since);
        db.Execute("DELETE FROM _SyncMissing", transaction: tx); // what's found again (or removed) is forgotten
        var remove = new List<long>();
        foreach (var file in gone)
        {
            if (!file.OnlineOnly)
            {
                remove.Add(file.Id);
                continue;
            }
            var first = since.GetValueOrDefault(file.Id, now);
            if (now - first >= (long)Wait.TotalMilliseconds) remove.Add(file.Id);
            else db.Execute("INSERT INTO _SyncMissing (MediaId, Since) VALUES (@Id, @first)", new { file.Id, first }, tx);
        }
        tx.Commit();
        return remove;
    }
}
