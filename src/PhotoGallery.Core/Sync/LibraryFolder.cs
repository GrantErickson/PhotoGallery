using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// The shared library's folder in OneDrive and what's where in it. Every file has one writer and is never edited once
/// written (only <c>computer.json</c> is rewritten, by its one writer), so OneDrive never has two versions of a file to
/// reconcile:
/// <code>
/// README.md                      what's here, for people and AI
/// computers\&lt;id&gt;\
///   computer.json                its name, when it last wrote, how far it has read the others
///   changes\000000042.jsonl      its changes, one per line
///   thumbs\000117.pack           thumbnails it made
/// copies\
///   2026-12-27-030000.000-&lt;id&gt;.json  a full copy: its pieces, and the change files it includes
///   Media-&lt;hash&gt;.jsonl.gz        pieces, named by their content, shared between copies
/// </code>
/// </summary>
public sealed class LibraryFolder(string root)
{
    /// <summary>The newest format this version writes and reads. A computer that finds a newer one stops reading it.</summary>
    public const int Format = 1;

    public string Root { get; } = root;
    public string Computers => Path.Combine(Root, "computers");
    public string Copies => Path.Combine(Root, "copies");
    public string Readme => Path.Combine(Root, "README.md");

    /// <summary>A shared library is here (not, say, a folder that was moved away from this place).</summary>
    public bool IsHere => Directory.Exists(Computers);

    public string ComputerFolder(string computer) => Path.Combine(Computers, computer);
    public string Changes(string computer) => Path.Combine(ComputerFolder(computer), "changes");
    public string Thumbs(string computer) => Path.Combine(ComputerFolder(computer), "thumbs");
    public string ComputerFile(string computer) => Path.Combine(ComputerFolder(computer), "computer.json");

    /// <summary>The computers that have a folder here.</summary>
    public IEnumerable<string> ComputerIds() =>
        Directory.Exists(Computers) ? Directory.EnumerateDirectories(Computers).Select(Path.GetFileName).OfType<string>() : [];

    /// <summary>A computer's change file with this number, if it's here (plain or compressed).</summary>
    public string? ChangeFile(string computer, long number)
    {
        var plain = Path.Combine(Changes(computer), ChangeFileName(number));
        if (File.Exists(plain)) return plain;
        return File.Exists(plain + ".gz") ? plain + ".gz" : null;
    }

    public static string ChangeFileName(long number) => $"{number:D9}.jsonl";

    /// <summary>The numbers of a computer's change files here, lowest first.</summary>
    public List<long> ChangeFileNumbers(string computer)
    {
        var folder = Changes(computer);
        if (!Directory.Exists(folder)) return [];
        var numbers = new List<long>();
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
            if (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && long.TryParse(name[..^6], out var n)) numbers.Add(n);
        }
        numbers.Sort();
        return numbers;
    }

    public ComputerInfo? ReadComputer(string computer)
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(ComputerFile(computer)), SyncJson.Default.ComputerInfo);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Rewrites this computer's own <c>computer.json</c> (written beside it, then moved over it).</summary>
    public void WriteComputer(ComputerInfo info)
    {
        Directory.CreateDirectory(ComputerFolder(info.Id));
        var path = ComputerFile(info.Id);
        var temp = Path.Combine(ComputerFolder(info.Id), "~computer.json.partial");
        File.WriteAllText(temp, JsonSerializer.Serialize(info, SyncJson.Default.ComputerInfo));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Writes the README if there isn't one (its text only changes with the format).</summary>
    public void EnsureReadme()
    {
        Directory.CreateDirectory(Root);
        if (!File.Exists(Readme)) File.WriteAllText(Readme, ReadmeText);
    }

    /// <summary>Names a reader skips: files being written (renamed into place when complete) and OneDrive's own.</summary>
    public static bool IsPartial(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith('~') || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private const string ReadmeText =
        """
        # Photo Gallery's shared library

        Photo Gallery keeps a copy of this library's database on each computer that uses it. The computers keep each
        other up to date through this folder: each one writes what it changed, and reads what the others changed. The
        photos and videos themselves stay where they are in OneDrive; this folder holds only what Photo Gallery knows
        about them (dates, places, people and faces, ratings, albums, tags, captions, text found in photos, what's said
        in videos, and the data for finding photos by what's in them).

        It holds family data: don't share this folder.

        ## What's here

        - `computers\<computer>\changes\000000042.jsonl` (or `.jsonl.gz`): that computer's changes, in the order it made
          them. Only that computer writes in its folder, and never edits a file once written.
        - `computers\<computer>\computer.json`: its name, when it last wrote, and how far it has read each other
          computer's changes.
        - `computers\<computer>\thumbs\*.pack`: thumbnails it made. Which photo's thumbnail is where is in the
          `ThumbPacks` table.
        - `copies\<time>-<computer>.json`: a full copy of the library at that time, made by the computer in charge: the
          pieces it's made of, and the last change file of each computer it includes. The pieces
          (`copies\<table>-<hash>.jsonl.gz`) are named by their content and shared between copies.

        ## Reading the data

        Every file is JSON, one object per line (gzip-compressed when it ends in `.gz`). Table and column names are the
        database's own; times are UTC; file paths start with `{OneDrive}`, which stands for each computer's OneDrive
        folder. Binary values (the search data) are `{"b64": "..."}`.

        A change file starts with `{"file": 42, "computer": "...", "format": 1, "written": "..."}` and ends with
        `{"end": <number of changes>}`; a file without that last line isn't finished. Each line in between is one row:

        - `{"table": "Media", "key": [123], "at": "<time>", "new": {<every column>}}`: a row made (or made again);
        - `{"table": "Media", "key": [123], "at": "<time>", "set": {<columns that changed>}, "born": "<time> <computer>",
          "rest": {<the other columns>}}`: a row changed; `born` is when and where the row was made;
        - `{"table": "Media", "key": [123], "at": "<time>", "deleted": true}`: a row removed;
        - `"times": {"Column": "<time>"}`, on a change: a column that changed at another time than the line's.

        A piece of a copy has one row per line: `{"key": [...], "values": {...}}`, with `born` and `times`
        (`"<time> <computer>"`) when they differ from the copy's `base`; `Tombstones` pieces list removed rows.

        To get the library as it is now: start from the newest copy, then go through each computer's change files after
        the one the copy lists for it. For each column of each row, the value with the latest time wins (at the same
        time, the computer whose name sorts later); a row exists if it was last made later than it was last removed.
        A time of `1970-01-01T00:00:00.000Z` marks details guessed from a file's name, which anything else replaces.
        """;
}

/// <summary>What a computer says about itself in its <c>computer.json</c>.</summary>
public sealed class ComputerInfo
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int Format { get; init; } = LibraryFolder.Format;
    public string? App { get; init; }
    /// <summary>When it last wrote this file (UTC).</summary>
    public DateTimeOffset Written { get; init; }
    /// <summary>Its last change file.</summary>
    public long LastFile { get; init; }
    /// <summary>The last change file it has taken in from each other computer.</summary>
    public Dictionary<string, long> Read { get; init; } = [];
}

/// <summary>A full copy's list of its pieces.</summary>
public sealed class CopyManifest
{
    public int Format { get; init; } = LibraryFolder.Format;
    public DateTimeOffset Made { get; init; }
    public required string By { get; init; }
    /// <summary>The time rows from before the library was shared were made at (<see cref="Stamp"/> text).</summary>
    public required string Base { get; init; }
    /// <summary>The last change file of each computer the copy includes.</summary>
    public Dictionary<string, long> Includes { get; init; } = [];
    /// <summary>The library's folders (shared paths), so a computer joining indexes the same ones.</summary>
    public List<string> Roots { get; init; } = [];
    public List<CopyPiece> Pieces { get; init; } = [];
}

public sealed record CopyPiece(string Table, string File, long Rows);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ComputerInfo))]
[JsonSerializable(typeof(CopyManifest))]
internal sealed partial class SyncJson : JsonSerializerContext;
