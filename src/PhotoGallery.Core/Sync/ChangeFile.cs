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

/// <summary>A change file read back: who wrote it, its number and format, and its changes.</summary>
internal sealed record ChangeFileContent(string Computer, long Number, int Format, List<ChangeLine> Lines);

/// <summary>
/// Writes one change file: under a name readers skip, renamed into place when complete (and gzip-compressed if it came
/// to more than <see cref="CompressAbove"/> bytes), so no computer ever reads half of one.
/// </summary>
internal sealed class ChangeFileWriter : IDisposable
{
    internal static long CompressAbove { get; set; } = 1 << 20; // settable for tests

    private readonly string _folder, _temp;
    private readonly long _number;
    private readonly FileStream _file;
    private readonly Utf8JsonWriter _json;
    private int _count;
    private bool _done;

    public ChangeFileWriter(string folder, long number, string computer)
    {
        Directory.CreateDirectory(folder);
        _folder = folder;
        _number = number;
        _temp = Path.Combine(folder, $"~{LibraryFolder.ChangeFileName(number)}.partial");
        _file = new FileStream(_temp, FileMode.Create, FileAccess.Write, FileShare.None);
        _json = new Utf8JsonWriter(_file, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        _json.WriteStartObject();
        _json.WriteNumber("file", number);
        _json.WriteString("computer", computer);
        _json.WriteNumber("format", LibraryFolder.Format);
        _json.WriteString("written", Stamp.Time(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        _json.WriteEndObject();
        EndLine();
    }

    public int Count => _count;

    public void Write(ChangeLine line)
    {
        _json.WriteStartObject();
        _json.WriteString("table", line.Table);
        _json.WritePropertyName("key");
        _json.WriteRawValue(line.Key, skipInputValidation: true);
        _json.WriteString("at", Stamp.Time(line.At));
        switch (line.Kind)
        {
            case ChangeKind.Deleted:
                _json.WriteBoolean("deleted", true);
                break;
            case ChangeKind.New:
                WriteValues("new", line.Values);
                WriteTimes(line.Times);
                break;
            case ChangeKind.Set:
                WriteValues("set", line.Values);
                WriteTimes(line.Times);
                _json.WriteString("born", line.Born!.Value.ToString());
                WriteValues("rest", line.Rest ?? []);
                break;
        }
        _json.WriteEndObject();
        EndLine();
        _count++;
    }

    private void WriteValues(string name, Dictionary<string, object?> values)
    {
        _json.WritePropertyName(name);
        SyncValues.Write(_json, values);
    }

    private void WriteTimes(Dictionary<string, long>? times)
    {
        if (times is not { Count: > 0 }) return;
        _json.WriteStartObject("times");
        foreach (var (column, clock) in times) _json.WriteString(column, Stamp.Time(clock));
        _json.WriteEndObject();
    }

    private void EndLine()
    {
        _json.Flush();
        _json.Reset();
        _file.WriteByte((byte)'\n');
    }

    /// <summary>Ends the file and moves it into place; returns its path.</summary>
    public string Complete()
    {
        _json.WriteStartObject();
        _json.WriteNumber("end", _count);
        _json.WriteEndObject();
        EndLine();
        _json.Dispose();
        var length = _file.Length;
        _file.Dispose();
        _done = true;

        var final = Path.Combine(_folder, LibraryFolder.ChangeFileName(_number));
        if (length > CompressAbove)
        {
            var zipped = _temp + ".gz";
            using (var source = File.OpenRead(_temp))
            using (var target = File.Create(zipped))
            using (var gzip = new GZipStream(target, CompressionLevel.Optimal))
                source.CopyTo(gzip);
            File.Delete(_temp);
            File.Move(zipped, final + ".gz");
            return final + ".gz";
        }
        File.Move(_temp, final);
        return final;
    }

    public void Dispose()
    {
        if (_done) return;
        _json.Dispose();
        _file.Dispose();
        try { File.Delete(_temp); } catch (IOException) { }
    }
}

internal static class ChangeFileReader
{
    /// <summary>
    /// Reads a change file; null if it isn't complete yet (OneDrive still bringing it, or a bad copy): it's tried again
    /// later. A newer format than this version knows comes back with no lines.
    /// </summary>
    public static ChangeFileContent? Read(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using Stream stream = path.EndsWith(".gz", StringComparison.OrdinalIgnoreCase) ? new GZipStream(file, CompressionMode.Decompress) : file;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var first = reader.ReadLine();
            if (first is null) return null;
            string computer;
            long number;
            int format;
            using (var header = JsonDocument.Parse(first))
            {
                computer = header.RootElement.GetProperty("computer").GetString()!;
                number = header.RootElement.GetProperty("file").GetInt64();
                format = header.RootElement.GetProperty("format").GetInt32();
            }
            if (format > LibraryFolder.Format) return new ChangeFileContent(computer, number, format, []);

            var lines = new List<ChangeLine>();
            while (reader.ReadLine() is { } text)
            {
                if (text.Length == 0) continue;
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.TryGetProperty("end", out var end))
                    return end.GetInt32() == lines.Count ? new ChangeFileContent(computer, number, format, lines) : null;
                lines.Add(ParseLine(root));
            }
            return null; // no end line: not all of it is here yet
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidDataException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static ChangeLine ParseLine(JsonElement root)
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
