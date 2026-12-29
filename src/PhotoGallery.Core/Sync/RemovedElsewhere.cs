using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// Photos another computer removed, as this computer heard: for a while its OneDrive may still have the file (it hasn't
/// removed it yet), and the indexer mustn't add it back, which would bring it back everywhere. A file that has changed
/// since is added (it's a new one); after <see cref="Wait"/>, one still here is added again (put back from the recycle
/// bin, say). <c>_SyncGone</c> notes each one's path here and when it was heard of.
/// </summary>
internal static class RemovedElsewhere
{
    public static readonly TimeSpan Wait = TimeSpan.FromDays(2);

    /// <summary>Notes that a change from another computer is removing the photo with this id here (call before it goes).</summary>
    public static void Note(SqliteConnection db, SqliteTransaction tx, long mediaId) =>
        db.Execute("INSERT OR REPLACE INTO _SyncGone (Path, At) SELECT Path, @now FROM Media WHERE Id = @mediaId",
            new { mediaId, now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() }, tx);

    /// <summary>Those heard of within <see cref="Wait"/> (path here → when, in ms since 1970); older ones are forgotten.</summary>
    public static Dictionary<string, long> Recent(GalleryDatabase database)
    {
        using var db = database.Open();
        var since = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - (long)Wait.TotalMilliseconds;
        db.Execute("DELETE FROM _SyncGone WHERE At < @since", new { since });
        return db.Query<(string Path, long At)>("SELECT Path, At FROM _SyncGone")
            .ToDictionary(r => r.Path, r => r.At, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The file at <paramref name="path"/> (written at <paramref name="modifiedTicks"/>, UTC) is one removed elsewhere and
    /// not changed since: leave it for OneDrive to remove.
    /// </summary>
    public static bool IsLeftOver(Dictionary<string, long> recent, string path, long modifiedTicks) =>
        recent.Count > 0
        && recent.TryGetValue(path, out var at)
        && new DateTimeOffset(modifiedTicks, TimeSpan.Zero).ToUnixTimeMilliseconds() <= at;
}
