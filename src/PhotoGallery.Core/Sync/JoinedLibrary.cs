using System.Text.Json;
using Dapper;
using PhotoGallery.Core.Data;

namespace PhotoGallery.Core.Sync;

/// <summary>
/// Joining a shared library replaces this computer's database with the library's. The new one is made beside the old
/// while the app runs (<see cref="PrepareAsync"/>: the latest full copy, then the change files written since), and takes
/// the old one's place the next time the app starts, before anything opens it (<see cref="ApplyPending"/>). The old one
/// is kept, renamed; what was cached under its ids (thumbnails, face pictures, Live Photo videos) goes, since the
/// library's ids are different.
/// </summary>
public static class JoinedLibrary
{
    /// <summary>What the app takes on when the joined database takes the old one's place.</summary>
    public sealed class Pending
    {
        public string Folder { get; set; } = "";
        public List<string> Roots { get; set; } = [];
    }

    private static string Joined(AppPaths paths) => Path.Combine(paths.Root, "gallery.joined.db");
    private static string Note(AppPaths paths) => Path.Combine(paths.Root, "gallery.joined.json");

    /// <summary>A joined library waits for the app to start again.</summary>
    public static bool IsPending(AppPaths paths) => File.Exists(Joined(paths)) && File.Exists(Note(paths));

    /// <summary>
    /// Makes this computer's copy of the library in <paramref name="folder"/>, to be used from the next start. A
    /// computer being rebuilt (away too long) passes its own id as <paramref name="computer"/>. Returns the library's
    /// folders on this computer. <paramref name="progress"/> hears how far it is, in words.
    /// </summary>
    public static async Task<List<string>> PrepareAsync(AppPaths paths, LibraryFolder folder, SyncPaths syncPaths, string? name = null,
        string? computer = null, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        var manifest = SyncReplica.LatestCopy(folder)
            ?? throw new InvalidDataException("This folder has no full copy of a library yet. If another computer is sharing to it, wait until OneDrive brings it here.");
        var temp = Path.Combine(paths.Root, "gallery.joining.db");
        for (var attempt = 1; ; attempt++)
        {
            DeleteDatabase(temp);
            var target = new GalleryDatabase(temp) { Paths = syncPaths };
            try
            {
                target.Migrate();
                var roots = await Task.Run(() => SyncReplica.Join(manifest, folder, target, name, computer,
                    (read, of) => progress?.Report($"Reading the full copy of the library, {read * 100 / Math.Max(1, of)}% (OneDrive downloads it as it goes)…")), ct);
                var since = ChangeFilesSince(folder, manifest);
                var replica = new SyncReplica(target, folder)
                {
                    FileTakenIn = n => progress?.Report($"Taking in the changes made since the copy: {n:N0} of {since:N0} files…"),
                };
                if (since > 0) progress?.Report($"Taking in the changes made since the copy: 0 of {since:N0} files…");
                await replica.SyncAsync(ct); // what changed since the copy was made
                // A newer copy came meanwhile, and the change files it has may have gone with it (nothing waits for a
                // computer still joining): from that one.
                if (attempt < 3 && SyncReplica.LatestCopy(folder) is { } newer && newer != manifest)
                {
                    computer ??= replica.Id; // the same computer again, not one more in the folder
                    target.CloseConnections();
                    manifest = newer;
                    progress?.Report("A newer full copy of the library came meanwhile: starting again from it…");
                    continue;
                }
                using (var db = target.Open()) db.Execute("PRAGMA wal_checkpoint(TRUNCATE)");
                target.CloseConnections(); // so the file can be moved
                DeleteDatabase(Joined(paths));
                File.Move(temp, Joined(paths));
                File.WriteAllText(Note(paths), JsonSerializer.Serialize(new Pending { Folder = folder.Root, Roots = roots }));
                return roots;
            }
            catch
            {
                target.CloseConnections();
                DeleteDatabase(temp);
                throw;
            }
        }
    }

    /// <summary>How many change files there are to take in on top of the copy <paramref name="manifestPath"/>.</summary>
    private static int ChangeFilesSince(LibraryFolder folder, string manifestPath)
    {
        var includes = SyncReplica.ReadManifest(manifestPath).Includes;
        return folder.ComputerIds().Sum(c => folder.ChangeFileNumbers(c).Count(n => n > includes.GetValueOrDefault(c)));
    }

    /// <summary>Takes back a joined library that hasn't taken the old one's place yet.</summary>
    public static void Cancel(AppPaths paths)
    {
        DeleteDatabase(Joined(paths));
        File.Delete(Note(paths));
    }

    /// <summary>
    /// At start, before the database is opened: puts a joined library in the old one's place (kept as
    /// <c>gallery.before-joining-….db</c>) and clears what was cached under the old ids. Null if nothing was waiting.
    /// </summary>
    public static Pending? ApplyPending(AppPaths paths)
    {
        SweepLeftovers(paths);
        if (!IsPending(paths)) return null;
        var pending = JsonSerializer.Deserialize<Pending>(File.ReadAllText(Note(paths))) ?? new Pending();
        var kept = Path.Combine(paths.Root, $"gallery.before-joining-{DateTime.Now:yyyy-MM-dd-HHmmss}.db");
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(paths.Database + suffix)) File.Move(paths.Database + suffix, kept + suffix);
        File.Move(Joined(paths), paths.Database);
        File.Delete(Note(paths));
        foreach (var cache in new[] { paths.Thumbnails, paths.Faces, paths.MotionCache })
            ClearCache(cache);
        Log.Info($"Joined the library shared in {pending.Folder}; the database from before is kept as {Path.GetFileName(kept)}");
        return pending;
    }

    /// <summary>Caches moved aside by an earlier join that the app closed before deleting.</summary>
    private static void SweepLeftovers(AppPaths paths)
    {
        var leftovers = Directory.Exists(paths.Root) ? Directory.GetDirectories(paths.Root, "*.old-*") : [];
        if (leftovers.Length == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var aside in leftovers)
                try { Directory.Delete(aside, recursive: true); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error($"Couldn't delete {aside}", e); }
        });
    }

    /// <summary>Moves a cache aside at once (so nothing reads an old id's file) and deletes it in the background.</summary>
    private static void ClearCache(string folder)
    {
        if (!Directory.Exists(folder)) return;
        var aside = $"{folder}.old-{Guid.NewGuid():N}";
        try
        {
            Directory.Move(folder, aside);
        }
        catch (IOException e)
        {
            Log.Error($"Couldn't clear {folder} after joining", e);
            return;
        }
        Directory.CreateDirectory(folder);
        _ = Task.Run(() =>
        {
            try { Directory.Delete(aside, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Log.Error($"Couldn't delete {aside}", e); }
        });
    }

    private static void DeleteDatabase(string path)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            File.Delete(path + suffix);
    }
}
