using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// The computer in charge of a shared library: one with every photo on its disk, which does the work only one computer
/// may do. It removes photos whose files are gone (another computer may just not have some folders), runs the jobs that
/// use outside services or change files (OneDrive's people and tags, publishing, OpenStreetMap, compressing videos), and
/// writes the full copies. Which one it is is shared like any change: taking charge hands it over, and the latest wins.
/// A library that isn't shared has only this computer, which is in charge.
/// </summary>
public static class ComputerInCharge
{
    /// <summary>The SyncState row naming it.</summary>
    internal const string Key = "InCharge";

    /// <summary>The id of the computer in charge: null if none is, or the library isn't shared.</summary>
    public static string? Id(SqliteConnection db, SqliteTransaction? tx = null) =>
        SyncSchema.IsEnabled(db, tx) ? db.ExecuteScalar<string?>("SELECT Value FROM SyncState WHERE Key = @Key", new { Key }, tx) : null;

    public static bool IsThisComputer(SqliteConnection db, SqliteTransaction? tx = null)
    {
        if (!SyncSchema.IsEnabled(db, tx)) return true;
        var me = db.ExecuteScalar<string?>("SELECT Value FROM _SyncMeta WHERE Key = 'Computer'", transaction: tx);
        return me is not null && me == Id(db, tx);
    }

    public static bool IsThisComputer(GalleryDatabase database)
    {
        using var db = database.Open();
        return IsThisComputer(db);
    }

    /// <summary>Makes this computer the one in charge; the others hear of it with its next changes.</summary>
    public static void Take(GalleryDatabase database)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        Take(db, tx);
        tx.Commit();
    }

    internal static void Take(SqliteConnection db, SqliteTransaction tx)
    {
        var me = db.ExecuteScalar<string?>("SELECT Value FROM _SyncMeta WHERE Key = 'Computer'", transaction: tx)
                 ?? throw new InvalidOperationException("This library isn't shared");
        db.Execute("INSERT INTO SyncState (Key, Value) VALUES (@Key, @me) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value", new { Key, me }, tx);
    }

    /// <summary>
    /// Why this computer can't be the one in charge, or null if it can: each of the library's folders that's in OneDrive
    /// must be set to "Always keep on this device", and no photo or video the library has may be only online here.
    /// </summary>
    public static string? WhyNot(GalleryDatabase database, IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            if (!Directory.Exists(root)) return $"{root} isn't on this computer.";
            var inOneDrive = !string.Equals(database.Paths.ToShared(root), root, StringComparison.Ordinal);
            if (inOneDrive && !CloudFiles.IsPinned(root)) return $"{root} isn't set to \"Always keep on this device\" in OneDrive.";
        }
        using var db = database.Open();
        var online = db.ExecuteScalar<long>("SELECT count(*) FROM Media WHERE OnlineOnly = 1");
        return online > 0 ? $"{online:N0} of the library's photos and videos are only in OneDrive, not on this computer." : null;
    }
}
