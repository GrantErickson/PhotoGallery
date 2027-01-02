using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// The shared library's folder and what's where in it. It's <see cref="FolderName"/> in the library's photo folder (so
/// a computer with the photos has the library too), and every file in it has one writer, so OneDrive never has two
/// versions of a file to reconcile:
/// <code>
/// library.json                   which library this is, and the format
/// README.md                      what's here, for people and AI
/// computers\&lt;id&gt;\
///   computer.json                its name, when it last wrote, how far it has read the others
///   changes-000000042.jsonl      its changes from batch 42 on, added to at the end as it makes more
///   thumbs\000117.pack           thumbnails it made
///   faces\000001.pack            pictures of people it made
/// copies\
///   2026-12-27-030000.000-&lt;id&gt;.json  a full copy: its pieces, and the batches of changes it includes
///   Media-&lt;hash&gt;.jsonl.gz        pieces, named by their content, shared between copies
/// </code>
/// </summary>
public sealed class LibraryFolder(string root)
{
    /// <summary>The newest format this version writes and reads. A computer that finds a newer one stops reading it.</summary>
    public const int Format = 2;

    /// <summary>The folder's name, in the library's photo folder.</summary>
    public const string FolderName = "Photo Gallery Database";

    public string Root { get; } = root;
    public string Computers => Path.Combine(Root, "computers");
    public string Copies => Path.Combine(Root, "copies");
    public string Readme => Path.Combine(Root, "README.md");
    public string LibraryFile => Path.Combine(Root, "library.json");

    /// <summary>A shared library is here (not, say, a folder that was moved away from this place).</summary>
    public bool IsHere => Directory.Exists(Computers);

    public string ComputerFolder(string computer) => Path.Combine(Computers, computer);
    public string Thumbs(string computer) => Path.Combine(ComputerFolder(computer), "thumbs");
    public string Faces(string computer) => Path.Combine(ComputerFolder(computer), "faces");
    public string ComputerFile(string computer) => Path.Combine(ComputerFolder(computer), "computer.json");

    /// <summary>The first format's folder of change files, one per batch: moved into the change file by its computer.</summary>
    public string OldChanges(string computer) => Path.Combine(ComputerFolder(computer), "changes");

    /// <summary>The computers that have a folder here.</summary>
    public IEnumerable<string> ComputerIds() =>
        Directory.Exists(Computers) ? Directory.EnumerateDirectories(Computers).Select(Path.GetFileName).OfType<string>() : [];

    /// <summary>
    /// The library's folder in one of <paramref name="roots"/> (the library's photo folders), if one has it: the first
    /// that does.
    /// </summary>
    public static LibraryFolder? Find(IEnumerable<string> roots)
    {
        foreach (var root in roots)
        {
            var folder = new LibraryFolder(Path.Combine(root, FolderName));
            if (folder.IsHere || File.Exists(folder.LibraryFile)) return folder;
        }
        return null;
    }

    /// <summary>Whether <paramref name="path"/> is in a library's folder (which isn't photos to index).</summary>
    public static bool IsInside(string path) =>
        path.Contains(Path.DirectorySeparatorChar + FolderName + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(Path.DirectorySeparatorChar + FolderName, StringComparison.OrdinalIgnoreCase);

    // ---------- Change files ----------

    /// <summary>
    /// A computer's change file starting at batch <paramref name="first"/>. A computer starts a new one after a full copy
    /// includes some of the one it's adding to (so the old one can go once everyone has read it), or when it's grown big.
    /// </summary>
    public string ChangeFile(string computer, long first) => Path.Combine(ComputerFolder(computer), $"changes-{first:D9}.jsonl");

    /// <summary>A computer's change files here, by the batch each starts at, lowest first (<c>.jsonl.gz</c>: one moved from the first format).</summary>
    public List<(long First, string Path)> ChangeFiles(string computer)
    {
        var folder = ComputerFolder(computer);
        if (!Directory.Exists(folder)) return [];
        var files = new List<(long, string)>();
        foreach (var path in Directory.EnumerateFiles(folder, "changes-*"))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
            if (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && long.TryParse(name["changes-".Length..^".jsonl".Length], out var first))
                files.Add((first, path));
        }
        files.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return files;
    }

    /// <summary>The numbers of the first format's change files a computer still has here, lowest first.</summary>
    public List<(long Number, string Path)> OldChangeFiles(string computer)
    {
        var folder = OldChanges(computer);
        if (!Directory.Exists(folder)) return [];
        var files = new List<(long, string)>();
        foreach (var path in Directory.EnumerateFiles(folder))
        {
            var name = Path.GetFileName(path);
            if (name.EndsWith(".gz", StringComparison.OrdinalIgnoreCase)) name = name[..^3];
            if (name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && long.TryParse(name[..^6], out var n)) files.Add((n, path));
        }
        files.Sort((a, b) => a.Item1.CompareTo(b.Item1));
        return files;
    }

    // ---------- What each computer says ----------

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

    /// <summary>Which library this is; null if it doesn't say (one shared before the format said it).</summary>
    public LibraryInfo? ReadLibrary()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(LibraryFile), SyncJson.Default.LibraryInfo);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Says which library this is and the format, and writes the README (its text changes only with the format). The
    /// computer that shares the library writes them, and the one in charge when it moves the folder to a new format.
    /// </summary>
    public void WriteLibrary(string library)
    {
        Directory.CreateDirectory(Root);
        var temp = Path.Combine(Root, "~library.json.partial");
        File.WriteAllText(temp, JsonSerializer.Serialize(new LibraryInfo { Library = library, Made = DateTimeOffset.UtcNow }, SyncJson.Default.LibraryInfo));
        File.Move(temp, LibraryFile, overwrite: true);
        if (!File.Exists(Readme) || File.ReadAllText(Readme) != ReadmeText) File.WriteAllText(Readme, ReadmeText);
    }

    /// <summary>Names a reader skips: files being written (renamed into place when complete) and OneDrive's own.</summary>
    public static bool IsPartial(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith('~') || name.EndsWith(".partial", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase);
    }

    private const string ReadmeText =
        """
        # Photo Gallery Database

        Photo Gallery keeps a copy of this library's database on each computer that uses it. The computers keep each
        other up to date through this folder: each one writes what it changed, and reads what the others changed. The
        photos and videos themselves are in the folders around this one; this folder holds only what Photo Gallery knows
        about them (dates, places, people and faces, ratings, albums, tags, captions, text found in photos, what's said
        in videos, the data for finding photos by what's in them, and thumbnails).

        It holds family data: don't share this folder. Photo Gallery doesn't show it among the photos.

        ## What's here

        - `library.json`: which library this is (when and by which computer it was first shared) and the format.
        - `computers\<computer>\changes-000000042.jsonl`: that computer's changes from batch 42 on, in the order it made
          them. It adds each new batch at the end, and starts a new file after a full copy includes the one it was adding
          to. Only that computer writes in its folder. (`.jsonl.gz`: older changes, compressed.)
        - `computers\<computer>\computer.json`: its name, when it last wrote, and how far it has read each other
          computer's changes.
        - `computers\<computer>\thumbs\*.pack`: thumbnails it made. Which photo's thumbnail is where is in the
          `ThumbPacks` table.
        - `computers\<computer>\faces\*.pack`: the pictures of people's faces it made. Whose picture is where is in
          the `FacePacks` table.
        - `copies\<time>-<computer>.json`: a full copy of the library at that time, made by the computer in charge: the
          pieces it's made of, and the last batch of each computer's changes it includes. The pieces
          (`copies\<name>-<hash>.jsonl.gz`) are named by their content and shared between copies.

        ## Reading the data

        Every file is JSON, one object per line (gzip-compressed when it ends in `.gz`). Table and column names are the
        database's own; times are UTC; file paths start with `{OneDrive}`, which stands for each computer's OneDrive
        folder. Binary values (the search data) are `{"b64": "..."}`.

        A change file starts with `{"segment": 42, "computer": "...", "format": 2, "made": "..."}`. Then come batches:
        lines of changes, each batch ending with `{"batch": 42, "changes": <how many>, "written": "...", "writer": "..."}`.
        Lines after the last such line aren't finished yet. Each change is one row:

        - `{"table": "Media", "key": [123], "at": "<time>", "new": {<every column>}}`: a row made (or made again);
        - `{"table": "Media", "key": [123], "at": "<time>", "set": {<columns that changed>}, "born": "<time> <computer>",
          "rest": {<the other columns>}}`: a row changed; `born` is when and where the row was made;
        - `{"table": "Media", "key": [123], "at": "<time>", "deleted": true}`: a row removed;
        - `"times": {"Column": "<time>"}`, on a change: a column that changed at another time than the line's.

        A piece of a copy has one row per line: `{"table": "Media", "key": [...], "values": {...}}`, with `born` and
        `times` (`"<time> <computer>"`) when they differ from the copy's `base`; `Tombstones` pieces list removed rows.

        To get the library as it is now: start from the newest copy, then go through each computer's batches after the
        one the copy lists for it. For each column of each row, the value with the latest time wins (at the same time,
        the computer whose name sorts later); a row exists if it was last made later than it was last removed. A time of
        `1970-01-01T00:00:00.000Z` marks details guessed from a file's name, which anything else replaces.
        """;
}

/// <summary>What <c>library.json</c> says.</summary>
public sealed class LibraryInfo
{
    public int Format { get; init; } = LibraryFolder.Format;
    /// <summary>Which library: when and where it was first shared (its <see cref="Stamp"/> base, as text).</summary>
    public required string Library { get; init; }
    public DateTimeOffset Made { get; init; }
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
    /// <summary>Its last batch of changes.</summary>
    public long LastFile { get; init; }
    /// <summary>The last batch it has taken in from each other computer.</summary>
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
    /// <summary>The last batch of each computer's changes the copy includes.</summary>
    public Dictionary<string, long> Includes { get; init; } = [];
    /// <summary>The library's folders (shared paths), so a computer joining indexes the same ones.</summary>
    public List<string> Roots { get; init; } = [];
    public List<CopyPiece> Pieces { get; init; } = [];
}

/// <summary>A piece of a copy: <see cref="Table"/> names its table, or (format 2) the group of tables its lines say.</summary>
public sealed record CopyPiece(string Table, string File, long Rows);

[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ComputerInfo))]
[JsonSerializable(typeof(CopyManifest))]
[JsonSerializable(typeof(LibraryInfo))]
internal sealed partial class SyncJson : JsonSerializerContext;
