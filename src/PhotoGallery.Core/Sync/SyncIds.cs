using System.Data;
using System.Security.Cryptography;
using System.Text;
using Dapper;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// Ids for rows any copy of the library can make (albums, tags, your places, changes for OneDrive), so two computers
/// never make the same id for different rows. Rows only the worker makes (folders, photos, people, OpenStreetMap places)
/// keep SQLite's counting, as there's one worker at a time.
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

    internal static long TagHash(string name, int source)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"{source}\n{AsciiFold(name)}"), hash);
        var id = BitConverter.ToInt64(hash) & ((1L << 52) - 1);
        return id == 0 ? 1 : id;
    }

    /// <summary>Lower-cases A–Z only, as SQLite's NOCASE does (tag names are unique by it).</summary>
    private static string AsciiFold(string s) => string.Create(s.Length, s, (span, src) =>
    {
        for (var i = 0; i < src.Length; i++) span[i] = src[i] is >= 'A' and <= 'Z' ? (char)(src[i] + 32) : src[i];
    });
}
