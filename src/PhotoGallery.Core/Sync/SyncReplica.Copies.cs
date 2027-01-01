using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// Full copies of the library: written by the computer in charge (weekly, or when asked), they let a computer join (or
/// be rebuilt) without reading every change file since the start, and let old change files go. Each is a list
/// (<see cref="CopyManifest"/>) of pieces named by their content, so a new copy only writes the pieces that changed.
/// </summary>
public sealed partial class SyncReplica
{
    /// <summary>How many copies are kept.</summary>
    public const int CopiesKept = 4;

    /// <summary>Rows of a table below which it's one piece.</summary>
    private const int SmallTable = 20_000;

    /// <summary>
    /// Writes a full copy of the library as this computer has it (after writing out what's waiting here), then lets
    /// copies beyond the newest <see cref="CopiesKept"/> go. <paramref name="roots"/>: the library's folders, here.
    /// </summary>
    public async Task<string> WriteCopyAsync(IEnumerable<string> roots, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            WriteChanges(new SyncResult());
            var path = WriteCopy(roots.Select(Paths.ToShared).ToList(), ct);
            PruneCopies(folder);
            return path;
        }
        finally { _gate.Release(); }
    }

    private string WriteCopy(List<string> roots, CancellationToken ct)
    {
        Directory.CreateDirectory(folder.Copies);
        using var db = database.Open();
        // One snapshot (the rows, and how far they include each computer's changes) that only reads, so writing goes on
        // while the copy is written.
        using var tx = db.BeginTransaction(deferred: true);
        var me = ComputerId(db, tx);
        var @base = BaseStamp(db, tx);
        var includes = db.Query<(string Key, long Value)>("SELECT Key, Value FROM _SyncMeta WHERE Key LIKE 'Read:%'", transaction: tx)
            .ToDictionary(r => r.Key[5..], r => r.Value, StringComparer.Ordinal);
        includes[me] = (Meta<long?>(db, tx, "NextFile") ?? 1) - 1;

        var pieces = new List<CopyPiece>();
        var mediaBuckets = new Dictionary<long, string>();
        // Open for the whole copy: a piece has the rows of several tables (each line says which).
        var writers = new Dictionary<(string Group, string Bucket), PieceWriter>();
        try
        {
            foreach (var table in SyncSchema.Read(db, tx))
            {
                ct.ThrowIfCancellationRequested();
                var born = db.Query<(string Pk, long? Born, string? BornBy)>("SELECT Pk, Born, BornBy FROM _SyncRows WHERE Tbl = @Name AND Born IS NOT NULL", new { table.Name }, tx)
                    .ToDictionary(r => r.Pk, r => new Stamp(r.Born!.Value, r.BornBy ?? ""), StringComparer.Ordinal);
                var cells = db.Query<(string Pk, string Col, long Clock, string By)>("SELECT Pk, Col, Clock, By FROM _SyncCells WHERE Tbl = @Name", new { table.Name }, tx)
                    .GroupBy(c => c.Pk, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.ToDictionary(c => c.Col, c => new Stamp(c.Clock, c.By), StringComparer.Ordinal), StringComparer.Ordinal);
                var only = table.Only is null ? "" : $" WHERE {string.Format(table.Only, $"\"{table.Name}\"")}"; // not rows each computer keeps
                var count = db.ExecuteScalar<long>($"SELECT count(*) FROM \"{table.Name}\"{only}", transaction: tx);
                var group = Group(table, count);
                var byMedia = table.Key[0] == "MediaId";

                using var command = db.CreateCommand();
                command.Transaction = tx;
                command.CommandText = $"SELECT {SyncSchema.KeySql(table, $"\"{table.Name}\"")}, {string.Join(", ", table.Columns.Select(c => $"\"{c}\""))} " +
                                      $"FROM \"{table.Name}\"{only} ORDER BY {string.Join(", ", table.Key.Select(k => $"\"{k}\""))}";
                using var reader = command.ExecuteReader();
                var values = new object?[table.Columns.Length];
                while (reader.Read())
                {
                    var key = reader.GetString(0);
                    for (var i = 0; i < values.Length; i++) values[i] = reader.GetValue(i + 1);
                    var bucket = group == LibraryGroup ? "all" : Bucket(table, values, born.TryGetValue(key, out var b) ? b : @base, byMedia, mediaBuckets);
                    if (!writers.TryGetValue((group, bucket), out var writer)) writers[(group, bucket)] = writer = new PieceWriter(folder.Copies);
                    writer.Row(table.Name, key, Outgoing(table, values, table.Values),
                        born.TryGetValue(key, out var stamp) && stamp.CompareTo(@base) != 0 ? stamp : null,
                        cells.GetValueOrDefault(key));
                }
            }
            foreach (var ((group, _), writer) in writers.OrderBy(w => w.Key.Group, StringComparer.Ordinal).ThenBy(w => w.Key.Bucket, StringComparer.Ordinal))
                pieces.Add(new CopyPiece(group, writer.Complete(group), writer.Rows));
        }
        finally
        {
            foreach (var writer in writers.Values) writer.Dispose();
        }

        // Rows removed, so a change from before their removal that arrives later can't bring them back.
        using (var writer = new PieceWriter(folder.Copies))
        {
            foreach (var t in db.Query<(string Tbl, string Pk, long? Born, string? BornBy, long Died, string DiedBy)>(
                         "SELECT Tbl, Pk, Born, BornBy, Died, DiedBy FROM _SyncRows WHERE Died IS NOT NULL ORDER BY Tbl, Pk", transaction: tx))
                writer.Tombstone(t.Tbl, t.Pk, new Stamp(t.Died, t.DiedBy), t.Born is { } bc ? new Stamp(bc, t.BornBy ?? "") : null);
            if (writer.Rows > 0) pieces.Add(new CopyPiece(Tombstones, writer.Complete(Tombstones), writer.Rows));
        }

        var made = DateTimeOffset.UtcNow;
        var manifest = new CopyManifest { Made = made, By = me, Base = @base.ToString(), Includes = includes, Roots = roots, Pieces = pieces };
        var name = $"{made:yyyy-MM-dd-HHmmss.fff}-{me}.json"; // newest last, by name
        var temp = Path.Combine(folder.Copies, $"~{name}.partial");
        File.WriteAllText(temp, JsonSerializer.Serialize(manifest, SyncJson.Default.CopyManifest));
        var final = Path.Combine(folder.Copies, name);
        File.Move(temp, final, overwrite: true);
        tx.Commit();
        return final;
    }

    private const string Tombstones = "Tombstones";

    /// <summary>The piece every small table goes in together.</summary>
    private const string LibraryGroup = "Library";

    /// <summary>Tables of what's found in photos: big, and changed only when photos are looked at again.</summary>
    private static readonly HashSet<string> SearchTables = new(StringComparer.Ordinal) { "Embeddings", "PhotoText", "Transcripts" };

    /// <summary>
    /// Which group of tables a table's rows go in, so a copy is a few big pieces (not one per table and range): what's
    /// found in photos (big, seldom changed) by itself; the photos and the rest about each of them together; every small
    /// table in one; a big table of something else (places nearby) by itself.
    /// </summary>
    private static string Group(SyncTable table, long count) =>
        SearchTables.Contains(table.Name) ? "Search"
        : table.Name == "Media" || table.Key[0] == "MediaId" ? "Media"
        : count < SmallTable ? LibraryGroup
        : table.Name;

    /// <summary>
    /// Which piece of its group a row goes in, so most pieces stay the same from one copy to the next: rows from before
    /// sharing (or with small ids) by ranges of 50,000 ids; newer rows by the month they were made; rows about a photo
    /// with their photo.
    /// </summary>
    private static string Bucket(SyncTable table, object?[] values, Stamp born, bool byMedia, Dictionary<long, string> mediaBuckets)
    {
        var first = values[Array.IndexOf(table.Columns, table.Key[0])];
        if (first is not long id) return "all";
        if (table.Name != "Media" && byMedia && mediaBuckets.TryGetValue(id, out var bucket)) return bucket;
        bucket = id < 1L << 32 ? $"{id / 50_000:D6}" : $"m{DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, born.Clock)):yyyyMM}";
        if (table.Name == "Media") mediaBuckets[id] = bucket;
        return bucket;
    }

    /// <summary>
    /// Writes one piece: gzip-compressed JSON lines, named by a hash of what's in them, so a piece that's the same as
    /// one already written is that one.
    /// </summary>
    private sealed class PieceWriter : IDisposable
    {
        private readonly string _folder, _temp;
        private readonly FileStream _file;
        private readonly GZipStream _gzip;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly ArrayBufferWriter<byte> _buffer = new(4096);
        private readonly Utf8JsonWriter _json;
        private bool _done;

        public long Rows { get; private set; }

        public PieceWriter(string folder)
        {
            _folder = folder;
            _temp = Path.Combine(folder, $"~piece-{Guid.NewGuid():N}.partial");
            _file = new FileStream(_temp, FileMode.Create, FileAccess.Write, FileShare.None);
            _gzip = new GZipStream(_file, CompressionLevel.Optimal);
            _json = new Utf8JsonWriter(_buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        }

        public void Row(string table, string key, Dictionary<string, object?> values, Stamp? born, Dictionary<string, Stamp>? times)
        {
            _json.WriteStartObject();
            _json.WriteString("table", table);
            _json.WritePropertyName("key");
            _json.WriteRawValue(key, skipInputValidation: true);
            _json.WritePropertyName("values");
            SyncValues.Write(_json, values);
            if (born is { } b) _json.WriteString("born", b.ToString());
            if (times is { Count: > 0 })
            {
                _json.WriteStartObject("times");
                foreach (var (column, stamp) in times.OrderBy(t => t.Key, StringComparer.Ordinal)) _json.WriteString(column, stamp.ToString());
                _json.WriteEndObject();
            }
            _json.WriteEndObject();
            EndLine();
        }

        public void Tombstone(string table, string key, Stamp died, Stamp? born)
        {
            _json.WriteStartObject();
            _json.WriteString("table", table);
            _json.WritePropertyName("key");
            _json.WriteRawValue(key, skipInputValidation: true);
            _json.WriteString("died", died.ToString());
            if (born is { } b) _json.WriteString("born", b.ToString());
            _json.WriteEndObject();
            EndLine();
        }

        private void EndLine()
        {
            _json.Flush();
            _json.Reset();
            _buffer.Write("\n"u8);
            _hash.AppendData(_buffer.WrittenSpan);
            _gzip.Write(_buffer.WrittenSpan);
            _buffer.ResetWrittenCount();
            Rows++;
        }

        /// <summary>Finishes the piece and gives its file name (in the copies folder).</summary>
        public string Complete(string table)
        {
            _json.Dispose();
            _gzip.Dispose();
            _file.Dispose();
            _done = true;
            var name = $"{table}-{Convert.ToHexStringLower(_hash.GetHashAndReset())[..16]}.jsonl.gz";
            var final = Path.Combine(_folder, name);
            // One already there is the same content: left as it is, since touching it would have OneDrive upload it again
            // (and every computer download it again). The new copy lists it, so pruning keeps it: only the computer in
            // charge writes and prunes copies, one after the other.
            if (File.Exists(final)) File.Delete(_temp);
            else File.Move(_temp, final);
            return name;
        }

        public void Dispose()
        {
            _hash.Dispose();
            if (_done) return;
            _json.Dispose();
            _gzip.Dispose();
            _file.Dispose();
            try { File.Delete(_temp); } catch (IOException) { }
        }
    }

    /// <summary>The newest full copy in the library folder (its path), if there is one.</summary>
    public static string? LatestCopy(LibraryFolder folder) =>
        Directory.Exists(folder.Copies)
            ? Directory.EnumerateFiles(folder.Copies, "*.json").Where(p => !LibraryFolder.IsPartial(p)).Order(StringComparer.Ordinal).LastOrDefault()
            : null;

    /// <summary>When the newest full copy was made; null if there's none (or it can't be read).</summary>
    public static DateTimeOffset? LatestCopyMade(LibraryFolder folder)
    {
        try
        {
            return LatestCopy(folder) is { } path ? ReadManifest(path).Made : null;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException)
        {
            return null;
        }
    }

    /// <summary>
    /// How big the change files written since the newest full copy are, all computers' together (all of them if there's
    /// no copy): what a computer joining now reads on top of the copy.
    /// </summary>
    public static long ChangeBytesSinceLatestCopy(LibraryFolder folder) =>
        LatestCopy(folder) is { } latest ? ChangeBytesSince(folder, ReadManifest(latest)) : ChangeBytesSince(folder, null);

    /// <summary>
    /// How big the change files that start after what <paramref name="copy"/> includes are (all of them with no copy).
    /// The rest of the file a copy ends in is left out: after a copy, each computer starts a new file.
    /// </summary>
    internal static long ChangeBytesSince(LibraryFolder folder, CopyManifest? copy)
    {
        long bytes = 0;
        foreach (var computer in folder.ComputerIds())
        {
            var included = copy?.Includes.GetValueOrDefault(computer) ?? 0;
            foreach (var (first, path) in folder.ChangeFiles(computer).Where(f => f.First > included))
                try { bytes += new FileInfo(path).Length; } catch (IOException) { }
        }
        return bytes;
    }

    /// <summary>The last batch of a computer's changes in the folder (0 if it has none here).</summary>
    internal static long LastBatch(LibraryFolder folder, string computer)
    {
        if (folder.ChangeFiles(computer) is not [.., var (first, path)]) return folder.OldChangeFiles(computer) is [.., var (number, _)] ? number : 0; // not moved into the new kind yet
        var read = ChangeLogReader.Read(path, 0, long.MaxValue);
        return read.LastBatch > 0 ? read.LastBatch : first - 1;
    }

    public static CopyManifest ReadManifest(string path) =>
        JsonSerializer.Deserialize(File.ReadAllText(path), SyncJson.Default.CopyManifest) ?? throw new InvalidDataException($"{path} is empty");

    /// <summary>
    /// Lets copies beyond the newest <see cref="CopiesKept"/> go, and the pieces no kept copy lists (once a day old, so
    /// a copy being written meanwhile keeps its own).
    /// </summary>
    public static void PruneCopies(LibraryFolder folder)
    {
        if (!Directory.Exists(folder.Copies)) return;
        var manifests = Directory.EnumerateFiles(folder.Copies, "*.json").Where(p => !LibraryFolder.IsPartial(p)).Order(StringComparer.Ordinal).ToList();
        foreach (var old in manifests.Take(Math.Max(0, manifests.Count - CopiesKept)))
            try { File.Delete(old); } catch (IOException) { }
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in manifests.Skip(Math.Max(0, manifests.Count - CopiesKept)))
            try { kept.UnionWith(ReadManifest(path).Pieces.Select(p => p.File)); }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException) { return; } // unsure what's in use: keep everything
        foreach (var piece in Directory.EnumerateFiles(folder.Copies, "*.jsonl.gz"))
            if (!kept.Contains(Path.GetFileName(piece)) && File.GetLastWriteTimeUtc(piece) < DateTime.UtcNow.AddDays(-1))
                try { File.Delete(piece); } catch (IOException) { }
    }

    /// <summary>
    /// What letting go of change files did: how many went and their size, and how many more the newest copy has that
    /// wait for the computers named to read them.
    /// </summary>
    public sealed record PruneResult(int Removed, long Bytes, int Waiting, IReadOnlyList<string> WaitingFor);

    /// <summary>
    /// Lets this computer's change files go once the newest copy includes all their batches (a computer joining starts
    /// from it) and every other computer heard from within <see cref="KeepChanges"/> has read them; one away longer
    /// rebuilds from the copy when it's back. Only this computer writes or removes its files: the one it adds to goes
    /// too if all that's in it is that old (the next batch starts a new one).
    /// </summary>
    public PruneResult PruneOwnChanges()
    {
        if (LatestCopy(folder) is not { } latest) return new(0, 0, 0, []);
        _gate.Wait(); // not while a batch is being added
        try
        {
            string me;
            long last;
            using (var db = database.Open())
            {
                me = ComputerId(db, null);
                last = (Meta<long?>(db, null, "NextFile") ?? 1) - 1;
            }
            var included = ReadManifest(latest).Includes.GetValueOrDefault(me);
            var upTo = included;
            var waitingFor = new List<string>();
            foreach (var other in folder.ComputerIds().Where(c => c != me).Order(StringComparer.Ordinal))
            {
                var info = folder.ReadComputer(other);
                if (info is not null && info.Written < DateTimeOffset.UtcNow - KeepChanges) continue;
                var read = info?.Read.GetValueOrDefault(me) ?? 0; // what it has read can't be told (yet): it may need them all
                if (read >= included) continue;
                upTo = Math.Min(upTo, read);
                waitingFor.Add(info?.Name ?? other);
            }
            int removed = 0, waiting = 0;
            long bytes = 0;
            var files = folder.ChangeFiles(me);
            for (var i = 0; i < files.Count; i++)
            {
                var lastInFile = i + 1 < files.Count ? files[i + 1].First - 1 : last;
                if (lastInFile > included) continue; // the copy doesn't have all of it
                if (lastInFile > upTo) { waiting++; continue; }
                try
                {
                    var size = new FileInfo(files[i].Path).Length;
                    File.Delete(files[i].Path);
                    removed++;
                    bytes += size;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            return new(removed, bytes, waiting, waitingFor);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Makes <paramref name="target"/> (a new, migrated database) the library as a full copy has it, ready to take in the
    /// change files written since. A new computer gets a new id; one being rebuilt passes its own (<paramref name="computer"/>),
    /// and reads its own change files the copy didn't have. Returns the library's folders on this computer.
    /// <paramref name="pieceRead"/> hears how many of the copy's pieces are read, of how many (on a computer joining, each
    /// is downloaded by OneDrive as it's read).
    /// </summary>
    public static List<string> Join(string manifestPath, LibraryFolder folder, GalleryDatabase target, string? name = null, string? computer = null,
        Action<int, int>? pieceRead = null)
    {
        var manifest = ReadManifest(manifestPath);
        if (manifest.Format > LibraryFolder.Format) throw new InvalidDataException("The library was shared by a newer version of Photo Gallery: update this one first");
        var paths = target.Paths;
        using var db = target.Open();
        db.Execute("PRAGMA foreign_keys=OFF");
        try
        {
            using var tx = db.BeginTransaction();
            var me = EnableIn(db, tx, name, computer);
            db.Execute("INSERT INTO _SyncQuiet (X) VALUES (1)", transaction: tx);
            var tables = SyncSchema.Read(db, tx).ToDictionary(t => t.Name, StringComparer.Ordinal);
            var seen = manifest.Made.ToUnixTimeMilliseconds();
            var piecesRead = 0;
            foreach (var piece in manifest.Pieces)
            {
                pieceRead?.Invoke(piecesRead++, manifest.Pieces.Count);
                var path = Path.Combine(folder.Copies, piece.File);
                if (piece.Table == Tombstones)
                {
                    foreach (var line in PieceLines(path))
                    {
                        var died = Stamp.Parse(line.GetProperty("died").GetString()!);
                        var born = line.TryGetProperty("born", out var b) ? Stamp.Parse(b.GetString()!) : (Stamp?)null;
                        db.Execute("INSERT OR REPLACE INTO _SyncRows (Tbl, Pk, Born, BornBy, Died, DiedBy) VALUES (@table, @key, @bornClock, @bornBy, @Clock, @Computer)",
                            new { table = line.GetProperty("table").GetString(), key = line.GetProperty("key").GetRawText(), bornClock = born?.Clock, bornBy = born?.Computer, died.Clock, died.Computer }, tx);
                    }
                    continue;
                }
                // A piece of several tables says each line's (the first format's pieces were one table each).
                var inserters = new Dictionary<string, RowInserter>(StringComparer.Ordinal);
                try
                {
                foreach (var line in PieceLines(path))
                {
                    var tableName = line.TryGetProperty("table", out var t) ? t.GetString()! : piece.Table;
                    if (!tables.TryGetValue(tableName, out var table)) continue; // a table this version doesn't have
                    if (!inserters.TryGetValue(tableName, out var insert)) inserters[tableName] = insert = new RowInserter(db, tx, table, paths);
                    var key = line.GetProperty("key").GetRawText();
                    insert.Row(KeyValues(key), SyncValues.Read(line.GetProperty("values")));
                    if (line.TryGetProperty("born", out var b))
                    {
                        var born = Stamp.Parse(b.GetString()!);
                        seen = Math.Max(seen, born.Clock);
                        db.Execute("INSERT OR REPLACE INTO _SyncRows (Tbl, Pk, Born, BornBy) VALUES (@Name, @key, @Clock, @Computer)", new { table.Name, key, born.Clock, born.Computer }, tx);
                    }
                    if (line.TryGetProperty("times", out var times))
                        foreach (var c in times.EnumerateObject())
                        {
                            var stamp = Stamp.Parse(c.Value.GetString()!);
                            seen = Math.Max(seen, stamp.Clock);
                            db.Execute("INSERT OR REPLACE INTO _SyncCells (Tbl, Pk, Col, Clock, By) VALUES (@Name, @key, @column, @Clock, @Computer)",
                                new { table.Name, key, column = c.Name, stamp.Clock, stamp.Computer }, tx);
                        }
                }
                }
                finally
                {
                    foreach (var insert in inserters.Values) insert.Dispose();
                }
            }
            SetMeta(db, tx, "Base", manifest.Base);
            foreach (var (other, last) in manifest.Includes) SetMeta(db, tx, $"Read:{other}", last);
            // A computer rebuilt keeps its id: its next batch follows the last it wrote, in a new file.
            SetMeta(db, tx, "NextFile", Math.Max(LastBatch(folder, me), manifest.Includes.GetValueOrDefault(me)) + 1);
            SetMeta(db, tx, "Seen", seen);
            // The copy's details were read from the files by the rules of now: this computer needn't read its own again.
            db.Execute("INSERT OR REPLACE INTO SyncState (Key, Value) VALUES ('MetadataVersion', @metadata), ('UndatedVersion', @undated)",
                new { metadata = Indexing.LibraryIndexer.MetadataVersion.ToString(CultureInfo.InvariantCulture),
                      undated = Indexing.LibraryIndexer.UndatedVersion.ToString(CultureInfo.InvariantCulture) }, tx);
            db.Execute("DELETE FROM _SyncQuiet", transaction: tx);
            SearchIndex.Rebuild(db, tx, db.Query<long>("SELECT Id FROM Media", transaction: tx).AsList());
            tx.Commit();
        }
        finally { db.Execute("PRAGMA foreign_keys=ON"); }
        return manifest.Roots.Select(paths.ToLocal).ToList();
    }

    private static IEnumerable<JsonElement> PieceLines(string path)
    {
        using var file = File.OpenRead(path);
        using var gzip = new GZipStream(file, CompressionMode.Decompress);
        using var reader = new StreamReader(gzip, Encoding.UTF8);
        while (reader.ReadLine() is { } text)
        {
            if (text.Length == 0) continue;
            using var doc = JsonDocument.Parse(text);
            yield return doc.RootElement.Clone();
        }
    }

    /// <summary>Inserts a table's rows from a copy with one prepared statement (made again if a row has other columns).</summary>
    private sealed class RowInserter(SqliteConnection db, SqliteTransaction tx, SyncTable table, SyncPaths paths) : IDisposable
    {
        private SqliteCommand? _command;
        private List<string>? _columns;

        public void Row(object?[] key, Dictionary<string, object?> values)
        {
            var columns = values.Keys.Where(c => table.Columns.Contains(c) && !table.Key.Contains(c)).ToList();
            if (_command is null || !columns.SequenceEqual(_columns!))
            {
                _command?.Dispose();
                _columns = columns;
                var all = table.Key.Concat(columns).Concat(table.Local).ToList();
                _command = db.CreateCommand();
                _command.Transaction = tx;
                _command.CommandText = $"INSERT OR REPLACE INTO \"{table.Name}\" ({string.Join(", ", all.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", all.Select((_, i) => $"$v{i}"))})";
                for (var i = 0; i < all.Count; i++) _command.Parameters.Add(new SqliteParameter($"$v{i}", null));
                _command.Prepare();
            }
            var p = 0;
            foreach (var k in key) _command.Parameters[p++].Value = k ?? DBNull.Value;
            foreach (var c in columns)
                _command.Parameters[p++].Value = values[c] is string s && table.PathColumns.Contains(c) ? paths.ToLocal(s) : values[c] ?? DBNull.Value;
            foreach (var local in table.Local) _command.Parameters[p++].Value = Local(local, values) ?? DBNull.Value;
            _command.ExecuteNonQuery();
        }

        private object? Local(string column, Dictionary<string, object?> values)
        {
            if (table.Name == "Media" && column == "OnlineOnly")
            {
                var path = values.GetValueOrDefault("Path") is string s ? paths.ToLocal(s) : null;
                return path is not null && File.Exists(path) && !CloudFiles.IsOnlineOnly(path) ? 0L : 1L;
            }
            return null;
        }

        public void Dispose() => _command?.Dispose();
    }
}
