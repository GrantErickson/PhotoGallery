using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace PhotoGallery.Core.Sync;

internal enum ChangeKind { New, Set, Deleted }

/// <summary>
/// One row's change as a change file holds it. <see cref="Values"/>: every column for a new row, the columns that changed
/// for a change. <see cref="Times"/>: columns that changed at another time than <see cref="At"/>. <see cref="Rest"/> and
/// <see cref="Born"/> (changes only): the row's other columns and when it was made, so a computer that doesn't have the
/// row can make it.
/// </summary>
internal sealed record ChangeLine(
    string Table, string Key, long At, ChangeKind Kind,
    Dictionary<string, object?> Values,
    Dictionary<string, long>? Times = null,
    Stamp? Born = null,
    Dictionary<string, object?>? Rest = null);

/// <summary>
/// One batch of a computer's changes as its change file holds it: written together, numbered one after another from 1.
/// <see cref="End"/>: where in the file the batch ends (-1 in a compressed file). <see cref="Writer"/>: which copy of the
/// database wrote it (<see cref="SyncReplica"/>'s writer), so a copy of one computer's disk on another can be told apart.
/// </summary>
internal sealed record ChangeBatch(long Number, List<ChangeLine> Lines, long End, string? Writer);

/// <summary>
/// Appends one batch to a computer's change file (starting the file, with its first line, when <c>create</c>): its
/// changes, one per line, then the line that ends it. A reader takes in only batches that are whole, so one cut short (by
/// a crash, or OneDrive bringing part of the file) is never half taken in. Only the computer that owns a file writes to
/// it, and only ever at its end.
/// </summary>
internal sealed class ChangeLogWriter : IDisposable
{
    private readonly FileStream _file;
    private readonly BufferedStream _out;
    private readonly Utf8JsonWriter _json;
    private int _count;

    public ChangeLogWriter(string path, long first, string computer, bool create)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _file = new FileStream(path, create ? FileMode.Create : FileMode.Open, FileAccess.Write, FileShare.Read | FileShare.Delete);
        _file.Seek(0, SeekOrigin.End);
        _out = new BufferedStream(_file, 1 << 16);
        _json = new Utf8JsonWriter(_out, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        if (!create) return;
        _json.WriteStartObject();
        _json.WriteNumber("segment", first);
        _json.WriteString("computer", computer);
        _json.WriteNumber("format", LibraryFolder.Format);
        _json.WriteString("made", Stamp.Time(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        _json.WriteEndObject();
        EndLine();
    }

    public int Count => _count;

    public void Write(ChangeLine line)
    {
        ChangeLineJson.Write(_json, line);
        EndLine();
        _count++;
    }

    /// <summary>Ends batch <paramref name="number"/> and makes sure it's on the disk; returns the file's length after it.</summary>
    public long Commit(long number, string writer)
    {
        _json.WriteStartObject();
        _json.WriteNumber("batch", number); // first, so a reader tells this line from a change by how it starts
        _json.WriteNumber("changes", _count);
        _json.WriteString("written", Stamp.Time(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        _json.WriteString("writer", writer);
        _json.WriteEndObject();
        EndLine();
        _out.Flush();
        _file.Flush(flushToDisk: true);
        return _file.Length;
    }

    private void EndLine()
    {
        _json.Flush();
        _json.Reset();
        _out.WriteByte((byte)'\n');
    }

    public void Dispose()
    {
        _json.Dispose();
        _out.Dispose();
        _file.Dispose();
    }
}

/// <summary>What reading a change file found, besides the batches it handed on.</summary>
internal sealed class ChangeLogRead
{
    /// <summary>Who the file's first line says wrote it (null if reading didn't start at the beginning).</summary>
    public string? Computer { get; set; }
    /// <summary>Written in a newer format than this version reads: nothing was taken from it.</summary>
    public bool NewerFormat { get; set; }
    /// <summary>The last whole batch in what was read (0 if none), and where it ends (-1 in a compressed file).</summary>
    public long LastBatch { get; set; }
    public long End { get; set; }
    /// <summary>Who wrote that batch.</summary>
    public string? LastWriter { get; set; }
    /// <summary>Something in the file isn't as it should be: reading stopped there.</summary>
    public string? Problem { get; set; }
}

internal static class ChangeLogReader
{
    /// <summary>
    /// Reads a change file's whole batches from <paramref name="from"/> (0: its start; a compressed file is always read
    /// from its start), handing <paramref name="take"/> each numbered after <paramref name="after"/> until it says to stop.
    /// What isn't whole yet (being written, or not all here) is left for next time.
    /// </summary>
    public static ChangeLogRead Read(string path, long from, long after, Func<ChangeBatch, bool>? take = null)
    {
        var read = new ChangeLogRead { End = from };
        var compressed = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (compressed || from > file.Length) from = 0;
        file.Seek(from, SeekOrigin.Begin);
        using Stream stream = compressed ? new GZipStream(file, CompressionMode.Decompress) : file;
        var lines = new LineReader(stream, from);
        read.End = compressed ? -1 : from;
        var batch = new List<byte[]>();
        try
        {
            if (from == 0)
            {
                if (!lines.Next(out var first)) return read; // not even its first line yet
                using var header = JsonDocument.Parse(first);
                var root = header.RootElement;
                if (!root.TryGetProperty("segment", out _)) { read.Problem = "its first line isn't a change file's"; return read; }
                read.Computer = root.GetProperty("computer").GetString();
                if (root.GetProperty("format").GetInt32() > LibraryFolder.Format) { read.NewerFormat = true; return read; }
                if (!compressed) read.End = lines.Offset;
            }
            while (lines.Next(out var line))
            {
                if (line.Length == 0) continue;
                if (!line.Span.StartsWith("{\"batch\":"u8))
                {
                    batch.Add(line.ToArray()); // taken apart only if the batch is wanted
                    continue;
                }
                long number;
                int changes;
                string? writer;
                using (var commit = JsonDocument.Parse(line))
                {
                    number = commit.RootElement.GetProperty("batch").GetInt64();
                    changes = commit.RootElement.GetProperty("changes").GetInt32();
                    writer = commit.RootElement.TryGetProperty("writer", out var w) ? w.GetString() : null;
                }
                if (changes != batch.Count)
                {
                    read.Problem = $"batch {number} has {batch.Count} changes, not the {changes} it says";
                    return read;
                }
                var end = compressed ? -1 : lines.Offset;
                if (number > after && take is not null)
                {
                    var parsed = new List<ChangeLine>(batch.Count);
                    foreach (var text in batch)
                    {
                        using var doc = JsonDocument.Parse(text);
                        parsed.Add(ChangeLineJson.Parse(doc.RootElement));
                    }
                    if (!take(new ChangeBatch(number, parsed, end, writer))) return Done(read, number, end, writer);
                }
                Done(read, number, end, writer);
                batch.Clear();
            }
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            // A compressed file not all here yet ends early; anything else is noted.
            if (!(compressed && e is InvalidDataException)) read.Problem = e.Message;
        }
        return read;
    }

    private static ChangeLogRead Done(ChangeLogRead read, long number, long end, string? writer)
    {
        read.LastBatch = number;
        read.End = end;
        read.LastWriter = writer;
        return read;
    }

    /// <summary>A stream's whole lines (ending in a newline), and where in it the last one returned ended.</summary>
    private sealed class LineReader(Stream stream, long offset)
    {
        private byte[] _buffer = new byte[1 << 16];
        private int _start, _end;
        private bool _ended;

        public long Offset { get; private set; } = offset;

        /// <summary>The next whole line, without its newline (good until the next call); false when there's none.</summary>
        public bool Next(out ReadOnlyMemory<byte> line)
        {
            while (true)
            {
                var newline = Array.IndexOf(_buffer, (byte)'\n', _start, _end - _start);
                if (newline >= 0)
                {
                    line = _buffer.AsMemory(_start, newline - _start);
                    Offset += newline - _start + 1;
                    _start = newline + 1;
                    return true;
                }
                if (_ended) { line = default; return false; }
                if (_start > 0)
                {
                    Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                    _end -= _start;
                    _start = 0;
                }
                if (_end == _buffer.Length) Array.Resize(ref _buffer, _buffer.Length * 2);
                var n = stream.Read(_buffer, _end, _buffer.Length - _end);
                if (n == 0) _ended = true;
                _end += n;
            }
        }
    }
}

/// <summary>A change line in the files' JSON.</summary>
internal static class ChangeLineJson
{
    public static void Write(Utf8JsonWriter json, ChangeLine line)
    {
        json.WriteStartObject();
        json.WriteString("table", line.Table);
        json.WritePropertyName("key");
        json.WriteRawValue(line.Key, skipInputValidation: true);
        json.WriteString("at", Stamp.Time(line.At));
        switch (line.Kind)
        {
            case ChangeKind.Deleted:
                json.WriteBoolean("deleted", true);
                break;
            case ChangeKind.New:
                WriteValues(json, "new", line.Values);
                WriteTimes(json, line.Times);
                break;
            case ChangeKind.Set:
                WriteValues(json, "set", line.Values);
                WriteTimes(json, line.Times);
                json.WriteString("born", line.Born!.Value.ToString());
                WriteValues(json, "rest", line.Rest ?? []);
                break;
        }
        json.WriteEndObject();
    }

    private static void WriteValues(Utf8JsonWriter json, string name, Dictionary<string, object?> values)
    {
        json.WritePropertyName(name);
        SyncValues.Write(json, values);
    }

    private static void WriteTimes(Utf8JsonWriter json, Dictionary<string, long>? times)
    {
        if (times is not { Count: > 0 }) return;
        json.WriteStartObject("times");
        foreach (var (column, clock) in times) json.WriteString(column, Stamp.Time(clock));
        json.WriteEndObject();
    }

    public static ChangeLine Parse(JsonElement root)
    {
        var table = root.GetProperty("table").GetString()!;
        var key = root.GetProperty("key").GetRawText();
        var at = Stamp.ParseTime(root.GetProperty("at").GetString()!);
        if (root.TryGetProperty("deleted", out _)) return new ChangeLine(table, key, at, ChangeKind.Deleted, []);
        var times = root.TryGetProperty("times", out var t) ? t.EnumerateObject().ToDictionary(p => p.Name, p => Stamp.ParseTime(p.Value.GetString()!), StringComparer.Ordinal) : null;
        if (root.TryGetProperty("new", out var values)) return new ChangeLine(table, key, at, ChangeKind.New, SyncValues.Read(values), times);
        return new ChangeLine(table, key, at, ChangeKind.Set, SyncValues.Read(root.GetProperty("set")), times,
            Stamp.Parse(root.GetProperty("born").GetString()!), SyncValues.Read(root.GetProperty("rest")));
    }
}

/// <summary>
/// The first format's change files, one per batch (<c>changes\000000042.jsonl</c>, or <c>.jsonl.gz</c>): read only to
/// move a computer's own into its change file (<see cref="SyncReplica"/>).
/// </summary>
internal static class OldChangeFileReader
{
    /// <summary>A file's number and changes; null if it isn't complete.</summary>
    public static (long Number, List<ChangeLine> Lines)? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(file, CompressionMode.Decompress) : file;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            if (reader.ReadLine() is not { } first) return null;
            long number;
            using (var header = JsonDocument.Parse(first)) number = header.RootElement.GetProperty("file").GetInt64();
            var lines = new List<ChangeLine>();
            while (reader.ReadLine() is { } text)
            {
                if (text.Length == 0) continue;
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.TryGetProperty("end", out var end)) return end.GetInt32() == lines.Count ? (number, lines) : null;
                lines.Add(ChangeLineJson.Parse(doc.RootElement));
            }
            return null;
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>SQLite values in the files' JSON: numbers, strings, null, and binary as <c>{"b64": "..."}</c>.</summary>
internal static class SyncValues
{
    public static void Write(Utf8JsonWriter json, IEnumerable<KeyValuePair<string, object?>> values)
    {
        json.WriteStartObject();
        foreach (var (column, value) in values)
        {
            json.WritePropertyName(column);
            WriteValue(json, value);
        }
        json.WriteEndObject();
    }

    public static void WriteValue(Utf8JsonWriter json, object? value)
    {
        switch (value)
        {
            case null or DBNull: json.WriteNullValue(); break;
            case long l: json.WriteNumberValue(l); break;
            case int i: json.WriteNumberValue(i); break;
            case double d when double.IsFinite(d):
                // Always with a point or exponent, so it reads back as a real number.
                var text = d.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                json.WriteRawValue(text.Contains('.') || text.Contains('E') ? text : text + ".0", skipInputValidation: true);
                break;
            case double: json.WriteNullValue(); break;
            case string s: json.WriteStringValue(s); break;
            case byte[] b:
                json.WriteStartObject();
                json.WriteBase64String("b64", b);
                json.WriteEndObject();
                break;
            default: json.WriteStringValue(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)); break;
        }
    }

    public static Dictionary<string, object?> Read(JsonElement values)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var p in values.EnumerateObject()) result[p.Name] = ReadValue(p.Value);
        return result;
    }

    public static object? ReadValue(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.String => e.GetString(),
        JsonValueKind.Number => IsReal(e.GetRawText()) ? e.GetDouble() : e.GetInt64(),
        JsonValueKind.Object => e.GetProperty("b64").GetBytesFromBase64(),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        _ => throw new FormatException($"Unexpected value {e.GetRawText()}"),
    };

    private static bool IsReal(string number) => number.Contains('.') || number.Contains('e') || number.Contains('E');
}
