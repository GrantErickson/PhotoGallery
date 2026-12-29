using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// Ids for new rows that no two computers sharing a library make for different things. Rows with a name of their own
/// (a photo's or folder's path, a tag's name, OneDrive's id for a person, an OpenStreetMap key) get an id made from it,
/// the same on every computer, so two computers adding the same photo make one row; the rest (albums, your places,
/// changes for OneDrive) get <see cref="New"/> ones. Rows from before the library was shared keep their ids, and a
/// library that isn't shared numbers its photos, folders, people and OpenStreetMap places as it always has.
/// </summary>
public static class SyncIds
{
    private static readonly long Epoch = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    private static long _last;

    /// <summary>
    /// A new id: milliseconds since 2020 with 12 random bits after them, so ids still go up in the order rows were made
    /// (later ones sort after) and two computers making one in the same millisecond have 1 chance in 4,096 of a clash.
    /// Below 2^53 (what JavaScript numbers hold exactly) until 2089.
    /// </summary>
    public static long New()
    {
        var id = ((DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Epoch) << 12) | (long)(uint)Random.Shared.Next(4096);
        while (true)
        {
            var last = Interlocked.Read(ref _last);
            var next = Math.Max(id, last + 1); // never the same twice here, even if the clock goes back
            if (Interlocked.CompareExchange(ref _last, next, last) == last) return next;
        }
    }

    /// <summary>
    /// The id for a tag: the same on every computer for the same name and source (so two computers making "Christmas" at
    /// once make one tag), unless a tag that was renamed already has it, then a <see cref="New"/> one.
    /// </summary>
    public static long ForTag(IDbConnection db, IDbTransaction? tx, string name, int source)
    {
        var id = TagHash(name, source);
        var holder = db.QueryFirstOrDefault<(string Name, int Source)?>("SELECT Name, Source FROM Tags WHERE Id = @id", new { id }, tx);
        return holder is not { } h || (h.Source == source && AsciiFold(h.Name) == AsciiFold(name)) ? id : New();
    }

    internal static long TagHash(string name, int source) => Hash($"{source}\n{AsciiFold(name)}");

    // Made from a name only when the library is shared; otherwise null, for the next number as always.

    /// <summary>The id for a photo or video at this path (on this computer; made from its shared form).</summary>
    public static long? ForMedia(IDbConnection db, IDbTransaction? tx, string path, SyncPaths paths) =>
        Shared(db, tx) ? ForName(db, tx, "Media", "Path", PathHash("media", path, paths), path, fold: true) : null;

    /// <summary>The id for a folder at this path.</summary>
    public static long? ForFolder(IDbConnection db, IDbTransaction? tx, string path, SyncPaths paths) =>
        Shared(db, tx) ? ForName(db, tx, "Folders", "Path", PathHash("folder", path, paths), path, fold: true) : null;

    /// <summary>The id for a person OneDrive knows by this id.</summary>
    public static long? ForPerson(IDbConnection db, IDbTransaction? tx, string oneDrivePersonId) =>
        Shared(db, tx) ? ForName(db, tx, "People", "OneDrivePersonId", Hash($"person\n{oneDrivePersonId}"), oneDrivePersonId, fold: false) : null;

    /// <summary>The id for an OpenStreetMap place with this key.</summary>
    public static long? ForPoi(IDbConnection db, IDbTransaction? tx, string osmKey) =>
        Shared(db, tx) ? ForName(db, tx, "Pois", "OsmKey", Hash($"poi\n{osmKey}"), osmKey, fold: false) : null;

    private static bool Shared(IDbConnection db, IDbTransaction? tx) =>
        db.ExecuteScalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '_SyncMeta'", transaction: tx) > 0;

    internal static long PathHash(string kind, string path, SyncPaths paths) =>
        Hash($"{kind}\n{AsciiFold(Path.TrimEndingDirectorySeparator(paths.ToShared(path)))}");

    /// <summary>The id made from the name, unless another row already has it (1 chance in a few billion), then a new one.</summary>
    private static long ForName(IDbConnection db, IDbTransaction? tx, string table, string column, long id, string name, bool fold)
    {
        var holder = db.QueryFirstOrDefault<string?>($"SELECT \"{column}\" FROM \"{table}\" WHERE Id = @id", new { id }, tx);
        if (holder is null) return id;
        return (fold ? AsciiFold(holder) == AsciiFold(name) : holder == name) ? id : New();
    }

    /// <summary>52 bits of the text's SHA-256, never 0.</summary>
    private static long Hash(string text)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(text), hash);
        var id = BitConverter.ToInt64(hash) & ((1L << 52) - 1);
        return id == 0 ? 1 : id;
    }

    /// <summary>Lower-cases A–Z only, as SQLite's NOCASE does (paths and tag names are unique by it).</summary>
    internal static string AsciiFold(string s) => string.Create(s.Length, s, (span, src) =>
    {
        for (var i = 0; i < src.Length; i++) span[i] = src[i] is >= 'A' and <= 'Z' ? (char)(src[i] + 32) : src[i];
    });
}
