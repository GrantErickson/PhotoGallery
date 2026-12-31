using PhotoGallery.Core.Data;
using PhotoGallery.Core.Indexing;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Metadata;

public enum DateFileResult
{
    /// <summary>The file has the date now.</summary>
    Written,
    /// <summary>It had it already.</summary>
    AlreadyThere,
    /// <summary>It can't hold it (or it read back wrong, and was put back as it was): the date stays in the library only.</summary>
    CantHold,
    /// <summary>Not now (in use, changed since it was indexed, not downloaded): to try again later. Nothing was changed.</summary>
    Busy,
}

public sealed record DateFileOutcome(DateFileResult Result, string? Note = null);

/// <summary>
/// Writes a date set by hand into its photo's or video's file (<see cref="ImageDates"/>, <see cref="VideoDates"/>),
/// so OneDrive, Windows and other apps show it too. Only the date changes: a date the file has is changed in place,
/// keeping its size; a JPEG or PNG without one gets one added, and replaces the original the way a compressed video
/// does (beside it, then swapped). Before anything is written the new file is read the way the library reads files,
/// and it must say the new date and everything else as before; afterwards it's read again from the disk, and put back
/// as it was if it doesn't. The file keeps its modified date, and what was worked out from it (its thumbnail, search
/// data, text) stays valid.
/// </summary>
public static class DateFileWriter
{
    /// <summary>A new version of a photo waiting beside it for the swap (a crash may leave one: <see cref="CleanUpAfterCrash"/>).</summary>
    public const string StagedKey = "DateStaged";
    private const long MaxPhotoBytes = 512L * 1024 * 1024;

    /// <param name="holdIndexing">Keeps the indexer from reading the file halfway through being changed.</param>
    public static async Task<DateFileOutcome> WriteAsync(MediaItem item, string root, GalleryDatabase database, MediaRepository media,
        Func<CancellationToken, Task<IDisposable>> holdIndexing, CancellationToken ct)
    {
        var file = new FileInfo(item.Path);
        if (!file.Exists) return new(DateFileResult.Busy, "the file isn't there");
        if (file.IsReadOnly) return new(DateFileResult.CantHold, "the file is read-only");
        if (file.Length != item.FileSize || file.LastWriteTimeUtc.Ticks != item.FileModified)
            return new(DateFileResult.Busy, "the file changed since it was indexed");
        try
        {
            return item.Kind == MediaKind.Video
                ? await WriteVideoAsync(item, file, holdIndexing, media, ct)
                : await WritePhotoAsync(item, file, root, database, media, holdIndexing, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // In use, OneDrive not able to download it, or a moment's trouble: nothing was changed (or it was put back).
            return new(DateFileResult.Busy, ex.Message.Trim());
        }
    }

    private static async Task<DateFileOutcome> WritePhotoAsync(MediaItem item, FileInfo file, string root, GalleryDatabase database,
        MediaRepository media, Func<CancellationToken, Task<IDisposable>> holdIndexing, CancellationToken ct)
    {
        var taken = item.TakenLocal;
        var (size, modified, written) = (file.Length, file.LastWriteTimeUtc.Ticks, file.LastWriteTimeUtc);
        if (size > MaxPhotoBytes) return new(DateFileResult.CantHold, "it's too big to change");
        var bytes = await File.ReadAllBytesAsync(item.Path, ct);
        if (bytes.Length != size) return new(DateFileResult.Busy, "the file changed while it was being read");

        var before = Read(bytes, item);
        if (before.DateSource == DateSource.Exif && before.Taken == taken) return new(DateFileResult.AlreadyThere);
        var updated = ImageDates.WithDate(bytes, taken, out var why);
        if (updated is null) return new(DateFileResult.CantHold, why);
        var growth = updated.Length - bytes.Length;
        if (Differences(before, Read(updated, item), taken, DateSource.Exif, growth) is { Count: > 0 } problems)
        {
            Log.Error($"Writing the date into {item.Path} would have changed more than the date: {string.Join("; ", problems)}");
            return new(DateFileResult.CantHold, "its details couldn't be changed safely");
        }

        using (await holdIndexing(ct))
        {
            file.Refresh();
            if (!file.Exists || file.Length != size || file.LastWriteTimeUtc.Ticks != modified)
                return new(DateFileResult.Busy, "the file changed while it was being read");

            if (growth == 0)
            {
                var patches = Differences(bytes, updated);
                WriteInPlace(item.Path, patches, written);
                var after = MediaMetadataReader.Read(item.Path, item.Kind);
                if (Differences(before, after, taken, DateSource.Exif, 0) is { Count: > 0 } wrong)
                {
                    WriteInPlace(item.Path, patches.Select(p => p with { Old = p.New, New = p.Old }).ToList(), written);
                    Log.Error($"The date written into {item.Path} read back differently ({string.Join("; ", wrong)}): put back as it was");
                    return new(DateFileResult.CantHold, "it read back differently, so it was left as it was");
                }
                media.CarryOverFileChange(item.Id, size, modified, size, modified, samePicture: true); // its bytes' hash is out of date
                return new(DateFileResult.Written);
            }

            // Bigger: the new version goes beside it and takes its place, the library first (so nothing is dropped as
            // belonging to an older file), as when a video is compressed.
            if (!Swap(item, updated, written, (size, modified), media, out var stamp))
                return new(DateFileResult.Busy, "the file couldn't be replaced");
            var indexed = new LibraryIndexer(database, media).IndexFile(item.Path, root); // where its motion video starts now, say
            if (indexed is null || indexed.DateTaken != item.DateTaken || indexed.DateSource != DateSource.Exif)
            {
                Swap(item, bytes, written, stamp, media, out _);
                new LibraryIndexer(database, media).IndexFile(item.Path, root);
                Log.Error($"The date written into {item.Path} read back differently: put back as it was");
                return new(DateFileResult.CantHold, "it read back differently, so it was left as it was");
            }
            return new(DateFileResult.Written);
        }
    }

    private static async Task<DateFileOutcome> WriteVideoAsync(MediaItem item, FileInfo file, Func<CancellationToken, Task<IDisposable>> holdIndexing,
        MediaRepository media, CancellationToken ct)
    {
        var taken = item.TakenLocal;
        var (size, modified, written) = (file.Length, file.LastWriteTimeUtc.Ticks, file.LastWriteTimeUtc);
        if (!MediaFormats.IsQuickTimeFamily(item.Path)) return new(DateFileResult.CantHold, "files of this kind can't hold a date");
        var before = MediaMetadataReader.Read(item.Path, item.Kind);
        List<BytePatch>? patches;
        string? why;
        using (var stream = new FileStream(item.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess))
            patches = VideoDates.Plan(stream, taken, out why);
        if (patches is null) return new(DateFileResult.CantHold, why);
        if (patches.Count == 0 && before.DateSource == DateSource.Container && before.Taken == taken) return new(DateFileResult.AlreadyThere);

        using (await holdIndexing(ct))
        {
            file.Refresh();
            if (!file.Exists || file.Length != size || file.LastWriteTimeUtc.Ticks != modified)
                return new(DateFileResult.Busy, "the file changed while it was being read");
            WriteInPlace(item.Path, patches, written);
            var after = MediaMetadataReader.Read(item.Path, item.Kind);
            if (Differences(before, after, taken, DateSource.Container, 0) is { Count: > 0 } wrong)
            {
                WriteInPlace(item.Path, patches.Select(p => p with { Old = p.New, New = p.Old }).ToList(), written);
                Log.Error($"The date written into {item.Path} read back differently ({string.Join("; ", wrong)}): put back as it was");
                return new(DateFileResult.CantHold, "it read back differently, so it was left as it was");
            }
            media.CarryOverFileChange(item.Id, size, modified, size, modified, samePicture: true);
            return new(DateFileResult.Written);
        }
    }

    private static MediaMetadata Read(byte[] bytes, MediaItem item)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        return MediaMetadataReader.Read(stream, item.Path, item.Kind);
    }

    /// <summary>
    /// What reads differently in the changed file, other than what should: its date must be <paramref name="taken"/>
    /// from its own details, and the rest as before (a motion photo's video further on by as much as the file grew).
    /// </summary>
    internal static List<string> Differences(MediaMetadata before, MediaMetadata after, DateTime taken, DateSource source, long growth)
    {
        var problems = new List<string>();
        if (after.Taken != taken || after.DateSource != source) problems.Add($"the date reads {after.Taken:yyyy-MM-dd HH:mm:ss} ({after.DateSource})");
        if (after.Width != before.Width || after.Height != before.Height) problems.Add($"the size reads {after.Width}×{after.Height}");
        if (after.Orientation != before.Orientation) problems.Add($"the orientation reads {after.Orientation}");
        if (after.DurationMs != before.DurationMs) problems.Add($"the length reads {after.DurationMs} ms");
        if (after.Make != before.Make || after.Model != before.Model) problems.Add($"the camera reads {after.Make} {after.Model}");
        if (after.Latitude != before.Latitude || after.Longitude != before.Longitude) problems.Add("the location reads differently");
        if (after.ContentId != before.ContentId) problems.Add("the Live Photo identifier reads differently");
        if (after.MotionLength != before.MotionLength || before.MotionLength > 0 && after.MotionOffset != before.MotionOffset + growth)
            problems.Add("its motion video reads differently");
        if (after.ScreenshotHint != before.ScreenshotHint) problems.Add("whether it's a screenshot reads differently");
        return problems;
    }

    /// <summary>The changed bytes of a file whose new version is the same length, in runs.</summary>
    internal static List<BytePatch> Differences(byte[] old, byte[] updated)
    {
        var patches = new List<BytePatch>();
        var i = 0;
        while (i < old.Length)
        {
            if (old[i] == updated[i])
            {
                i++;
                continue;
            }
            var start = i;
            var end = i + 1;
            // Runs a few unchanged bytes apart are one change.
            for (var j = end; j < old.Length && j < end + 16; j++)
                if (old[j] != updated[j]) end = j + 1;
            while (end < old.Length && old[end] != updated[end]) end++;
            patches.Add(new BytePatch(start, old[start..end], updated[start..end]));
            i = end;
        }
        return patches;
    }

    /// <summary>
    /// Changes bytes of the file where it is, if they're still as expected (else nothing is changed: an IOException),
    /// and gives it back its modified date.
    /// </summary>
    private static void WriteInPlace(string path, List<BytePatch> patches, DateTime written)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 4096))
        {
            foreach (var patch in patches)
            {
                var now = new byte[patch.Old.Length];
                stream.Seek(patch.Offset, SeekOrigin.Begin);
                stream.ReadExactly(now);
                if (!now.AsSpan().SequenceEqual(patch.Old)) throw new IOException("the file changed while it was being read");
            }
            foreach (var patch in patches)
            {
                stream.Seek(patch.Offset, SeekOrigin.Begin);
                stream.Write(patch.New);
            }
            stream.Flush(flushToDisk: true);
        }
        File.SetLastWriteTimeUtc(path, written);
    }

    /// <summary>
    /// Puts <paramref name="content"/> in the file's place (written beside it, then swapped), with the library's entry
    /// moved to its size first; false, with the file and the entry as they were, if it couldn't be.
    /// </summary>
    private static bool Swap(MediaItem item, byte[] content, DateTime written, (long Size, long Modified) from, MediaRepository media,
        out (long Size, long Modified) to)
    {
        var staged = StagedPath(item.Path);
        media.SetSyncValue(StagedKey, staged);
        try
        {
            File.WriteAllBytes(staged, content);
            File.SetLastWriteTimeUtc(staged, written);
            var info = new FileInfo(staged);
            to = (info.Length, info.LastWriteTimeUtc.Ticks);
            if (!media.CarryOverFileChange(item.Id, from.Size, from.Modified, to.Size, to.Modified, samePicture: true)) return false;
            try
            {
                ReplaceWithRetry(staged, item.Path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                media.CarryOverFileChange(item.Id, to.Size, to.Modified, from.Size, from.Modified, samePicture: true);
                Log.Error($"Couldn't put the dated version of {item.Path} in its place", ex);
                return false;
            }
            // The swap keeps the original's creation date; make sure of the modified one.
            var replaced = new FileInfo(item.Path);
            if (replaced.LastWriteTimeUtc != written)
            {
                File.SetLastWriteTimeUtc(item.Path, written);
                replaced.Refresh();
            }
            if (replaced.Length != to.Size || replaced.LastWriteTimeUtc.Ticks != to.Modified)
            {
                media.CarryOverFileChange(item.Id, to.Size, to.Modified, replaced.Length, replaced.LastWriteTimeUtc.Ticks, samePicture: true);
                to = (replaced.Length, replaced.LastWriteTimeUtc.Ticks);
            }
            return true;
        }
        finally
        {
            TryDelete(staged);
            media.SetSyncValue(StagedKey, "");
        }
    }

    private static string StagedPath(string path) => Path.Combine(Path.GetDirectoryName(path)!, $".{Path.GetFileName(path)}.dating");

    /// <summary>Clears away a new version left beside a photo by a crash halfway through a swap.</summary>
    public static void CleanUpAfterCrash(MediaRepository media)
    {
        if (media.GetSyncValue(StagedKey) is not { Length: > 0 } staged) return;
        TryDelete(staged);
        media.SetSyncValue(StagedKey, "");
    }

    /// <summary>A photo OneDrive or a viewer has open can take a moment to be let go of.</summary>
    private static void ReplaceWithRetry(string staged, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Replace(staged, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(1000);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Error($"Couldn't delete {path}", ex);
        }
    }
}
