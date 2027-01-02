using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// This computer's copy of a shared library, kept in step with the other computers' through the library folder:
/// <see cref="SyncAsync"/> writes what changed here (noted by <see cref="SyncSchema"/>'s triggers) as this computer's next
/// change file, then reads the change files the others wrote since and merges them in. Reading never waits for anyone:
/// everything is in the local database.
/// <para>
/// Merging is per field, latest wins (<see cref="Stamp"/>), the same on every computer whatever order the files arrive
/// in: a row exists if it was last made later than it was last removed, and each field holds the value written last.
/// So each computer keeps, besides its rows, when each was made and removed and when fields changed separately.
/// </para>
/// </summary>
public sealed partial class SyncReplica(GalleryDatabase database, LibraryFolder folder)
{
    /// <summary>Rows per read of the change log, and changes per transaction when merging.</summary>
    public int BatchSize { get; init; } = 2000;

    /// <summary>
    /// How long a computer not heard from holds back change files it hasn't read; one away longer rebuilds from a full
    /// copy when it's back. (The last <see cref="CopiesKept"/> copies are the folder's restore points.)
    /// </summary>
    public static TimeSpan KeepChanges { get; } = TimeSpan.FromDays(35);

    public LibraryFolder Folder => folder;

    /// <summary>For tests: runs after this computer's changes are written and before the others' are read.</summary>
    internal Action? BeforeReading { get; set; }

    /// <summary>Hears each batch of changes taken in from the other computers, with how many have been so far in this sync.</summary>
    public Action<int>? BatchTakenIn { get; set; }

    /// <summary>
    /// A change file this big gets no more batches: the next starts a new one. (One also starts after a full copy
    /// includes some of the file, so the old one can go once everyone has read it.) Settable for tests.
    /// </summary>
    internal static long ChangeFileMax { get; set; } = 16L << 20;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _computerWritten;
    private (string? Path, long Included) _copySeen;
    private string? _writer;

    private SyncPaths Paths => database.Paths;

    /// <summary>
    /// This database on this computer, as the batches it writes say: a copy of the disk on another computer (which would
    /// otherwise write as the same computer) is another writer.
    /// </summary>
    internal string Writer => _writer ??= Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
        System.Text.Encoding.UTF8.GetBytes($"{Environment.MachineName}|{Path.GetFullPath(database.Path).ToUpperInvariant()}")))[..12];

    /// <summary>Whether <paramref name="other"/> is this library's folder: it says so, or this computer has a folder in it.</summary>
    public bool Belongs(LibraryFolder other)
    {
        using var db = database.Open();
        if (!SyncSchema.IsEnabled(db) || Meta<string>(db, null, "Computer") is not { } me) return false; // never shared
        return other.ReadLibrary() is { } info ? info.Library == BaseStamp(db, null).ToString() : Directory.Exists(other.ComputerFolder(me));
    }

    // ---------- This computer ----------

    /// <summary>Makes the database a copy of a shared library, with a new id for this computer (if it isn't one already).</summary>
    public void Enable(string? name = null)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        EnableIn(db, tx, name);
        tx.Commit();
    }

    private static string EnableIn(SqliteConnection db, SqliteTransaction tx, string? name, string? computer = null)
    {
        name ??= Environment.MachineName;
        SyncSchema.Enable(db, tx, computer ?? NewComputerId(name));
        SetMeta(db, tx, "Name", name, onlyIfMissing: true);
        return db.ExecuteScalar<string>("SELECT Value FROM _SyncMeta WHERE Key = 'Computer'", transaction: tx)!;
    }

    /// <summary>A computer's id: its name (letters, digits and dashes) and four random hex digits, e.g. <c>Kitchen-3f2a</c>.</summary>
    public static string NewComputerId(string name)
    {
        var clean = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        if (clean.Length == 0) clean = "Computer";
        if (clean.Length > 24) clean = clean[..24];
        return $"{clean}-{Random.Shared.Next(0x10000):x4}";
    }

    public bool IsEnabled
    {
        get { using var db = database.Open(); return SyncSchema.IsEnabled(db); }
    }

    /// <summary>This computer's id (made by <see cref="Enable"/>): the name of its folder in the library folder.</summary>
    public string Id
    {
        get { using var db = database.Open(); return ComputerId(db, null); }
    }

    public string Name
    {
        get { using var db = database.Open(); return Meta<string>(db, null, "Name") ?? Environment.MachineName; }
    }

    private static string ComputerId(SqliteConnection db, SqliteTransaction? tx) =>
        Meta<string>(db, tx, "Computer") ?? throw new InvalidOperationException("This library isn't shared");

    /// <summary>Changes noted here and not written out yet.</summary>
    public long Pending
    {
        get { using var db = database.Open(); return db.ExecuteScalar<long>("SELECT count(*) FROM _SyncLog"); }
    }

    /// <summary>When the rows from before the library was shared count as made.</summary>
    public Stamp Base
    {
        get { using var db = database.Open(); return BaseStamp(db, null); }
    }

    private static Stamp BaseStamp(SqliteConnection db, SqliteTransaction? tx) =>
        Meta<string>(db, tx, "Base") is { } text ? Stamp.Parse(text) : new Stamp(0, "");

    /// <summary>The last change file taken in from each computer (this one's own included).</summary>
    public Dictionary<string, long> ReadPositions
    {
        get
        {
            using var db = database.Open();
            return db.Query<(string Key, long Value)>("SELECT Key, Value FROM _SyncMeta WHERE Key LIKE 'Read:%'")
                .ToDictionary(r => r.Key[5..], r => r.Value, StringComparer.Ordinal);
        }
    }

    /// <summary>
    /// The first computer: shares its library as it is now (every row counts as made now, by this computer), and is the
    /// one in charge (<see cref="ComputerInCharge"/>). The full copy others join from comes next (<see cref="WriteCopyAsync"/>).
    /// </summary>
    public void StartSharing(string? name = null)
    {
        string library;
        using (var db = database.Open())
        using (var tx = db.BeginTransaction())
        {
            var me = EnableIn(db, tx, name);
            library = new Stamp(Now(), me).ToString();
            SetMeta(db, tx, "Base", library);
            ComputerInCharge.Take(db, tx);
            db.Execute("DELETE FROM _SyncLog", transaction: tx); // all of it is in the full copy
            tx.Commit();
        }
        folder.WriteLibrary(library);
        WriteComputerInfo(force: true);
    }

    /// <summary>
    /// The folder was in the first format (moved here by the computer in charge): says which library it is, in this
    /// format. Each computer moves its own change files into the new kind when it next writes.
    /// </summary>
    public void UpdateFormat() => folder.WriteLibrary(Base.ToString());

    /// <summary>Writes what changed here, then takes in what changed on the other computers.</summary>
    public async Task<SyncResult> SyncAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var result = new SyncResult();
            WriteChanges(result);
            BeforeReading?.Invoke();
            ReadChanges(result, ct);
            WriteComputerInfo(force: result.Written > 0 || result.BatchesRead > 0);
            return result;
        }
        finally { _gate.Release(); }
    }

    private void WriteComputerInfo(bool force)
    {
        if (!force && DateTimeOffset.UtcNow - _computerWritten < TimeSpan.FromMinutes(10)) return;
        using var db = database.Open();
        var me = ComputerId(db, null);
        var read = db.Query<(string Key, long Value)>("SELECT Key, Value FROM _SyncMeta WHERE Key LIKE 'Read:%'")
            .Where(r => r.Key[5..] != me).ToDictionary(r => r.Key[5..], r => r.Value, StringComparer.Ordinal);
        try
        {
            folder.WriteComputer(new ComputerInfo
            {
                Id = me,
                Name = Meta<string>(db, null, "Name") ?? Environment.MachineName,
                App = typeof(SyncReplica).Assembly.GetName().Version?.ToString(),
                Written = DateTimeOffset.UtcNow,
                LastFile = (Meta<long?>(db, null, "NextFile") ?? 1) - 1,
                Read = read,
            });
            _computerWritten = DateTimeOffset.UtcNow;
        }
        catch (IOException e) { Log.Error("Sync: couldn't write computer.json", e); }
    }

    // ---------- Writing this computer's changes ----------

    private sealed record LogEntry(long Seq, string Tbl, string Pk, string? Cols, long Clock);

    /// <summary>What writing a line changes in the record of when things happened here.</summary>
    private sealed record StampUpdate(string Table, string Key, Stamp? Born = null, Stamp? Died = null, Dictionary<string, Stamp>? Cells = null);

    private void WriteChanges(SyncResult result)
    {
        string me;
        bool any;
        using (var db = database.Open())
        {
            me = ComputerId(db, null);
            any = db.ExecuteScalar<long>("SELECT EXISTS (SELECT 1 FROM _SyncLog)") == 1;
        }
        MoveOldChangeFiles(me);
        if (!any) return;
        var target = PrepareChangeFile(ref me); // before any line: it may make this computer another

        ChangeLogWriter? writer = null;
        try
        {
            var updates = new List<StampUpdate>();
            long upTo = 0, maxClock = 0;
            while (true)
            {
                using var db = database.Open();
                using var tx = db.BeginTransaction(deferred: true); // one snapshot for the batch, which only reads: writing goes on meanwhile
                var entries = db.Query<LogEntry>("SELECT Seq, Tbl, Pk, Cols, Clock FROM _SyncLog WHERE Seq > @upTo ORDER BY Seq LIMIT @BatchSize",
                    new { upTo, BatchSize }, tx).AsList();
                if (entries.Count == 0) break;
                upTo = entries[^1].Seq;
                var tables = SyncSchema.Read(db, tx).ToDictionary(t => t.Name, StringComparer.Ordinal);
                var @base = BaseStamp(db, tx);
                foreach (var group in entries.GroupBy(e => (e.Tbl, e.Pk)))
                {
                    if (!tables.TryGetValue(group.Key.Tbl, out var table)) continue; // not shared (any more)
                    if (BuildLine(db, tx, table, group.Key.Pk, group.ToList(), me, @base, out var update) is not { } line) continue;
                    writer ??= new ChangeLogWriter(target.Path, target.First, me, target.Create);
                    writer.Write(line);
                    updates.Add(update);
                    maxClock = Math.Max(maxClock, Math.Max(line.At, line.Times?.Values.DefaultIfEmpty().Max() ?? 0));
                }
            }
            if (upTo == 0) return;

            long length = 0;
            if (writer is not null) length = writer.Commit(target.Next, Writer);
            using (var db = database.Open())
            using (var tx = db.BeginTransaction())
            {
                foreach (var update in updates) Record(db, tx, update);
                db.Execute("DELETE FROM _SyncLog WHERE Seq <= @upTo", new { upTo }, tx);
                if (writer is not null)
                {
                    SetMeta(db, tx, "NextFile", target.Next + 1);
                    SetMeta(db, tx, $"Read:{me}", target.Next);
                    SetMeta(db, tx, "Segment", target.First);
                    SetMeta(db, tx, "SegmentEnd", length);
                    SetMeta(db, tx, "Seen", Math.Max(Meta<long?>(db, tx, "Seen") ?? 0, maxClock));
                }
                tx.Commit();
            }
            result.Written += writer?.Count ?? 0;
        }
        finally { writer?.Dispose(); }
    }

    /// <summary>
    /// Where this computer's next batch goes: <see cref="Path"/>, a change file starting at batch <see cref="First"/>
    /// (a new one when <see cref="Create"/>), as batch <see cref="Next"/>.
    /// </summary>
    private sealed record ChangeTarget(string Path, long First, bool Create, long Next);

    /// <summary>
    /// Settles where this computer's next batch goes. It's added to the change file it wrote last, ending where its last
    /// batch did (anything after that is a batch cut short by a crash, which no one took in). A new file starts when the
    /// newest full copy includes some of that one, when it's grown to <see cref="ChangeFileMax"/>, or when the newest
    /// file isn't one this computer knows it wrote (a crash just after starting it, a moved folder, a rebuild). A batch
    /// there that this database wrote but didn't note (a crash just after writing it) counts as written; one written by
    /// another copy of this database (a disk copied to another computer) makes this one another computer.
    /// </summary>
    private ChangeTarget PrepareChangeFile(ref string me)
    {
        long next, recorded, recordedEnd;
        using (var db = database.Open())
        {
            next = Meta<long?>(db, null, "NextFile") ?? 1;
            recorded = Meta<long?>(db, null, "Segment") ?? 0;
            recordedEnd = Meta<long?>(db, null, "SegmentEnd") ?? 0;
        }
        var files = folder.ChangeFiles(me);
        if (files.Count == 0) return new ChangeTarget(folder.ChangeFile(me, next), next, Create: true, next);

        var (first, path) = files[^1];
        var ours = first == recorded && !path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        var read = ChangeLogReader.Read(path, ours ? recordedEnd : 0, next - 1);
        var end = read.End;
        var last = read.LastBatch > 0 ? read.LastBatch : ours ? next - 1 : first - 1;
        if (last == next && read.LastWriter == Writer)
        {
            Log.Info($"Sync: batch {next} was written to {Path.GetFileName(path)} just before Photo Gallery last stopped; it counts as written");
            using var db = database.Open();
            using var tx = db.BeginTransaction();
            SetMeta(db, tx, "NextFile", next + 1);
            SetMeta(db, tx, $"Read:{me}", next);
            SetMeta(db, tx, "Segment", first);
            SetMeta(db, tx, "SegmentEnd", end);
            tx.Commit();
            next++;
            ours = !path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        }
        else if (last >= next)
        {
            me = TakeNewId(me, next, recorded, recordedEnd);
            return new ChangeTarget(folder.ChangeFile(me, 1), 1, Create: true, 1);
        }
        else if (last < next - 1)
            Log.Error($"Sync: {Path.GetFileName(path)} ends at batch {last}, not {next - 1} as this computer wrote it; going on in a new file");

        // What's after the last whole batch was cut short: no one took it in.
        if (ours && !path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) && end >= 0 && new FileInfo(path).Length > end)
            using (var file = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete))
                file.SetLength(end);

        var roll = !ours || last < next - 1 || new FileInfo(path).Length >= ChangeFileMax || IncludedInLatestCopy(me) >= first;
        return roll ? new ChangeTarget(folder.ChangeFile(me, next), next, Create: true, next) : new ChangeTarget(path, first, Create: false, next);
    }

    /// <summary>The last batch of this computer's the newest full copy includes (read again only when there's a new copy).</summary>
    private long IncludedInLatestCopy(string me)
    {
        if (LatestCopy(folder) is not { } latest) return 0;
        if (_copySeen.Path != latest)
            try { _copySeen = (latest, ReadManifest(latest).Includes.GetValueOrDefault(me)); }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException) { return 0; }
        return _copySeen.Included;
    }

    /// <summary>
    /// This computer's change file has a batch another copy of this database wrote: it was copied from another computer's
    /// disk, which still writes as the same computer. This one takes a new id (and reads the other's later batches as
    /// another computer's).
    /// </summary>
    private string TakeNewId(string old, long next, long segment, long segmentEnd)
    {
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var name = Meta<string>(db, tx, "Name") ?? Environment.MachineName;
        var id = NewComputerId(name);
        SetMeta(db, tx, "Computer", id);
        SetMeta(db, tx, $"Read:{old}", next - 1);
        if (segment > 0) SetMeta(db, tx, $"At:{old}", $"{segment}:{segmentEnd}"); // where this one's last batch ends there
        SetMeta(db, tx, "NextFile", 1);
        db.Execute("DELETE FROM _SyncMeta WHERE Key IN ('Segment', 'SegmentEnd')", transaction: tx);
        tx.Commit();
        Log.Info($"Sync: another computer writes as {old} (this one was copied from it); this one is now {id}");
        return id;
    }

    /// <summary>
    /// The first format's change files this computer still has (one per batch, in <c>changes\</c>) go into compressed
    /// change files of the new kind, each run of numbers one after another into one, batch numbers kept: what the others
    /// have read of them stays as it was. Only this computer moves its own.
    /// </summary>
    private void MoveOldChangeFiles(string me)
    {
        var dir = folder.OldChanges(me);
        if (!Directory.Exists(dir)) return;
        var old = folder.OldChangeFiles(me);
        var runs = new List<List<(long Number, string Path)>>();
        foreach (var file in old)
        {
            if (runs.Count == 0 || runs[^1][^1].Number + 1 != file.Number) runs.Add([]);
            runs[^1].Add(file);
        }
        // Moved before, and the old ones not all deleted (OneDrive had them): nothing to move again. Only moving them makes
        // this computer's change files of the new kind before it adds to one, so one starting at or before a run has it.
        var moved = folder.ChangeFiles(me);
        var written = 0;
        foreach (var run in runs)
        {
            var first = run[0].Number;
            var target = folder.ChangeFile(me, first) + ".gz";
            if (moved.Any(f => f.First <= first)) continue;
            written++;
            var temp = Path.Combine(folder.ComputerFolder(me), $"~{Path.GetFileName(target)}.partial");
            using (var file = File.Create(temp))
            using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Optimal))
            using (var json = new Utf8JsonWriter(gzip, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                void EndLine() { json.Flush(); json.Reset(); gzip.WriteByte((byte)'\n'); }
                json.WriteStartObject();
                json.WriteNumber("segment", first);
                json.WriteString("computer", me);
                json.WriteNumber("format", LibraryFolder.Format);
                json.WriteString("made", Stamp.Time(Now()));
                json.WriteEndObject();
                EndLine();
                foreach (var (number, path) in run)
                {
                    if (OldChangeFileReader.Read(path) is not { } content || content.Number != number)
                        throw new InvalidDataException($"{path} can't be read, so this computer's old change files weren't moved");
                    foreach (var line in content.Lines) { ChangeLineJson.Write(json, line); EndLine(); }
                    json.WriteStartObject();
                    json.WriteNumber("batch", number);
                    json.WriteNumber("changes", content.Lines.Count);
                    json.WriteString("written", Stamp.Time(Now()));
                    json.WriteString("writer", Writer);
                    json.WriteEndObject();
                    EndLine();
                }
            }
            File.Move(temp, target);
        }
        if (written > 0) Log.Info($"Sync: this computer's {old.Count:N0} change files of the first format went into {written:N0} of the new kind");
        // The old ones go, as far as OneDrive lets them now (it can hold a file or the folder a while): the rest next time.
        try
        {
            foreach (var path in Directory.EnumerateFiles(dir)) // half-written ones from crashes too
            {
                File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.ReadOnly);
                File.Delete(path);
            }
            var info = new DirectoryInfo(dir);
            info.Attributes &= ~FileAttributes.ReadOnly; // OneDrive can mark the emptied folder so, and then it can't go
            info.Delete();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (written > 0) Log.Info($"Sync: the first format's change files can't all be deleted yet ({e.Message}); next time");
        }
    }

    /// <summary>
    /// The line for a row changed here: made (or made again), with every value; changed, with the fields changed here
    /// later than anything taken in for them since; or removed. Null if everything changed here has since been beaten
    /// by later changes from other computers.
    /// </summary>
    private ChangeLine? BuildLine(SqliteConnection db, SqliteTransaction tx, SyncTable table, string key, List<LogEntry> entries,
        string me, Stamp @base, out StampUpdate update)
    {
        var values = ReadRow(db, tx, table, key);
        var stamps = LoadStamps(db, tx, table.Name, key);
        if (values is null)
        {
            var deleted = entries.Where(e => e.Cols is null).Select(e => e.Clock).DefaultIfEmpty(entries.Max(e => e.Clock)).Max();
            update = new StampUpdate(table.Name, key, Died: new Stamp(deleted, me));
            return new ChangeLine(table.Name, key, deleted, ChangeKind.Deleted, []);
        }

        long? inserted = null;
        var clocks = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (entry.Cols == "*")
            {
                inserted = Math.Max(inserted ?? long.MinValue, entry.Clock);
                foreach (var column in table.Values) clocks[column] = Math.Max(clocks.GetValueOrDefault(column, long.MinValue), entry.Clock);
            }
            else if (entry.Cols is not null)
                foreach (var column in entry.Cols.Split(','))
                    if (table.Columns.Contains(column))
                        clocks[column] = Math.Max(clocks.GetValueOrDefault(column, long.MinValue), entry.Clock);
        }

        var born = stamps.Born ?? @base;
        if (inserted is { } made && !(stamps.Born is { } b && b > new Stamp(made, me)))
        {
            var times = clocks.Where(c => c.Value > made).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);
            update = new StampUpdate(table.Name, key, Born: new Stamp(made, me), Cells: times.ToDictionary(t => t.Key, t => new Stamp(t.Value, me), StringComparer.Ordinal));
            return new ChangeLine(table.Name, key, made, ChangeKind.New, Outgoing(table, values, table.Values), times.Count > 0 ? times : null);
        }

        var won = clocks.Where(c => new Stamp(c.Value, me) > stamps.Cell(c.Key, born)).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);
        if (won.Count == 0)
        {
            update = new StampUpdate(table.Name, key);
            return null;
        }
        var at = won.Values.Max();
        var later = won.Where(c => c.Value != at).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal);
        update = new StampUpdate(table.Name, key, Cells: won.ToDictionary(c => c.Key, c => new Stamp(c.Value, me), StringComparer.Ordinal));
        return new ChangeLine(table.Name, key, at, ChangeKind.Set, Outgoing(table, values, won.Keys), later.Count > 0 ? later : null, born,
            Outgoing(table, values, table.Values.Where(c => !won.ContainsKey(c))));
    }

    private Dictionary<string, object?> Outgoing(SyncTable table, object?[] values, IEnumerable<string> columns)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var column in columns)
        {
            var value = values[Array.IndexOf(table.Columns, column)];
            result[column] = value is DBNull ? null : value is string s && table.PathColumns.Contains(column) ? Paths.ToShared(s) : value;
        }
        return result;
    }

    private static object?[]? ReadRow(SqliteConnection db, SqliteTransaction? tx, SyncTable table, string key)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT {string.Join(", ", table.Columns.Select(c => $"\"{c}\""))} FROM \"{table.Name}\" WHERE {KeyWhere(table)}";
        AddKey(command, table, key);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var values = new object?[table.Columns.Length];
        for (var i = 0; i < values.Length; i++) values[i] = reader.GetValue(i);
        return values;
    }

    // ---------- When things happened ----------

    /// <summary>When a row was made and removed (as recorded here), and when its fields changed when that differs.</summary>
    private sealed class RowStamps
    {
        public Stamp? Born, Died;
        public Dictionary<string, Stamp> Cells = new(StringComparer.Ordinal);

        /// <summary>When a field last changed: its own time, or else when its row was made.</summary>
        public Stamp Cell(string column, Stamp born) => Cells.TryGetValue(column, out var s) ? s : born;
    }

    private static RowStamps LoadStamps(SqliteConnection db, SqliteTransaction? tx, string table, string key)
    {
        var stamps = new RowStamps();
        var row = db.QueryFirstOrDefault<(long? Born, string? BornBy, long? Died, string? DiedBy)?>(
            "SELECT Born, BornBy, Died, DiedBy FROM _SyncRows WHERE Tbl = @table AND Pk = @key", new { table, key }, tx);
        if (row is { } r)
        {
            if (r.Born is { } born) stamps.Born = new Stamp(born, r.BornBy ?? "");
            if (r.Died is { } died) stamps.Died = new Stamp(died, r.DiedBy ?? "");
        }
        foreach (var c in db.Query<(string Col, long Clock, string By)>("SELECT Col, Clock, By FROM _SyncCells WHERE Tbl = @table AND Pk = @key", new { table, key }, tx))
            stamps.Cells[c.Col] = new Stamp(c.Clock, c.By);
        return stamps;
    }

    private static void Record(SqliteConnection db, SqliteTransaction tx, StampUpdate update)
    {
        var (table, key) = (update.Table, update.Key);
        if (update.Born is { } born)
        {
            db.Execute("""
                INSERT INTO _SyncRows (Tbl, Pk, Born, BornBy) VALUES (@table, @key, @Clock, @Computer)
                ON CONFLICT (Tbl, Pk) DO UPDATE SET Born = excluded.Born, BornBy = excluded.BornBy
                """, new { table, key, born.Clock, born.Computer }, tx);
            // A field last changed before the row was made again took the new row's value.
            db.Execute("DELETE FROM _SyncCells WHERE Tbl = @table AND Pk = @key AND (Clock < @Clock OR Clock = @Clock AND By <= @Computer)",
                new { table, key, born.Clock, born.Computer }, tx);
        }
        if (update.Died is { } died)
            db.Execute("""
                INSERT INTO _SyncRows (Tbl, Pk, Died, DiedBy) VALUES (@table, @key, @Clock, @Computer)
                ON CONFLICT (Tbl, Pk) DO UPDATE SET Died = excluded.Died, DiedBy = excluded.DiedBy
                    WHERE Died IS NULL OR excluded.Died > Died OR excluded.Died = Died AND excluded.DiedBy > DiedBy
                """, new { table, key, died.Clock, died.Computer }, tx);
        if (update.Cells is { Count: > 0 } cells)
            foreach (var (column, stamp) in cells)
                db.Execute("""
                    INSERT INTO _SyncCells (Tbl, Pk, Col, Clock, By) VALUES (@table, @key, @column, @Clock, @Computer)
                    ON CONFLICT (Tbl, Pk, Col) DO UPDATE SET Clock = excluded.Clock, By = excluded.By
                        WHERE excluded.Clock > Clock OR excluded.Clock = Clock AND excluded.By > By
                    """, new { table, key, column, stamp.Clock, stamp.Computer }, tx);
    }

    // ---------- Taking in the other computers' changes ----------

    private void ReadChanges(SyncResult result, CancellationToken ct)
    {
        string me;
        long ownLast;
        Dictionary<string, long> positions;
        Dictionary<string, string> hints;
        using (var db = database.Open())
        {
            me = ComputerId(db, null);
            ownLast = (Meta<long?>(db, null, "NextFile") ?? 1) - 1;
            positions = db.Query<(string Key, long Value)>("SELECT Key, Value FROM _SyncMeta WHERE Key LIKE 'Read:%'")
                .ToDictionary(r => r.Key[5..], r => r.Value, StringComparer.Ordinal);
            hints = db.Query<(string Key, string Value)>("SELECT Key, Value FROM _SyncMeta WHERE Key LIKE 'At:%'")
                .ToDictionary(r => r.Key[3..], r => r.Value, StringComparer.Ordinal);
        }
        foreach (var computer in folder.ComputerIds().Order(StringComparer.Ordinal))
        {
            var position = positions.GetValueOrDefault(computer);
            // This computer's own changes only after it was rebuilt from a copy that didn't have them all.
            if (computer == me && position >= ownLast) continue;
            var files = folder.ChangeFiles(computer);
            if (files.Count == 0) continue;
            // Where in which file the last batch taken in ended, so a file being added to isn't read from its start each time.
            var (hintFirst, hintEnd) = hints.TryGetValue(computer, out var hint) && hint.Split(':') is [var hintedFirst, var hintedEnd] &&
                                       long.TryParse(hintedFirst, out var hf) && long.TryParse(hintedEnd, out var he) ? (hf, he) : (0L, 0L);
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var index = files.FindLastIndex(file => file.First <= position + 1);
                if (index < 0)
                {
                    result.Behind.Add(computer); // its batches up to its first file here are gone: let go once a copy had them
                    break;
                }
                var (first, path) = files[index];
                var from = first == hintFirst && hintEnd > 0 ? hintEnd : 0;
                var gap = false;
                ChangeLogRead read;
                try
                {
                    read = ChangeLogReader.Read(path, from, position, batch =>
                    {
                        if (batch.Number != position + 1) { gap = true; return false; }
                        if (computer == me && batch.Number > ownLast) return false;
                        Apply(batch.Lines, computer, batch.Number, $"{first}:{batch.End}", result);
                        (position, hintFirst, hintEnd) = (batch.Number, first, batch.End);
                        result.BatchesRead++;
                        BatchTakenIn?.Invoke(result.BatchesRead);
                        return true;
                    });
                }
                catch (IOException e)
                {
                    Log.Info($"Sync: {path} can't be read now ({e.Message}); next time");
                    break;
                }
                if (read.NewerFormat) { result.NewerFormat.Add(computer); break; }
                if (read.Computer is { } says && says != computer)
                {
                    Log.Error($"Sync: {path} says it's {says}'s; left alone");
                    break;
                }
                if (gap && from > 0)
                {
                    (hintFirst, hintEnd) = (0, 0); // where it last ended isn't where the next batch starts: from the file's start
                    continue;
                }
                if (gap || read.Problem is not null)
                {
                    Log.Error($"Sync: {path} {(gap ? $"doesn't go on from batch {position}" : read.Problem)}; reading {computer}'s changes waits");
                    break;
                }
                if (computer == me && position >= ownLast) break;
                // On to its next file once this one's batches are all here and taken in (else the rest is on its way).
                if (index + 1 < files.Count && files[index + 1].First == position + 1) continue;
                break;
            }
        }
    }

    /// <summary>What's noted here and not written out yet, for one row: it counts as happening at its time, here.</summary>
    private sealed class PendingRow
    {
        public Stamp? Born, Died;
        public Dictionary<string, Stamp> Cells = new(StringComparer.Ordinal);

        public Stamp? Cell(string column) => Stamp.Max(Cells.TryGetValue(column, out var s) ? s : null, Born);
    }

    private static Dictionary<(string, string), PendingRow> LoadPending(SqliteConnection db, SqliteTransaction tx, string me)
    {
        var pending = new Dictionary<(string, string), PendingRow>();
        foreach (var e in db.Query<LogEntry>("SELECT Seq, Tbl, Pk, Cols, Clock FROM _SyncLog", transaction: tx))
        {
            if (!pending.TryGetValue((e.Tbl, e.Pk), out var row)) pending[(e.Tbl, e.Pk)] = row = new PendingRow();
            var stamp = new Stamp(e.Clock, me);
            if (e.Cols is null) row.Died = Stamp.Max(row.Died, stamp);
            else if (e.Cols == "*") row.Born = Stamp.Max(row.Born, stamp);
            else foreach (var column in e.Cols.Split(',')) row.Cells[column] = Stamp.Max(row.Cells.GetValueOrDefault(column), stamp) ?? stamp;
        }
        return pending;
    }

    /// <summary>
    /// Merges one batch's lines (<see cref="BatchSize"/> per transaction; the last one records that the batch was taken
    /// in, and <paramref name="at"/>, where in which file it ended, so one cut short by a crash is simply taken in again).
    /// Quietly (not noted as changes made here), with foreign keys off: rows come in the order they were changed, so a
    /// photo can come before its folder.
    /// </summary>
    private void Apply(List<ChangeLine> lines, string computer, long number, string at, SyncResult result)
    {
        var chunks = lines.Chunk(BatchSize).ToList();
        if (chunks.Count == 0) chunks.Add([]);
        for (var i = 0; i < chunks.Count; i++)
        {
            using var db = database.Open();
            db.Execute("PRAGMA foreign_keys=OFF");
            try
            {
                using var tx = db.BeginTransaction();
                db.Execute("INSERT INTO _SyncQuiet (X) VALUES (1)", transaction: tx);
                var me = ComputerId(db, tx);
                var merge = new Merge(this, db, tx, SyncSchema.Read(db, tx).ToDictionary(t => t.Name, StringComparer.Ordinal),
                    BaseStamp(db, tx), LoadPending(db, tx, me), computer, result);
                var seen = Meta<long?>(db, tx, "Seen") ?? 0;
                foreach (var line in chunks[i])
                {
                    merge.Line(line);
                    seen = Math.Max(seen, Math.Max(line.At, line.Times?.Values.DefaultIfEmpty().Max() ?? 0));
                }
                SetMeta(db, tx, "Seen", seen);
                if (i == chunks.Count - 1)
                {
                    SetMeta(db, tx, $"Read:{computer}", number);
                    SetMeta(db, tx, $"At:{computer}", at);
                }
                db.Execute("DELETE FROM _SyncQuiet", transaction: tx);
                merge.Touched.Refresh(db, tx, result);
                tx.Commit();
            }
            finally { db.Execute("PRAGMA foreign_keys=ON"); }
        }
    }

    /// <summary>Merging lines from one computer into this database, within one transaction.</summary>
    private sealed class Merge(SyncReplica replica, SqliteConnection db, SqliteTransaction tx, Dictionary<string, SyncTable> tables,
        Stamp @base, Dictionary<(string, string), PendingRow> pending, string computer, SyncResult result)
    {
        public Touched Touched { get; } = new();
        private readonly ForeignKeys _keys = new(db, tx);

        public void Line(ChangeLine line)
        {
            if (!tables.TryGetValue(line.Table, out var table)) return; // a table this version doesn't share or know
            var key = line.Key;
            var incoming = new Stamp(line.At, computer);
            var stamps = LoadStamps(db, tx, table.Name, key);
            var exists = RowExists(db, tx, table, key);
            var born = stamps.Born ?? (exists ? @base : null);
            var mine = pending.GetValueOrDefault((table.Name, key));
            var bornNow = Stamp.Max(born, mine?.Born);
            var diedNow = Stamp.Max(stamps.Died, mine?.Died);
            // When a field last changed here: recorded, or noted and not written out yet.
            Stamp CellNow(string column) => Stamp.Max(born is { } b ? stamps.Cell(column, b) : stamps.Cells.GetValueOrDefault(column), mine?.Cell(column)) ?? default;

            switch (line.Kind)
            {
                case ChangeKind.Deleted:
                {
                    var alive = bornNow is { } bn && bn > (Stamp.Max(diedNow, incoming) ?? incoming);
                    if (exists && !alive)
                    {
                        Touched.Note(table, key, exists: false);
                        if (table.Name == "Media" && KeyValues(key) is [long id]) RemovedElsewhere.Note(db, tx, id); // its file may linger here
                        replica.DeleteWithDependents(db, tx, _keys, table, key, Touched);
                    }
                    Record(db, tx, new StampUpdate(table.Name, key, Died: incoming));
                    result.Read++;
                    return;
                }
                case ChangeKind.New:
                case ChangeKind.Set:
                {
                    var made = line.Kind == ChangeKind.New ? incoming : line.Born!.Value;
                    var won = new Dictionary<string, object?>(StringComparer.Ordinal);
                    var cells = new Dictionary<string, Stamp>(StringComparer.Ordinal);
                    foreach (var (column, value) in line.Values)
                    {
                        if (!table.Columns.Contains(column) || table.Key.Contains(column)) continue;
                        var stamp = line.Times is { } times && times.TryGetValue(column, out var t) ? new Stamp(t, computer) : incoming;
                        if (stamp > CellNow(column)) { won[column] = value; cells[column] = stamp; }
                    }
                    var alive = (Stamp.Max(bornNow, made) ?? made) > (diedNow ?? new Stamp(long.MinValue, ""));
                    var ok = true;
                    if (alive && !exists)
                    {
                        var all = new Dictionary<string, object?>(line.Values, StringComparer.Ordinal);
                        if (line.Rest is { } rest) foreach (var (c, v) in rest) all.TryAdd(c, v);
                        ok = replica.InsertRow(db, tx, _keys, table, key, all, made, Touched);
                    }
                    else if (alive && won.Count > 0)
                        replica.UpdateRow(db, tx, table, key, won);
                    if (!ok) { result.Skipped++; return; }

                    var bornAfter = Stamp.Max(born, made)!.Value;
                    Record(db, tx, new StampUpdate(table.Name, key,
                        Born: born is not { } old || made > old ? made : null,
                        Cells: cells.Where(c => c.Value > bornAfter).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal)));
                    if (alive) Touched.Note(table, key, exists: true);
                    result.Read++;
                    return;
                }
            }
        }
    }

    private static bool RowExists(SqliteConnection db, SqliteTransaction tx, SyncTable table, string key)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"SELECT 1 FROM \"{table.Name}\" WHERE {KeyWhere(table)}";
        AddKey(command, table, key);
        return command.ExecuteScalar() is not null;
    }

    private void UpdateRow(SqliteConnection db, SqliteTransaction tx, SyncTable table, string key, Dictionary<string, object?> values)
    {
        using var command = db.CreateCommand();
        command.Transaction = tx;
        var columns = values.Keys.ToList();
        command.CommandText = $"UPDATE \"{table.Name}\" SET {string.Join(", ", columns.Select((c, i) => $"\"{c}\" = $v{i}"))} WHERE {KeyWhere(table)}";
        for (var i = 0; i < columns.Count; i++) command.Parameters.AddWithValue($"$v{i}", Incoming(table, columns[i], values[columns[i]]));
        AddKey(command, table, key);
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Makes a row that came from another computer. Not when what it belongs to was removed (a tag added to a photo while
    /// another computer removed the photo). If another row here has a value only one may have (a path), the one made
    /// first is kept, on every computer alike: false if that's the one here.
    /// </summary>
    private bool InsertRow(SqliteConnection db, SqliteTransaction tx, ForeignKeys keys, SyncTable table, string key,
        Dictionary<string, object?> values, Stamp made, Touched touched)
    {
        var columns = values.Keys.Where(c => table.Columns.Contains(c) && !table.Key.Contains(c)).ToList();
        var keyValues = KeyValues(key);
        if (keys.ParentRemoved(table.Name, table.Key, keyValues, columns, values)) return true; // gone with it

        using var command = db.CreateCommand();
        command.Transaction = tx;
        var all = table.Key.Concat(columns).Concat(table.Local).ToList();
        command.CommandText = $"INSERT INTO \"{table.Name}\" ({string.Join(", ", all.Select(c => $"\"{c}\""))}) VALUES ({string.Join(", ", all.Select((_, i) => $"$v{i}"))})";
        for (var i = 0; i < table.Key.Length; i++) command.Parameters.AddWithValue($"$v{i}", keyValues[i] ?? DBNull.Value);
        for (var i = 0; i < columns.Count; i++) command.Parameters.AddWithValue($"$v{table.Key.Length + i}", Incoming(table, columns[i], values[columns[i]]));
        for (var i = 0; i < table.Local.Length; i++)
            command.Parameters.AddWithValue($"$v{table.Key.Length + columns.Count + i}", LocalValue(table, table.Local[i], values) ?? DBNull.Value);
        while (true)
        {
            try
            {
                command.ExecuteNonQuery();
                return true;
            }
            catch (SqliteException e) when (e.SqliteErrorCode == 19)
            {
                var clashing = Clashing(db, tx, table, columns, values);
                if (clashing.Count == 0) { Log.Error($"Sync: couldn't take in {table.Name} {key}", e); return false; }
                var @base = BaseStamp(db, tx);
                foreach (var other in clashing)
                {
                    var stamps = LoadStamps(db, tx, table.Name, other);
                    if ((stamps.Born ?? @base) < made) return false; // the one here was made first: it stays
                    Log.Info($"Sync: {table.Name} {other} gave way to {key}, made earlier with the same value");
                    touched.Note(table, other, exists: false);
                    DeleteWithDependents(db, tx, keys, table, other, touched);
                }
            }
        }
    }

    /// <summary>A column this computer keeps for itself, for a row arriving: whether the file is on this computer's disk.</summary>
    private object? LocalValue(SyncTable table, string column, Dictionary<string, object?> values)
    {
        if (table.Name == "Media" && column == "OnlineOnly")
        {
            var path = values.GetValueOrDefault("Path") is string p ? Paths.ToLocal(p) : null;
            return path is not null && File.Exists(path) && !CloudFiles.IsOnlineOnly(path) ? 0L : 1L;
        }
        return null;
    }

    private object Incoming(SyncTable table, string column, object? value) =>
        value is string s && table.PathColumns.Contains(column) ? Paths.ToLocal(s) : value ?? DBNull.Value;

    /// <summary>The keys of rows here holding one of the unique values (other than the key) this row has.</summary>
    private List<string> Clashing(SqliteConnection db, SqliteTransaction tx, SyncTable table, List<string> columns, Dictionary<string, object?> values)
    {
        var keys = new List<string>();
        foreach (var index in db.Query<string>("SELECT name FROM pragma_index_list(@Name) WHERE \"unique\" = 1 AND origin <> 'pk'", new { table.Name }, tx).AsList())
        {
            var indexColumns = db.Query<string>("SELECT name FROM pragma_index_info(@index) ORDER BY seqno", new { index }, tx).AsList();
            if (indexColumns.Any(c => !columns.Contains(c))) continue;
            using var command = db.CreateCommand();
            command.Transaction = tx;
            command.CommandText = $"SELECT {SyncSchema.KeySql(table, $"\"{table.Name}\"")} FROM \"{table.Name}\" WHERE {string.Join(" AND ", indexColumns.Select((c, i) => $"\"{c}\" = $u{i}"))}";
            for (var i = 0; i < indexColumns.Count; i++) command.Parameters.AddWithValue($"$u{i}", Incoming(table, indexColumns[i], values[indexColumns[i]]));
            using var reader = command.ExecuteReader();
            while (reader.Read()) keys.Add(reader.GetString(0));
        }
        return keys.Distinct().ToList();
    }

    /// <summary>
    /// Removes a row and, as the database would with foreign keys on, what hangs off it (its tags, faces, places…),
    /// quietly: every computer does the same.
    /// </summary>
    private void DeleteWithDependents(SqliteConnection db, SqliteTransaction tx, ForeignKeys keys, SyncTable table, string key, Touched touched)
    {
        keys.DeleteCascading(table.Name, table.Key, KeyValues(key), touched);
    }

    // ---------- Small helpers ----------

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private static T? Meta<T>(SqliteConnection db, SqliteTransaction? tx, string key) =>
        db.ExecuteScalar<T?>("SELECT Value FROM _SyncMeta WHERE Key = @key", new { key }, tx);

    private static void SetMeta(SqliteConnection db, SqliteTransaction tx, string key, object value, bool onlyIfMissing = false) =>
        db.Execute(onlyIfMissing
            ? "INSERT OR IGNORE INTO _SyncMeta (Key, Value) VALUES (@key, @value)"
            : "INSERT INTO _SyncMeta (Key, Value) VALUES (@key, @value) ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value",
            new { key, value }, tx);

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

    /// <summary>What merged rows touched, so the full-text index and what's kept in memory can follow.</summary>
    internal sealed class Touched
    {
        private readonly HashSet<long> _media = [], _gone = [], _embeddings = [], _thumbnails = [], _people = [];
        private readonly Dictionary<string, HashSet<long>> _owners = new(StringComparer.Ordinal); // Tags, People… → their ids
        private readonly HashSet<string> _tables = new(StringComparer.Ordinal);

        /// <summary>Tables whose rows are about one item, keyed by it first.</summary>
        internal static readonly HashSet<string> ByMedia = new(StringComparer.Ordinal)
            { "MediaTags", "MediaFaces", "MediaPlaces", "Transcripts", "PhotoText", "Embeddings", "Edits", "ThumbPacks" };

        /// <summary>Tables whose names or places show in items' search text, and how to find those items.</summary>
        private static readonly Dictionary<string, string> Owners = new(StringComparer.Ordinal)
        {
            ["Tags"] = "SELECT MediaId FROM MediaTags WHERE TagId IN @ids",
            ["People"] = "SELECT MediaId FROM MediaFaces WHERE PersonId IN @ids",
            ["Places"] = "SELECT MediaId FROM MediaPlaces WHERE PlaceId IN @ids",
            ["Pois"] = "SELECT Id FROM Media WHERE PoiId IN @ids",
            ["Folders"] = "SELECT Id FROM Media WHERE FolderId IN @ids",
        };

        public void Note(SyncTable table, string key, bool exists) => Note(table.Name, KeyValues(key), exists);

        public void Note(string table, object?[] key, bool exists)
        {
            _tables.Add(table);
            if (table is "MediaFaces" or "FaceRejections" && key is [_, long person]) _people.Add(person);
            if (key.Length == 0 || key[0] is not long id) return;
            if (table is "People" or "FacePacks") _people.Add(id);
            if (table == "Media")
            {
                (exists ? _media : _gone).Add(id);
                if (exists) _gone.Remove(id); else _media.Remove(id);
            }
            else if (ByMedia.Contains(table))
            {
                _media.Add(id);
                if (table == "Embeddings") _embeddings.Add(id);
                if (table is "Edits" or "ThumbPacks") _thumbnails.Add(id);
            }
            else if (Owners.ContainsKey(table))
            {
                if (!_owners.TryGetValue(table, out var ids)) _owners[table] = ids = [];
                ids.Add(id);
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
            // Only items still here (one removed with what it belonged to has no row left to index).
            var present = new List<long>();
            foreach (var chunk in _media.Chunk(500)) present.AddRange(db.Query<long>("SELECT Id FROM Media WHERE Id IN @chunk", new { chunk }, tx));
            SearchIndex.Rebuild(db, tx, present);

            result.Media.UnionWith(present);
            result.Media.ExceptWith(_gone);
            result.Removed.UnionWith(_gone);
            result.Embeddings.UnionWith(_embeddings);
            result.Thumbnails.UnionWith(_thumbnails.Except(_gone));
            result.People.UnionWith(_people);
            result.Tables.UnionWith(_tables);
        }
    }
}
