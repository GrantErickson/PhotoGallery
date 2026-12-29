using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// This computer's copy of the library, kept in step with the others through a hub: <see cref="SyncAsync"/> sends what
/// changed here (noted by <see cref="SyncSchema"/>'s triggers) and takes in what changed elsewhere. Reading never waits
/// for the hub: everything is in the local database.
/// </summary>
public sealed class SyncReplica(GalleryDatabase database, ISyncHub hub, SyncPaths paths)
{
    /// <summary>Rows sent or taken in per request.</summary>
    public int BatchSize { get; init; } = 1000;

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>Makes the database a copy (if it isn't one). The first copy then sends everything with <see cref="SeedAsync"/>.</summary>
    public void Enable()
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        SyncSchema.Enable(db, tx);
        tx.Commit();
    }

    public bool IsEnabled
    {
        get { using var db = database.Open(); return SyncSchema.IsEnabled(db); }
    }

    /// <summary>This copy's id (made by <see cref="Enable"/>).</summary>
    public string Id
    {
        get
        {
            using var db = database.Open();
            return db.ExecuteScalar<string>("SELECT Value FROM _SyncMeta WHERE Key = 'Replica'")
                   ?? throw new InvalidOperationException("This library isn't a copy");
        }
    }

    /// <summary>Changes noted here and not sent yet.</summary>
    public long Pending
    {
        get { using var db = database.Open(); return db.ExecuteScalar<long>("SELECT count(*) FROM _SyncLog"); }
    }

    /// <summary>How far this copy has taken in the hub's changes.</summary>
    public long Pulled
    {
        get { using var db = database.Open(); return ReadPulled(db, null); }
    }

    /// <summary>
    /// Sends every shared row, as made now: for the first copy, the one whose library the hub starts from. Changes made
    /// meanwhile are noted as usual and go with the next <see cref="SyncAsync"/>.
    /// </summary>
    public async Task<int> SeedAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var replica = Id;
            var sent = 0;
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            using var db = database.Open();
            foreach (var table in SyncSchema.Read(db, null))
            {
                var batch = new List<RowChange>(BatchSize);
                using var command = db.CreateCommand();
                command.CommandText = $"SELECT {string.Join(", ", table.Columns.Select(c => $"\"{c}\""))}, {SyncSchema.KeySql(table, $"\"{table.Name}\"")} FROM \"{table.Name}\"";
                using var reader = await command.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    var cells = new Dictionary<string, CellChange>(table.Columns.Length, StringComparer.Ordinal);
                    for (var i = 0; i < table.Columns.Length; i++)
                        cells[table.Columns[i]] = new CellChange(Outgoing(table, table.Columns[i], reader.GetValue(i)), now);
                    batch.Add(new RowChange(table.Name, reader.GetString(table.Columns.Length), now, null, cells));
                    if (batch.Count < BatchSize) continue;
                    await hub.PushAsync(replica, batch, ct);
                    sent += batch.Count;
                    batch = new List<RowChange>(BatchSize);
                }
                if (batch.Count == 0) continue;
                await hub.PushAsync(replica, batch, ct);
                sent += batch.Count;
            }
            return sent;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Sends what changed here, then takes in what changed elsewhere, until up to date.</summary>
    public async Task<SyncResult> SyncAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var result = new SyncResult();
            var replica = Id;
            result.Pushed = await PushAsync(replica, ct);
            await PullAsync(replica, result, ct);
            return result;
        }
        finally { _gate.Release(); }
    }

    // ---------- Sending ----------

    private sealed record LogEntry(long Seq, string Tbl, string Pk, string? Cols, long Clock);

    private async Task<int> PushAsync(string replica, CancellationToken ct)
    {
        var sent = 0;
        while (true)
        {
            List<RowChange> changes;
            long upTo;
            using (var db = database.Open())
            {
                var entries = db.Query<LogEntry>("SELECT Seq, Tbl, Pk, Cols, Clock FROM _SyncLog ORDER BY Seq LIMIT @BatchSize", new { BatchSize }).AsList();
                if (entries.Count == 0) return sent;
                upTo = entries[^1].Seq;
                changes = Changes(db, entries);
            }
            if (changes.Count > 0) await hub.PushAsync(replica, changes, ct);
            using (var db = database.Open())
                db.Execute("DELETE FROM _SyncLog WHERE Seq <= @upTo", new { upTo });
            sent += changes.Count;
        }
    }

    /// <summary>
    /// What to send for the rows these log entries are about, in the order they were first changed: each one's values
    /// now (whatever it went through to get there), each value with when it last changed here, or that it's gone.
    /// </summary>
    private List<RowChange> Changes(SqliteConnection db, List<LogEntry> entries)
    {
        var tables = SyncSchema.Read(db, null).ToDictionary(t => t.Name, StringComparer.Ordinal);
        var changes = new List<RowChange>();
        foreach (var group in entries.GroupBy(e => (e.Tbl, e.Pk)))
        {
            if (!tables.TryGetValue(group.Key.Tbl, out var table)) continue; // not shared (any more)
            var values = ReadRow(db, table, group.Key.Pk);
            if (values is null)
            {
                var deleted = group.Where(e => e.Cols is null).Select(e => e.Clock).DefaultIfEmpty(group.Max(e => e.Clock)).Max();
                changes.Add(new RowChange(table.Name, group.Key.Pk, null, deleted, new Dictionary<string, CellChange>()));
                continue;
            }

            var clocks = new Dictionary<string, long>(StringComparer.Ordinal);
            long? inserted = null;
            foreach (var entry in group)
            {
                if (entry.Cols == "*")
                {
                    inserted = Math.Max(inserted ?? 0, entry.Clock);
                    foreach (var column in table.Columns) clocks[column] = Math.Max(clocks.GetValueOrDefault(column), entry.Clock);
                }
                else if (entry.Cols is not null)
                    foreach (var column in entry.Cols.Split(','))
                        clocks[column] = Math.Max(clocks.GetValueOrDefault(column), entry.Clock);
            }
            var cells = new Dictionary<string, CellChange>(table.Columns.Length, StringComparer.Ordinal);
            for (var i = 0; i < table.Columns.Length; i++)
                cells[table.Columns[i]] = new CellChange(Outgoing(table, table.Columns[i], values[i]), clocks.GetValueOrDefault(table.Columns[i]));
            changes.Add(new RowChange(table.Name, group.Key.Pk, inserted, null, cells));
        }
        return changes;
    }

    private static object?[]? ReadRow(SqliteConnection db, SyncTable table, string key)
    {
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT {string.Join(", ", table.Columns.Select(c => $"\"{c}\""))} FROM \"{table.Name}\" WHERE {KeyWhere(table)}";
        AddKey(command, table, key);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var values = new object?[table.Columns.Length];
        for (var i = 0; i < values.Length; i++) values[i] = reader.GetValue(i);
        return values;
    }

    private object? Outgoing(SyncTable table, string column, object? value) =>
        value is DBNull ? null : value is string s && table.PathColumns.Contains(column) ? paths.ToShared(s) : value;

    // ---------- Taking in ----------

    private static long ReadPulled(SqliteConnection db, SqliteTransaction? tx) =>
        db.ExecuteScalar<long?>("SELECT Value FROM _SyncMeta WHERE Key = 'Pulled'", transaction: tx) ?? 0;

    private async Task PullAsync(string replica, SyncResult result, CancellationToken ct)
    {
        while (true)
        {
            long since;
            using (var db = database.Open()) since = ReadPulled(db, null);
            var pulled = await hub.PullAsync(replica, since, BatchSize, ct);
            if (pulled.Through <= since) return;
            Apply(pulled, result);
            if (pulled.Through >= pulled.Head) return;
        }
    }

    /// <summary>
    /// Writes rows from the hub, quietly (they aren't noted as changes made here), with foreign keys off: rows arrive in
    /// the order they last changed, not the order they were made, so a photo can come before its folder. A value
    /// changed here and not sent yet is kept (it goes next, and the hub decides); so is a row made or deleted here.
    /// </summary>
    private void Apply(PullResult pulled, SyncResult result)
    {
        using var db = database.Open();
        db.Execute("PRAGMA foreign_keys=OFF");
        try
        {
            using var tx = db.BeginTransaction();
            db.Execute("INSERT INTO _SyncQuiet (X) VALUES (1)", transaction: tx);
            var tables = SyncSchema.Read(db, tx).ToDictionary(t => t.Name, StringComparer.Ordinal);
            var touched = new Touched();
            // What's waiting to be sent, read once (the log has no index, which would slow every write): usually little,
            // as changes are sent just before taking any in.
            var pending = db.Query<(string Tbl, string Pk, string? Cols)>("SELECT Tbl, Pk, Cols FROM _SyncLog", transaction: tx)
                .GroupBy(e => (e.Tbl, e.Pk)).ToDictionary(g => g.Key, g => g.Select(e => e.Cols).ToList());
            foreach (var row in pulled.Rows)
            {
                if (!tables.TryGetValue(row.Table, out var table)) continue; // a table this version doesn't share or know
                var waiting = pending.GetValueOrDefault((row.Table, row.Key)) ?? [];
                if (waiting.Any(c => c is null or "*")) continue;
                var keep = waiting.SelectMany(c => c!.Split(',')).ToHashSet(StringComparer.Ordinal);

                if (!row.Exists || row.Values is null) Delete(db, tx, table, row.Key);
                else if (!Upsert(db, tx, table, row, keep)) { result.Skipped++; continue; }
                touched.Note(table, row.Key, row.Exists);
                result.Pulled++;
            }
            db.Execute("DELETE FROM _SyncQuiet", transaction: tx);
            db.Execute("INSERT INTO _SyncMeta (Key, Value) VALUES ('Pulled', @Through) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value",
                new { pulled.Through }, tx);
            touched.Refresh(db, tx, result);
            tx.Commit();
        }
        finally { db.Execute("PRAGMA foreign_keys=ON"); }
    }

    private bool Upsert(SqliteConnection db, SqliteTransaction tx, SyncTable table, PulledRow row, HashSet<string> keep)
    {
        var columns = table.Columns.Where(row.Values!.ContainsKey).ToList();
        var set = columns.Where(c => !table.Key.Contains(c) && !keep.Contains(c)).Select(c => $"\"{c}\" = excluded.\"{c}\"").ToList();
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText =
            $"INSERT INTO \"{table.Name}\" ({string.Join(", ", columns.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", columns.Select((_, i) => $"$v{i}"))}) " +
            $"ON CONFLICT ({string.Join(", ", table.Key.Select(k => $"\"{k}\""))}) DO " + (set.Count > 0 ? "UPDATE SET " + string.Join(", ", set) : "NOTHING");
        for (var i = 0; i < columns.Count; i++)
        {
            var value = row.Values![columns[i]];
            if (value is string s && table.PathColumns.Contains(columns[i])) value = paths.ToLocal(s);
            command.Parameters.AddWithValue($"$v{i}", value ?? DBNull.Value);
        }
        try { command.ExecuteNonQuery(); }
        catch (SqliteException e) when (e.SqliteErrorCode == 19) // another row here has a value only one may have
        {
            RemoveClashes(db, tx, table, row.Key, columns, command.Parameters);
            try { command.ExecuteNonQuery(); }
            catch (SqliteException again) when (again.SqliteErrorCode == 19)
            {
                // Left out rather than stopping every sync after it; a later change to the row brings it again.
                Log.Error($"Sync: couldn't take in {table.Name} {row.Key}", again);
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Takes out rows here that have the same unique value (a path, a tag's name) as one coming from the hub, under
    /// another key: the hub's is the one every copy will end up with, and what happened to these will come too.
    /// </summary>
    private static void RemoveClashes(SqliteConnection db, SqliteTransaction tx, SyncTable table, string key, List<string> columns, SqliteParameterCollection values)
    {
        var indexes = db.Query<string>("SELECT name FROM pragma_index_list(@Name) WHERE \"unique\" = 1 AND origin <> 'pk'", new { table.Name }, tx).AsList();
        foreach (var index in indexes)
        {
            var indexColumns = db.Query<string>("SELECT name FROM pragma_index_info(@index) ORDER BY seqno", new { index }, tx).AsList();
            if (indexColumns.Any(c => !columns.Contains(c))) continue;
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = $"DELETE FROM \"{table.Name}\" WHERE {string.Join(" AND ", indexColumns.Select(c => $"\"{c}\" = $v{columns.IndexOf(c)}"))} AND NOT ({KeyWhere(table)})";
            foreach (var c in indexColumns) command.Parameters.AddWithValue($"$v{columns.IndexOf(c)}", values[$"$v{columns.IndexOf(c)}"].Value);
            AddKey(command, table, key);
            var removed = command.ExecuteNonQuery();
            if (removed > 0) Log.Info($"Sync: {removed} row(s) in {table.Name} gave way to one from the hub with the same {string.Join(", ", indexColumns)}");
        }
    }

    private static void Delete(SqliteConnection db, SqliteTransaction tx, SyncTable table, string key)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"DELETE FROM \"{table.Name}\" WHERE {KeyWhere(table)}";
        AddKey(command, table, key);
        command.ExecuteNonQuery();
    }

    private static string KeyWhere(SyncTable table) => string.Join(" AND ", table.Key.Select((k, i) => $"\"{k}\" = $k{i}"));

    private static void AddKey(SqliteCommand command, SyncTable table, string key)
    {
        var values = KeyValues(key);
        if (values.Length != table.Key.Length) throw new InvalidOperationException($"Key {key} doesn't fit {table.Name}");
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"$k{i}", values[i] ?? DBNull.Value);
    }

    internal static object?[] KeyValues(string key)
    {
        using var json = JsonDocument.Parse(key);
        return json.RootElement.EnumerateArray().Select(e => e.ValueKind switch
        {
            JsonValueKind.Number => e.TryGetInt64(out var l) ? l : (object)e.GetDouble(),
            JsonValueKind.String => e.GetString(),
            JsonValueKind.Null => null,
            _ => throw new InvalidOperationException($"Unexpected key part in {key}"),
        }).ToArray();
    }

    /// <summary>What rows from the hub touched, so the full-text index and what's kept in memory can follow.</summary>
    private sealed class Touched
    {
        private readonly HashSet<long> _media = [], _gone = [], _embeddings = [];
        private readonly Dictionary<string, HashSet<long>> _owners = new(StringComparer.Ordinal); // Tags, People… → their ids
        private readonly HashSet<string> _tables = new(StringComparer.Ordinal);

        /// <summary>Tables whose rows are about one item, keyed by it first.</summary>
        private static readonly HashSet<string> ByMedia = new(StringComparer.Ordinal)
            { "MediaTags", "MediaFaces", "MediaPlaces", "Transcripts", "PhotoText", "Embeddings", "Edits" };

        /// <summary>Tables whose names or places show in items' search text, and how to find those items.</summary>
        private static readonly Dictionary<string, string> Owners = new(StringComparer.Ordinal)
        {
            ["Tags"] = "SELECT MediaId FROM MediaTags WHERE TagId IN @ids",
            ["People"] = "SELECT MediaId FROM MediaFaces WHERE PersonId IN @ids",
            ["Places"] = "SELECT MediaId FROM MediaPlaces WHERE PlaceId IN @ids",
            ["Pois"] = "SELECT Id FROM Media WHERE PoiId IN @ids",
            ["Folders"] = "SELECT Id FROM Media WHERE FolderId IN @ids",
        };

        public void Note(SyncTable table, string key, bool exists)
        {
            _tables.Add(table.Name);
            if (table.Name == "Media")
            {
                var id = Convert.ToInt64(KeyValues(key)[0]);
                (exists ? _media : _gone).Add(id);
                if (exists) _gone.Remove(id); else _media.Remove(id);
            }
            else if (ByMedia.Contains(table.Name))
            {
                var id = Convert.ToInt64(KeyValues(key)[0]);
                _media.Add(id);
                if (table.Name == "Embeddings") _embeddings.Add(id);
            }
            else if (Owners.ContainsKey(table.Name))
            {
                if (!_owners.TryGetValue(table.Name, out var ids)) _owners[table.Name] = ids = [];
                ids.Add(Convert.ToInt64(KeyValues(key)[0]));
            }
        }

        public void Refresh(SqliteConnection db, SqliteTransaction tx, SyncResult result)
        {
            foreach (var (table, ids) in _owners)
                foreach (var chunk in ids.Chunk(500))
                    _media.UnionWith(db.Query<long>(Owners[table], new { ids = chunk }, tx));
            _media.ExceptWith(_gone);
            foreach (var chunk in _gone.Chunk(500))
                db.Execute("DELETE FROM MediaFts WHERE rowid IN @chunk", new { chunk }, tx);
            SearchIndex.Rebuild(db, tx, _media);

            result.Media.UnionWith(_media);
            result.Media.ExceptWith(_gone);
            result.Removed.UnionWith(_gone);
            result.Embeddings.UnionWith(_embeddings);
            result.Tables.UnionWith(_tables);
        }
    }
}

/// <summary>What a <see cref="SyncReplica.SyncAsync"/> did, so the app can show it.</summary>
public sealed class SyncResult
{
    /// <summary>Rows sent.</summary>
    public int Pushed { get; set; }

    /// <summary>Rows from the hub written here.</summary>
    public int Pulled { get; set; }

    /// <summary>Rows from the hub that couldn't be written here (see the log).</summary>
    public int Skipped { get; set; }

    /// <summary>Items that changed (or arrived), and items that left the library.</summary>
    public HashSet<long> Media { get; } = [];
    public HashSet<long> Removed { get; } = [];

    /// <summary>Items whose embedding changed or went (for the similarity index in memory).</summary>
    public HashSet<long> Embeddings { get; } = [];

    public HashSet<string> Tables { get; } = new(StringComparer.Ordinal);
}
