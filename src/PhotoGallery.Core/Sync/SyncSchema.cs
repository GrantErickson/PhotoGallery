using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace PhotoGallery.Core.Sync;

/// <summary>A table that goes to the hub: its primary key, all its columns (in order), and those holding file paths.</summary>
internal sealed record SyncTable(string Name, string[] Key, string[] Columns, string[] PathColumns, string? Only)
{
    public IEnumerable<string> Values => Columns.Except(Key);
}

/// <summary>
/// What a copy of the library shares with the hub, and how it notes its changes: triggers on each shared table write
/// the row's key, the columns that changed and when to <c>_SyncLog</c>, which <see cref="SyncReplica"/> sends and empties.
/// Writes made while <c>_SyncQuiet</c> has a row (changes coming from the hub) aren't noted.
/// </summary>
public static class SyncSchema
{
    /// <summary>
    /// The shared tables, with their path columns (translated by <see cref="SyncPaths"/>) and, for SyncState, which rows
    /// stay on each computer (what's being done there right now). The full-text index isn't shared: each copy keeps its own.
    /// </summary>
    private static readonly (string Table, string[] Paths, string? Only)[] Shared =
    [
        ("Folders", ["Path", "Name"], null),
        ("Media", ["Path"], null),
        ("Tags", [], null),
        ("MediaTags", [], null),
        ("People", [], null),
        ("MediaFaces", [], null),
        ("PersonAliases", [], null),
        ("Albums", [], null),
        ("AlbumMedia", [], null),
        ("Edits", [], null),
        ("Transcripts", [], null),
        ("PhotoText", [], null),
        ("Places", [], null),
        ("MediaPlaces", [], null),
        ("Embeddings", [], null),
        ("Pois", [], null),
        ("PoiTiles", [], null),
        ("PeopleChanges", [], null),
        ("Compressions", [], null),
        ("PublishedCaptions", [], null),
        ("PublishedTags", [], null),
        ("PublishedFavorites", [], null),
        ("PublishedAlbums", [], null),
        ("PublishedAlbumMedia", [], null),
        ("PublishRefusals", [], null),
        ("AlbumsToPublish", [], null),
        ("SyncState", [], "{0}.Key NOT IN ('TranscribingNow', 'CompressionStaged')"),
    ];

    /// <summary>Milliseconds since 1970 by this computer's clock, in SQL.</summary>
    private const string Clock = "CAST((julianday('now') - 2440587.5) * 86400000.0 AS INTEGER)";

    private const string NotQuiet = "NOT EXISTS (SELECT 1 FROM _SyncQuiet)";

    private const string LocalTables =
        """
        CREATE TABLE IF NOT EXISTS _SyncMeta (Key TEXT PRIMARY KEY, Value);
        CREATE TABLE IF NOT EXISTS _SyncLog (
            Seq   INTEGER PRIMARY KEY,
            Tbl   TEXT NOT NULL,
            Pk    TEXT NOT NULL,
            Cols  TEXT,
            Clock INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS _SyncQuiet (X INTEGER);
        """;

    /// <summary>This database has been made a copy (<see cref="Enable"/>).</summary>
    public static bool IsEnabled(SqliteConnection db, SqliteTransaction? tx = null) =>
        db.ExecuteScalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '_SyncMeta'", transaction: tx) > 0;

    /// <summary>Makes the database a copy: its own tables, a new copy id, and the triggers.</summary>
    internal static void Enable(SqliteConnection db, SqliteTransaction tx)
    {
        db.Execute(LocalTables, transaction: tx);
        db.Execute("INSERT OR IGNORE INTO _SyncMeta (Key, Value) VALUES ('Replica', @id)", new { id = Guid.NewGuid().ToString("N") }, tx);
        InstallTriggers(db, tx);
    }

    /// <summary>
    /// (Re)makes every shared table's triggers for the columns it has now: after a migration added some, a column the
    /// old triggers don't know would go unnoticed.
    /// </summary>
    public static void InstallTriggers(SqliteConnection db, SqliteTransaction tx)
    {
        RemoveTriggers(db, tx);
        foreach (var table in Read(db, tx))
            db.Execute(Triggers(table), transaction: tx);
    }

    public static void RemoveTriggers(SqliteConnection db, SqliteTransaction tx)
    {
        foreach (var name in db.Query<string>("SELECT name FROM sqlite_master WHERE type = 'trigger' AND name LIKE '\\_sync\\_%' ESCAPE '\\'", transaction: tx).AsList())
            db.Execute($"DROP TRIGGER \"{name}\"", transaction: tx);
    }

    /// <summary>The shared tables as they are in this database (one an older database doesn't have yet is left out).</summary>
    internal static List<SyncTable> Read(SqliteConnection db, SqliteTransaction? tx)
    {
        var tables = new List<SyncTable>();
        foreach (var (name, paths, only) in Shared)
        {
            var columns = db.Query<(string Name, long Pk)>("SELECT name, pk FROM pragma_table_info(@name) ORDER BY cid", new { name }, tx).AsList();
            if (columns.Count == 0) continue;
            var key = columns.Where(c => c.Pk > 0).OrderBy(c => c.Pk).Select(c => c.Name).ToArray();
            if (key.Length == 0) throw new InvalidOperationException($"{name} has no primary key, so it can't be shared");
            tables.Add(new SyncTable(name, key, columns.Select(c => c.Name).ToArray(), paths, only));
        }
        return tables;
    }

    /// <summary>The key of a row as SQL: json_array of its key columns (as the hub knows it).</summary>
    internal static string KeySql(SyncTable table, string row) => $"json_array({string.Join(", ", table.Key.Select(k => $"{row}.\"{k}\""))})";

    private static string Triggers(SyncTable t)
    {
        string Only(string row) => t.Only is null ? "" : " AND " + string.Format(t.Only, row);
        // COLLATE BINARY: a change of case is a change (NOCASE columns would otherwise call 'a' and 'A' the same).
        string Differs(string column) => $"OLD.\"{column}\" COLLATE BINARY IS NOT NEW.\"{column}\"";
        var keyChanged = string.Join(" OR ", t.Key.Select(Differs));
        var changed = t.Values.Any()
            ? string.Join(" || ", t.Values.Select(c => $"CASE WHEN {Differs(c)} THEN '{c},' ELSE '' END"))
            : "''";
        var name = t.Name;
        var sql = new StringBuilder();
        sql.Append($"""
            CREATE TRIGGER "_sync_{name}_i" AFTER INSERT ON "{name}" WHEN {NotQuiet}{Only("NEW")}
            BEGIN
                INSERT INTO _SyncLog (Tbl, Pk, Cols, Clock) VALUES ('{name}', {KeySql(t, "NEW")}, '*', {Clock});
            END;
            CREATE TRIGGER "_sync_{name}_u" AFTER UPDATE ON "{name}" WHEN {NotQuiet}
            BEGIN
                INSERT INTO _SyncLog (Tbl, Pk, Cols, Clock) SELECT '{name}', {KeySql(t, "OLD")}, NULL, {Clock} WHERE ({keyChanged}){Only("OLD")};
                INSERT INTO _SyncLog (Tbl, Pk, Cols, Clock)
                    SELECT '{name}', {KeySql(t, "NEW")}, CASE WHEN {keyChanged} THEN '*' ELSE c END, {Clock}
                    FROM (SELECT rtrim({changed}, ',') AS c)
                    WHERE ({keyChanged} OR c <> ''){Only("NEW")};
            END;
            CREATE TRIGGER "_sync_{name}_d" AFTER DELETE ON "{name}" WHEN {NotQuiet}{Only("OLD")}
            BEGIN
                INSERT INTO _SyncLog (Tbl, Pk, Cols, Clock) VALUES ('{name}', {KeySql(t, "OLD")}, NULL, {Clock});
            END;
            """);
        return sql.ToString();
    }
}
