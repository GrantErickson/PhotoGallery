using Dapper;
using Microsoft.Data.Sqlite;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// The database's foreign keys, for merging with them turned off (rows arrive in any order): what removing a row takes
/// with it, and whether a row arriving belongs to one that was removed.
/// </summary>
internal sealed class ForeignKeys(SqliteConnection db, SqliteTransaction tx)
{
    /// <summary>A foreign key: <see cref="From"/> columns of <see cref="Child"/> refer to <see cref="To"/> columns of <see cref="Parent"/>.</summary>
    private sealed record Key(string Child, string[] From, string Parent, string[] To, string OnDelete);

    private List<Key>? _all;
    private readonly Dictionary<string, string[]> _primaryKeys = new(StringComparer.OrdinalIgnoreCase);

    private List<Key> All => _all ??= Load();

    private List<Key> Load()
    {
        var rows = db.Query<(string Child, long Id, long Seq, string Parent, string From, string? To, string OnDelete)>(
            """
            SELECT m.name, p.id, p.seq, p."table", p."from", p."to", p.on_delete
            FROM sqlite_master m JOIN pragma_foreign_key_list(m.name) p
            WHERE m.type = 'table'
            """, transaction: tx);
        return rows.GroupBy(r => (r.Child, r.Id)).Select(g =>
        {
            var parts = g.OrderBy(r => r.Seq).ToList();
            var parent = parts[0].Parent;
            var to = parts.Any(p => p.To is null) ? PrimaryKey(parent) : parts.Select(p => p.To!).ToArray();
            return new Key(g.Key.Child, parts.Select(p => p.From).ToArray(), parent, to, parts[0].OnDelete.ToUpperInvariant());
        }).ToList();
    }

    private string[] PrimaryKey(string table)
    {
        if (_primaryKeys.TryGetValue(table, out var key)) return key;
        key = db.Query<(string Name, long Pk)>("SELECT name, pk FROM pragma_table_info(@table)", new { table }, tx)
            .Where(c => c.Pk > 0).OrderBy(c => c.Pk).Select(c => c.Name).ToArray();
        if (key.Length == 0) key = ["rowid"];
        return _primaryKeys[table] = key;
    }

    /// <summary>
    /// A row about to be made refers to a row removed here (and recorded as removed, not just not arrived yet) through a
    /// key that takes it with its parent: it would have gone with it.
    /// </summary>
    public bool ParentRemoved(string table, string[] keyColumns, object?[] keyValues, List<string> columns, Dictionary<string, object?> values)
    {
        foreach (var fk in All.Where(k => string.Equals(k.Child, table, StringComparison.OrdinalIgnoreCase) && k.OnDelete == "CASCADE"))
        {
            var parentValues = new object?[fk.From.Length];
            var complete = true;
            for (var i = 0; i < fk.From.Length; i++)
            {
                var k = Array.IndexOf(keyColumns, fk.From[i]);
                parentValues[i] = k >= 0 ? keyValues[k] : columns.Contains(fk.From[i]) ? values[fk.From[i]] : null;
                if (parentValues[i] is null) complete = false;
            }
            if (!complete) continue;
            if (Exists(fk.Parent, fk.To, parentValues)) continue;
            if (!fk.To.SequenceEqual(PrimaryKey(fk.Parent), StringComparer.OrdinalIgnoreCase)) continue;
            var parentKey = KeyText(parentValues);
            var removed = db.ExecuteScalar<long>(
                "SELECT count(*) FROM _SyncRows WHERE Tbl = @Parent AND Pk = @parentKey AND Died IS NOT NULL AND (Born IS NULL OR Died > Born OR Died = Born AND DiedBy > BornBy)",
                new { fk.Parent, parentKey }, tx) > 0;
            if (removed) return true;
        }
        return false;
    }

    /// <summary>Removes the row and what refers to it, as ON DELETE CASCADE and SET NULL would.</summary>
    public void DeleteCascading(string table, string[] keyColumns, object?[] keyValues, SyncReplica.Touched touched)
    {
        foreach (var fk in All.Where(k => string.Equals(k.Parent, table, StringComparison.OrdinalIgnoreCase)))
        {
            var referenced = fk.To.SequenceEqual(keyColumns, StringComparer.OrdinalIgnoreCase)
                ? keyValues
                : ReadColumns(table, keyColumns, keyValues, fk.To);
            if (referenced is null || referenced.Any(v => v is null)) continue;
            var where = string.Join(" AND ", fk.From.Select((c, i) => $"\"{c}\" = $p{i}"));
            if (fk.OnDelete == "CASCADE")
            {
                var childKey = PrimaryKey(fk.Child);
                var children = Query(fk.Child, childKey, where, referenced);
                foreach (var child in children)
                {
                    touched.Note(fk.Child, child, exists: false);
                    if (!string.Equals(fk.Child, table, StringComparison.OrdinalIgnoreCase) || !child.SequenceEqual(keyValues))
                        DeleteCascading(fk.Child, childKey, child, touched);
                }
            }
            else if (fk.OnDelete == "SET NULL")
            {
                using var command = db.CreateCommand();
                command.Transaction = tx;
                command.CommandText = $"UPDATE \"{fk.Child}\" SET {string.Join(", ", fk.From.Select(c => $"\"{c}\" = NULL"))} WHERE {where}";
                for (var i = 0; i < referenced.Length; i++) command.Parameters.AddWithValue($"$p{i}", referenced[i]);
                command.ExecuteNonQuery();
            }
        }
        using (var command = db.CreateCommand())
        {
            command.Transaction = tx;
            command.CommandText = $"DELETE FROM \"{table}\" WHERE {string.Join(" AND ", keyColumns.Select((c, i) => $"\"{c}\" = $k{i}"))}";
            for (var i = 0; i < keyValues.Length; i++) command.Parameters.AddWithValue($"$k{i}", keyValues[i] ?? DBNull.Value);
            command.ExecuteNonQuery();
        }
    }

    private bool Exists(string table, string[] columns, object?[] values)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT 1 FROM \"{table}\" WHERE {string.Join(" AND ", columns.Select((c, i) => $"\"{c}\" = $p{i}"))} LIMIT 1";
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"$p{i}", values[i]);
        return command.ExecuteScalar() is not null;
    }

    private object?[]? ReadColumns(string table, string[] keyColumns, object?[] keyValues, string[] columns)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT {string.Join(", ", columns.Select(c => $"\"{c}\""))} FROM \"{table}\" WHERE {string.Join(" AND ", keyColumns.Select((c, i) => $"\"{c}\" = $k{i}"))}";
        for (var i = 0; i < keyValues.Length; i++) command.Parameters.AddWithValue($"$k{i}", keyValues[i] ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var values = new object?[columns.Length];
        for (var i = 0; i < columns.Length; i++) values[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        return values;
    }

    private List<object?[]> Query(string table, string[] columns, string where, object?[] values)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT {string.Join(", ", columns.Select(c => $"\"{c}\""))} FROM \"{table}\" WHERE {where}";
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"$p{i}", values[i]);
        using var reader = command.ExecuteReader();
        var rows = new List<object?[]>();
        while (reader.Read())
        {
            var row = new object?[columns.Length];
            for (var i = 0; i < columns.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    /// <summary>A key as SQLite's json_array writes it (how rows are known in the change log and the files).</summary>
    private string KeyText(object?[] values)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT json_array({string.Join(", ", values.Select((_, i) => $"$j{i}"))})";
        for (var i = 0; i < values.Length; i++) command.Parameters.AddWithValue($"$j{i}", values[i] ?? DBNull.Value);
        return (string)command.ExecuteScalar()!;
    }
}
