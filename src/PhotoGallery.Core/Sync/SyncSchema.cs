using System.Text;
using Dapper;
using Microsoft.Data.Sqlite;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// A table the computers share: its primary key, its shared columns (in order), those holding file paths, which rows
/// stay on each computer, and the columns each computer keeps for itself.
/// </summary>
internal sealed record SyncTable(string Name, string[] Key, string[] Columns, string[] PathColumns, string? Only, string[] Local)
{
    public IEnumerable<string> Values => Columns.Except(Key);
}

/// <summary>
/// What a copy of the library shares with the other computers, and how it notes its changes: triggers on each shared
/// table write the row's key, the columns that changed and when to <c>_SyncLog</c>, which <see cref="SyncReplica"/>
/// writes out as change files and empties.
/// <list type="bullet">
/// <item>Writes made while <c>_SyncQuiet</c> has a row (changes coming from other computers) aren't noted.</item>
/// <item>Writes made while <c>_SyncWeak</c> has a row are noted at time 0, so anything else wins over them: details
/// guessed from a file's name, on a computer that doesn't have the file.</item>
/// <item>A change is never timed earlier than the newest change this computer has read (<c>Seen</c>), so a clock
/// running a little behind can't make a computer's own later change lose.</item>
/// </list>
/// <c>_SyncRows</c> and <c>_SyncCells</c> keep when (and by which computer) each row was made and removed, and each
/// field changed when that differs from when its row was made; rows from before the library was shared have the
/// library's base time.
/// </summary>
public static class SyncSchema
{
    /// <summary>SyncState rows each computer keeps for itself (before <see cref="Shared"/>, which uses it).</summary>
    internal static readonly string[] LocalStates = ["TranscribingNow", "CompressionStaged", "DateStaged", "MetadataVersion", "UndatedVersion"];

    /// <summary>
    /// The shared tables, with their path columns (translated by <see cref="SyncPaths"/>), for SyncState which rows stay on
    /// each computer (what's being done there right now, and by which rules it last read the files on its disk), and the
    /// columns each computer keeps for itself (whether the file is on its disk). The full-text index isn't shared: each
    /// computer keeps its own.
    /// </summary>
    private static readonly (string Table, string[] Paths, string? Only, string[] Local)[] Shared =
    [
        ("Folders", ["Path", "Name"], null, []),
        ("Media", ["Path"], null, ["OnlineOnly"]),
        ("Tags", [], null, []),
        ("MediaTags", [], null, []),
        ("People", [], null, []),
        ("MediaFaces", [], null, []),
        ("FaceRejections", [], null, []),
        ("FacePacks", [], null, []),
        ("PersonAliases", [], null, []),
        ("Albums", [], null, []),
        ("AlbumMedia", [], null, []),
        ("Edits", [], null, []),
        ("Transcripts", [], null, []),
        ("PhotoText", [], null, []),
        ("Places", [], null, []),
        ("MediaPlaces", [], null, []),
        ("Embeddings", [], null, []),
        ("Pois", [], null, []),
        ("PoiTiles", [], null, []),
        ("PeopleChanges", [], null, []),
        ("Compressions", [], null, []),
        ("PublishedCaptions", [], null, []),
        ("PublishedTags", [], null, []),
        ("PublishedFavorites", [], null, []),
        ("PublishedAlbums", [], null, []),
        ("PublishedAlbumMedia", [], null, []),
        ("PublishRefusals", [], null, []),
        ("AlbumsToPublish", [], null, []),
        ("ThumbPacks", [], null, []),
        ("SyncState", [], $"{{0}}.Key NOT IN ({string.Join(", ", LocalStates.Select(k => $"'{k}'"))})", []),
    ];

    /// <summary>When a change happens, in SQL: this computer's time in milliseconds since 1970, but never earlier than
    /// the newest change it has read; 0 for a weak write.</summary>
    private const string Clock =
        "CASE WHEN EXISTS (SELECT 1 FROM _SyncWeak) THEN 0 ELSE max(CAST((julianday('now') - 2440587.5) * 86400000.0 AS INTEGER), " +
        "coalesce((SELECT Value FROM _SyncMeta WHERE Key = 'Seen'), 0) + 1) END";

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
        CREATE TABLE IF NOT EXISTS _SyncWeak (X INTEGER);
        CREATE TABLE IF NOT EXISTS _SyncRows (
            Tbl    TEXT NOT NULL,
            Pk     TEXT NOT NULL,
            Born   INTEGER,
            BornBy TEXT,
            Died   INTEGER,
            DiedBy TEXT,
            PRIMARY KEY (Tbl, Pk)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _SyncCells (
            Tbl   TEXT NOT NULL,
            Pk    TEXT NOT NULL,
            Col   TEXT NOT NULL,
            Clock INTEGER NOT NULL,
            By    TEXT NOT NULL,
            PRIMARY KEY (Tbl, Pk, Col)
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _SyncMissing (MediaId INTEGER PRIMARY KEY, Since INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS _SyncGone (Path TEXT PRIMARY KEY COLLATE NOCASE, At INTEGER NOT NULL);
        """;

    /// <summary>This database is a copy of a shared library (<see cref="Enable"/>).</summary>
    public static bool IsEnabled(SqliteConnection db, SqliteTransaction? tx = null) =>
        db.ExecuteScalar<long>("SELECT count(*) FROM sqlite_master WHERE type = 'table' AND name = '_SyncMeta'", transaction: tx) > 0;

    /// <summary>Makes the database a copy: its own tables, this computer's id, and the triggers.</summary>
    internal static void Enable(SqliteConnection db, SqliteTransaction tx, string computer)
    {
        db.Execute(LocalTables, transaction: tx);
        db.Execute("INSERT OR IGNORE INTO _SyncMeta (Key, Value) VALUES ('Computer', @computer)", new { computer }, tx);
        InstallTriggers(db, tx);
    }

    /// <summary>
    /// (Re)makes every shared table's triggers for the columns it has now: after a migration added some, a column the
    /// old triggers don't know would go unnoticed.
    /// </summary>
    public static void InstallTriggers(SqliteConnection db, SqliteTransaction tx)
    {
        db.Execute(LocalTables, transaction: tx); // a copy made by an older version gets the tables it lacks
        RemoveTriggers(db, tx);
        foreach (var table in Read(db, tx))
            db.Execute(Triggers(table), transaction: tx);
    }

    public static void RemoveTriggers(SqliteConnection db, SqliteTransaction tx)
    {
        foreach (var name in db.Query<string>("SELECT name FROM sqlite_master WHERE type = 'trigger' AND name LIKE '\\_sync\\_%' ESCAPE '\\'", transaction: tx).AsList())
            db.Execute($"DROP TRIGGER \"{name}\"", transaction: tx);
    }

    /// <summary>
    /// Runs <paramref name="write"/> with its changes noted as weak (time 0): they give way to anything any computer
    /// writes. For details read from a file's name alone. Without sharing, it just runs.
    /// </summary>
    public static void Weakly(SqliteConnection db, SqliteTransaction tx, Action write)
    {
        var shared = IsEnabled(db, tx);
        if (shared) db.Execute("INSERT INTO _SyncWeak (X) VALUES (1)", transaction: tx);
        try { write(); }
        finally { if (shared) db.Execute("DELETE FROM _SyncWeak", transaction: tx); }
    }

    /// <summary>The shared tables as they are in this database (one an older database doesn't have yet is left out).</summary>
    internal static List<SyncTable> Read(SqliteConnection db, SqliteTransaction? tx)
    {
        var tables = new List<SyncTable>();
        foreach (var (name, paths, only, local) in Shared)
        {
            var columns = db.Query<(string Name, long Pk)>("SELECT name, pk FROM pragma_table_info(@name) ORDER BY cid", new { name }, tx).AsList();
            if (columns.Count == 0) continue;
            var key = columns.Where(c => c.Pk > 0).OrderBy(c => c.Pk).Select(c => c.Name).ToArray();
            if (key.Length == 0) throw new InvalidOperationException($"{name} has no primary key, so it can't be shared");
            tables.Add(new SyncTable(name, key, columns.Select(c => c.Name).Where(c => !local.Contains(c)).ToArray(), paths, only, local));
        }
        return tables;
    }

    /// <summary>The key of a row as SQL: json_array of its key columns (as every computer writes it).</summary>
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
