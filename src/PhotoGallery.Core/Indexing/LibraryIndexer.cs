using System.Diagnostics;
using System.IO.Enumeration;
using System.Threading.Channels;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Metadata;

namespace PhotoGallery.Core.Indexing;

public enum IndexPhase
{
    Scanning,
    Reading,
    Finishing,
    Done,
}

public sealed record IndexProgress(IndexPhase Phase, int Found, int ToProcess, int Processed, int Removed, string? Current);

public sealed record IndexResult(int Found, int Added, int Updated, int Removed, int Unchanged, TimeSpan Elapsed);

/// <summary>
/// Incremental indexer: enumerate files → compare size + mtime with the DB → read metadata in parallel
/// for new/changed files → one writer batches upserts → remove missing files → recompute Live Photo pairing.
/// </summary>
public sealed class LibraryIndexer(GalleryDatabase database, MediaRepository media)
{
    private const int BatchSize = 500;

    /// <summary>
    /// Bump when metadata extraction rules change; the files they change are then re-read once (3: clocks' time
    /// zones, every file; 4: a HEIC's size as it's shown, HEICs only).
    /// </summary>
    public const int MetadataVersion = 4;
    private const int RereadsEveryFile = 3;
    private const string MetadataVersionKey = "MetadataVersion";

    /// <summary>
    /// Bump when the rules for files without a date of their own change; those are then re-read once (1: a day alone in
    /// the name, the earlier of the file's created and written times, and never later than before).
    /// </summary>
    public const int UndatedVersion = 1;
    private const string UndatedVersionKey = "UndatedVersion";

    /// <summary>Raised (from the writer thread) with the ids of files whose content changed, so caches can drop them.</summary>
    public event Action<IReadOnlyList<long>>? ItemsChanged;

    /// <summary>
    /// Indexes the files under <paramref name="roots"/>. In a shared library every computer adds what's new and reads the
    /// files on its own disk; one only in OneDrive here is known by its name until a computer that has it reads it (and
    /// is otherwise left alone), and only the computer in charge removes photos whose files are gone: another may simply
    /// not have some folders.
    /// </summary>
    public async Task<IndexResult> RunAsync(IReadOnlyList<string> roots, IProgress<IndexProgress>? progress = null, CancellationToken ct = default)
    {
        var clock = Stopwatch.StartNew();
        bool shared, inCharge;
        using (var db = database.Open())
        {
            shared = Sync.SyncSchema.IsEnabled(db);
            inCharge = Sync.ComputerInCharge.IsThisComputer(db);
        }
        var existing = media.GetIndexState();
        var removedElsewhere = shared ? Sync.RemovedElsewhere.Recent(database) : [];
        // Only older: a copy of the app from before a bump (one installed, another being worked on) leaves it be.
        if (!int.TryParse(media.GetSyncValue(MetadataVersionKey), System.Globalization.CultureInfo.InvariantCulture, out var stored)) stored = 0;
        var rereadAll = stored < RereadsEveryFile;
        var rereadHeics = stored < MetadataVersion;
        var rereadUndated = !(int.TryParse(media.GetSyncValue(UndatedVersionKey), System.Globalization.CultureInfo.InvariantCulture, out stored)
                              && stored >= UndatedVersion);
        var seen = new HashSet<long>();
        var work = new List<(string Path, string Root, FoundFile File, bool IsNew, bool FileChanged)>();
        var nowOnline = new List<long>(); // were on the disk, and only in OneDrive now (space freed up)
        var found = 0;

        var reportClock = Stopwatch.StartNew();
        var reportLock = new Lock();
        void Report(IndexPhase phase, int processed, int removed, string? current, bool force = false)
        {
            if (progress is null) return;
            lock (reportLock)
            {
                if (!force && reportClock.ElapsedMilliseconds < 200) return;
                reportClock.Restart();
            }
            progress.Report(new IndexProgress(phase, found, work.Count, processed, removed, current));
        }

        var scannedRoots = new List<string>();
        foreach (var root in roots.Select(LongPath))
        {
            if (!Directory.Exists(root)) continue; // an unavailable drive must not delete its index
            scannedRoots.Add(Path.TrimEndingDirectorySeparator(root));
            foreach (var file in EnumerateMedia(root))
            {
                ct.ThrowIfCancellationRequested();
                found++;
                if (existing.TryGetValue(file.Path, out var known))
                {
                    seen.Add(known.Id);
                    if (file.OnlineOnly && !known.OnlineOnly) nowOnline.Add(known.Id);
                    // Shared: a computer that has the file reads it; what its name says here would only be weaker.
                    if (shared && file.OnlineOnly) continue;
                    var fileChanged = known.FileSize != file.Size || known.FileModified != file.Modified;
                    // A placeholder that has since been downloaded gets its real metadata read now.
                    var nowLocal = known.OnlineOnly && !file.OnlineOnly;
                    var undated = rereadUndated && (known.DateSource == DateSource.FileModified || known.DateSource.IsEstimate());
                    var reread = rereadAll || rereadHeics && Path.GetExtension(file.Path) is var ext
                        && (ext.Equals(".heic", StringComparison.OrdinalIgnoreCase) || ext.Equals(".heif", StringComparison.OrdinalIgnoreCase));
                    if (!reread && !fileChanged && !nowLocal && !undated) continue;
                    // A video at the same size is the same video, its thumbnail too (MediaRepository.SameFile).
                    var bytesChanged = known.FileSize != file.Size || (known.FileModified != file.Modified && file.Kind != MediaKind.Video);
                    work.Add((file.Path, root, file, false, bytesChanged));
                }
                else
                {
                    // Removed on another computer just now, and OneDrive hasn't removed it here yet: not back.
                    if (Sync.RemovedElsewhere.IsLeftOver(removedElsewhere, file.Path, file.Modified)) continue;
                    work.Add((file.Path, root, file, true, true));
                }
                Report(IndexPhase.Scanning, 0, 0, file.Path);
            }
        }
        Report(IndexPhase.Scanning, 0, 0, null, force: true);

        // Only remove files that lived under a root we actually scanned; in a shared library, only on the computer in
        // charge, and one it never had on its disk only once it has been missing a while (it may be on its way).
        var gone = existing.Where(e => !seen.Contains(e.Value.Id) && scannedRoots.Any(r => IsUnder(e.Key, r))).Select(e => e.Value).ToList();
        var missing = !inCharge ? [] : shared ? Sync.MissingFiles.ToRemove(database, gone) : gone.Select(g => g.Id).ToList();

        var channel = Channel.CreateBounded<(MediaItem Item, string Root, bool IsNew, bool FileChanged)>(new BoundedChannelOptions(BatchSize * 4)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait,
        });
        var processed = 0;
        int added = 0, updated = 0;

        var writer = Task.Run(() =>
        {
            using var db = database.Open();
            var folders = media.GetFolderIds();
            var batch = new List<(MediaItem Item, string Root, bool IsNew, bool FileChanged)>(BatchSize);
            var reader = channel.Reader;
            while (reader.WaitToReadAsync(CancellationToken.None).AsTask().GetAwaiter().GetResult())
            {
                while (batch.Count < BatchSize && reader.TryRead(out var entry)) batch.Add(entry);
                if (batch.Count == 0) continue;
                using (var tx = db.BeginTransaction())
                {
                    foreach (var (item, root, _, _) in batch)
                    {
                        var folder = Path.GetDirectoryName(item.Path)!;
                        void Write()
                        {
                            item.FolderId = media.EnsureFolder(db, tx, folders, folder, root);
                            media.Upsert(db, tx, item, folder);
                        }
                        // Known by its name alone (only in OneDrive here): whatever a computer reads from the file wins.
                        if (shared && item.OnlineOnly) Sync.SyncSchema.Weakly(db, tx, Write); else Write();
                    }
                    tx.Commit();
                }
                // Only files whose bytes changed invalidate caches; a metadata-version re-read does not.
                var changed = batch.Where(b => !b.IsNew && b.FileChanged).Select(b => b.Item.Id).ToList();
                if (changed.Count > 0) ItemsChanged?.Invoke(changed);
                added += batch.Count(b => b.IsNew);
                updated += batch.Count(b => !b.IsNew);
                batch.Clear();
            }
        }, CancellationToken.None);

        try
        {
            await Parallel.ForEachAsync(work, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount },
                async (file, token) =>
                {
                    var item = BuildItem(file.Path, file.File.Size, file.File.Modified, file.File.Kind, file.File.OnlineOnly, createdTicks: file.File.Created);
                    await channel.Writer.WriteAsync((item, file.Root, file.IsNew, file.FileChanged), token);
                    var done = Interlocked.Increment(ref processed);
                    Report(IndexPhase.Reading, done, 0, file.Path);
                });
        }
        finally
        {
            channel.Writer.Complete();
            await writer;
        }

        Report(IndexPhase.Finishing, processed, missing.Count, null, force: true);
        media.MarkOnlineOnly(nowOnline);
        if (missing.Count > 0)
        {
            using var db = database.Open();
            using var tx = db.BeginTransaction();
            media.Delete(db, tx, missing);
            tx.Commit();
            ItemsChanged?.Invoke(missing);
        }
        if (work.Count > 0 || missing.Count > 0)
            media.RecomputeMotion();
        if ((rereadAll || rereadHeics) && scannedRoots.Count > 0)
            media.SetSyncValue(MetadataVersionKey, MetadataVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (rereadUndated && scannedRoots.Count > 0)
            media.SetSyncValue(UndatedVersionKey, UndatedVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var result = new IndexResult(found, added, updated, missing.Count, found - work.Count, clock.Elapsed);
        progress?.Report(new IndexProgress(IndexPhase.Done, found, work.Count, processed, missing.Count, null));
        return result;
    }

    /// <summary>Indexes one file right away (e.g. a copy just saved by the editor); null if it isn't a media file.</summary>
    public MediaItem? IndexFile(string path, string root)
    {
        if (!MediaFormats.TryGetKind(path, out var kind) || !File.Exists(path)) return null;
        var info = new FileInfo(path);
        var item = BuildItem(path, info.Length, info.LastWriteTimeUtc.Ticks, kind, CloudFiles.IsOnlineOnly(info.Attributes), createdTicks: info.CreationTimeUtc.Ticks);
        using var db = database.Open();
        using var tx = db.BeginTransaction();
        var folder = Path.GetDirectoryName(path)!;
        item.FolderId = media.EnsureFolder(db, tx, media.GetFolderIds(), folder, root);
        media.Upsert(db, tx, item, folder);
        tx.Commit();
        return item;
    }

    /// <param name="contentPath">Where to read the content from instead (a compressed copy about to take the file's place).</param>
    /// <param name="createdTicks">When the file was created (UTC ticks), if known: a file without a date goes by the earlier of the two.</param>
    internal static MediaItem BuildItem(string path, long size, long modifiedTicks, MediaKind kind, bool onlineOnly = false, string? contentPath = null,
        long? createdTicks = null)
    {
        // Never read a cloud-only placeholder: that would make OneDrive download the whole file.
        var md = onlineOnly ? MediaMetadataReader.FromNameOnly(path) : MediaMetadataReader.Read(contentPath ?? path, kind, Path.GetFileName(path));
        // Copying a file gives it a new creation time and keeps the written one; changing it does the opposite (OneDrive
        // rewrites the written time when a photo is made a favorite there): the earlier is the nearer to when it was taken.
        var earliest = createdTicks is { } created && created > 0 && created < modifiedTicks ? created : modifiedTicks;
        var fileTime = new DateTime(earliest, DateTimeKind.Utc).ToLocalTime();
        var taken = md.Taken ?? fileTime;
        // A name with only the day: the file's own time when that's on the day, else noon.
        if (md.DayOnly && DateOnly.FromDateTime(fileTime) == DateOnly.FromDateTime(taken)) taken = fileTime;
        return new MediaItem
        {
            Path = path,
            FileName = Path.GetFileName(path),
            FileSize = size,
            FileModified = modifiedTicks,
            Kind = kind,
            DateTaken = MediaRepository.ToUnix(taken),
            UtcOffset = md.Taken is null ? null : md.UtcOffset,
            DateSource = md.Taken is null ? DateSource.FileModified : md.DateSource,
            Width = md.Width,
            Height = md.Height,
            Orientation = md.Orientation,
            DurationMs = md.DurationMs,
            CameraMake = md.Make,
            CameraModel = md.Model,
            Latitude = md.Latitude,
            Longitude = md.Longitude,
            IsScreenshot = IsScreenshot(path, kind, md),
            ContentId = md.ContentId,
            MotionOffset = md.MotionOffset,
            MotionLength = md.MotionLength,
            Motion = md.MotionLength > 0 ? MotionSource.Embedded : MotionSource.None,
            OnlineOnly = onlineOnly,
        };
    }

    internal static bool IsScreenshot(string path, MediaKind kind, MediaMetadata md)
    {
        if (kind == MediaKind.Video) return false;
        if (md.ScreenshotHint) return true;
        if (path.Contains("screenshot", StringComparison.OrdinalIgnoreCase) ||
            path.Contains("screen shot", StringComparison.OrdinalIgnoreCase))
            return true;
        // Phone screenshots are PNGs without any camera EXIF.
        return Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) && md.Make is null && md.Model is null;
    }

    /// <summary>
    /// Expands an 8.3 path ("C:\Users\GRANTE~1\x" → "C:\Users\GrantErickson\x"). Indexed paths are stored in long form,
    /// so a root given in 8.3 form must be expanded or files deleted under it would never be recognised as gone.
    /// </summary>
    internal static string LongPath(string path)
    {
        if (!path.Contains('~')) return path;
        var buffer = new System.Text.StringBuilder(1024);
        var length = GetLongPathName(path, buffer, (uint)buffer.Capacity);
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : path;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetLongPathName(string shortPath, System.Text.StringBuilder longPath, uint bufferLength);

    private static bool IsUnder(string path, string root) =>
        path.Length > root.Length && path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && path[root.Length] == Path.DirectorySeparatorChar;

    internal readonly record struct FoundFile(string Path, long Size, long Modified, MediaKind Kind, bool OnlineOnly, long Created);

    internal static IEnumerable<FoundFile> EnumerateMedia(string root)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden,
        };
        return new FileSystemEnumerable<FoundFile?>(root,
            (ref FileSystemEntry e) =>
            {
                var name = e.FileName;
                var dot = name.LastIndexOf('.');
                if (dot < 0 || !MediaFormats.TryGetKind(name[dot..].ToString(), out var kind)) return null;
                return new FoundFile(e.ToFullPath(), e.Length, e.LastWriteTimeUtc.UtcTicks, kind, CloudFiles.IsOnlineOnly(e.Attributes), e.CreationTimeUtc.UtcTicks);
            }, options)
        {
            ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory,
            // A shared library's own folder is in its photo folder: its files aren't photos.
            ShouldRecursePredicate = (ref FileSystemEntry e) => !e.FileName.Equals(Sync.LibraryFolder.FolderName, StringComparison.OrdinalIgnoreCase),
        }.Where(f => f is not null).Select(f => f!.Value);
    }
}
