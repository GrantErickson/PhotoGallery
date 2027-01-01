using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhotoGallery.Core;

/// <summary>
/// Where the app keeps its database, caches and settings (%LocalAppData%\PhotoGallery). <c>--data &lt;folder&gt;</c> on the
/// command line, or PHOTOGALLERY_DATA, names another folder, so a test copy (or several, as separate computers on one PC)
/// keeps its own database and settings.
/// </summary>
public sealed class AppPaths(string root)
{
    /// <summary>The other data folder this copy was started with (full path), or null for the usual one.</summary>
    /// <remarks>Before <see cref="Default"/>, which is made from it.</remarks>
    public static string? DataOverride { get; } = FromCommandLine() ??
        (Environment.GetEnvironmentVariable("PHOTOGALLERY_DATA") is { Length: > 0 } data ? Path.GetFullPath(data) : null);

    public static AppPaths Default { get; } = new(DataOverride ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhotoGallery"));

    /// <summary>The arguments that start a copy of the app with this one's data folder (for a restart).</summary>
    public static string RestartArguments => DataOverride is { } data ? $"--data \"{data}\"" : "";

    private static string? FromCommandLine()
    {
        var args = Environment.GetCommandLineArgs();
        for (var i = 1; i < args.Length - 1; i++)
            if (args[i] == "--data" && args[i + 1].Trim() is { Length: > 0 } folder)
                return Path.GetFullPath(folder);
        return null;
    }

    public string Root { get; } = root;
    public string Database => Path.Combine(Root, "gallery.db");
    public string Thumbnails => Path.Combine(Root, "thumbs");
    public string MotionCache => Path.Combine(Root, "motion");
    public string TokenCache => Path.Combine(Root, "auth");
    /// <summary>Speech models (downloaded on first use; ~1.6 GB).</summary>
    public string Models => Path.Combine(Root, "models");
    /// <summary>Videos being compressed (one at a time) before they're checked and put in the original's place.</summary>
    public string Compression => Path.Combine(Root, "compress");
    public string Settings => Path.Combine(Root, "settings.json");
    /// <summary>Face pictures of people (made from their photos when shown).</summary>
    public string Faces => Path.Combine(Root, "faces");

    public void EnsureCreated()
    {
        foreach (var dir in new[] { Root, Thumbnails, MotionCache, TokenCache }) Directory.CreateDirectory(dir);
    }
}

public sealed class AppSettings
{
    /// <summary>Azure app registration (personal Microsoft accounts, public client, Files.Read).</summary>
    public const string DefaultClientId = "5f0b2132-a2b1-45ef-9f3c-2ffc26fe24b5";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public List<string> LibraryRoots { get; set; } = [];
    /// <summary>Local OneDrive sync root; library paths under it map to OneDrive paths for Graph.</summary>
    public string? OneDriveRoot { get; set; }
    public string ClientId { get; set; } = DefaultClientId;
    public bool IncludeScreenshots { get; set; }
    /// <summary>Who's this? goes through people by: 0 all their photos, 1 those of the last year, 2 of the last three months.</summary>
    public int ReviewOrder { get; set; }
    /// <summary>The OneDrive web session (for Live Photo videos) has been connected. The token itself is never stored.</summary>
    public bool OneDriveWebConnected { get; set; }
    /// <summary>Publish to OneDrive: captions made from video transcripts, on the videos there.</summary>
    public bool PublishCaptions { get; set; }
    /// <summary>Publish to OneDrive: tags added here, on the photos there.</summary>
    public bool PublishTags { get; set; }
    /// <summary>Publish to OneDrive: albums made here, as OneDrive albums.</summary>
    public bool PublishAlbums { get; set; }
    /// <summary>Publish to OneDrive: photos with at least this many stars become OneDrive favorites; 0 = none.</summary>
    public int PublishFavoritesMinStars { get; set; }
    /// <summary>Transcribe every video in the background (the one being watched is always done on request).</summary>
    public bool TranscribeInBackground { get; set; } = true;
    /// <summary>Read the text in every photo (OCR) in the background (the one being viewed is always read).</summary>
    public bool ReadPhotoTextInBackground { get; set; } = true;
    /// <summary>Look up park, school, restaurant… names from OpenStreetMap (sends the rough areas where photos were taken).</summary>
    public bool NamePlacesFromOsm { get; set; }
    /// <summary>Give photos without a location an approximate one, from photos taken around the same time (kept in the database only).</summary>
    public bool EstimateLocations { get; set; } = true;
    /// <summary>"Dark" (the default), "Light", or "System" (follow Windows).</summary>
    public string Theme { get; set; } = "Dark";
    /// <summary>The last searches, most recent first (offered in the search box).</summary>
    public List<string> RecentSearches { get; set; } = [];
    /// <summary>Ask before deleting photos (they go to the Recycle Bin either way).</summary>
    public bool ConfirmDelete { get; set; } = true;
    /// <summary>Make CLIP embeddings of the whole library in the background (Similar photos, searching by description).</summary>
    public bool FindSimilarInBackground { get; set; } = true;
    /// <summary>FFmpeg's folder (or ffmpeg.exe), for compressing videos; null finds it on PATH or where winget put it.</summary>
    public string? FfmpegPath { get; set; }
    /// <summary>
    /// Where this computer last had the shared library's folder (in the library's photo folder, as "Photo Gallery
    /// Database"; before that, a folder of its own, which the computer in charge moves in with the photos).
    /// </summary>
    public string? SharedLibraryFolder { get; set; }
    /// <summary>A shared library found in the photo folders that this computer was asked to join and didn't (not asked again).</summary>
    public string? JoinDeclined { get; set; }
    /// <summary>Remote access (host): other computers on the network may open this library, with the passphrase.</summary>
    public bool RemoteEnabled { get; set; }
    public int RemotePort { get; set; } = 47813;
    /// <summary>Other computers may edit, delete (to this PC's Recycle Bin), tag, and manage albums and people, not only look and rate.</summary>
    public bool RemoteAllowChanges { get; set; }
    /// <summary>The passphrase as a salted PBKDF2 key (see PhotoGallery.Remote.RemoteSecret); never the passphrase itself.</summary>
    public string? RemotePassphraseSalt { get; set; }
    public int RemotePassphraseIterations { get; set; }
    public string? RemotePassphraseKey { get; set; }
    /// <summary>Remote access (client): the other computer last connected to, as typed ("GRANT-PC" or "192.168.1.20:47813").</summary>
    public string? RemoteComputer { get; set; }
    /// <summary>Open the other computer's photos when the app starts (for a computer that only looks at another's library).</summary>
    public bool RemoteOpenAtStart { get; set; }
    /// <summary>The certificate fingerprint accepted for each other computer ("host:port"), checked on every connection.</summary>
    public Dictionary<string, string> RemotePins { get; set; } = [];
    /// <summary>Grid tile edge in DIPs.</summary>
    public double TileSize { get; set; } = 220;
    /// <summary>Bumped when a default changes, so saved settings can move to it once.</summary>
    public int Version { get; set; }

    /// <summary>The settings as this copy last read or wrote them (see <see cref="Save"/>).</summary>
    private JsonObject? _saved;

    public static AppSettings Load(AppPaths paths)
    {
        AppSettings? settings = null;
        try
        {
            if (File.Exists(paths.Settings))
                settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(paths.Settings));
        }
        catch (JsonException)
        {
        }
        settings ??= new AppSettings { Version = 2 };
        settings._saved = JsonSerializer.SerializeToNode(settings)!.AsObject(); // before the fixes below, so they get saved
        if (settings.Version < 2)
        {
            if (settings.TileSize <= 180) settings.TileSize = 220; // tiles got bigger by default
            settings.Version = 2;
        }
        var oneDrive = Environment.GetEnvironmentVariable("OneDriveConsumer") ?? Environment.GetEnvironmentVariable("OneDrive");
        settings.OneDriveRoot ??= oneDrive;
        if (settings.LibraryRoots.Count == 0 && oneDrive is not null)
        {
            var pictures = Path.Combine(oneDrive, "Pictures");
            if (Directory.Exists(pictures)) settings.LibraryRoots.Add(pictures);
        }
        return settings;
    }

    /// <summary>
    /// Writes the settings, but only what this copy changed since it read them over what's in the file now: two copies of
    /// the app open on the same data (the installed one and one being worked on) don't undo each other's changes, and a
    /// newer copy's settings this one doesn't know are kept.
    /// </summary>
    public void Save(AppPaths paths)
    {
        var mine = JsonSerializer.SerializeToNode(this)!.AsObject();
        var merged = (JsonObject)mine.DeepClone();
        if (_saved is not null && ReadFile(paths.Settings) is { } onDisk)
        {
            merged = onDisk;
            foreach (var (name, value) in mine)
                if (!JsonNode.DeepEquals(value, _saved[name])) merged[name] = value?.DeepClone();
        }
        File.WriteAllText(paths.Settings, merged.ToJsonString(JsonOptions));
        _saved = mine;
    }

    private static JsonObject? ReadFile(string path)
    {
        try
        {
            return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>"D:\OneDrive\Pictures\a.jpg" → "Pictures/a.jpg", or null if the file is not under the OneDrive root.</summary>
    public string? ToOneDrivePath(string localPath)
    {
        if (string.IsNullOrEmpty(OneDriveRoot)) return null;
        var root = Path.TrimEndingDirectorySeparator(OneDriveRoot) + Path.DirectorySeparatorChar;
        return localPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
            ? localPath[root.Length..].Replace(Path.DirectorySeparatorChar, '/')
            : null;
    }
}
