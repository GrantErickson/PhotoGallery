using System.Globalization;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Indexing;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Metadata;

namespace PhotoGallery.Core.Compression;

public enum CompressResult
{
    Compressed,
    /// <summary>Not worth it or not possible; the file is untouched.</summary>
    LeftAsIs,
    /// <summary>Something went wrong; the file is untouched.</summary>
    Failed,
    /// <summary>The video is open somewhere (playing, being transcribed): try again later. The file is untouched.</summary>
    InUse,
}

public sealed record CompressOutcome(CompressResult Result, long OriginalSize = 0, long NewSize = 0, string? Note = null);

/// <summary>A compressed copy and whether it kept everything (an empty list when it did).</summary>
public sealed record CheckedCopy(long OriginalSize, long Size, IReadOnlyList<string> Problems, string? LeftAsIs = null);

/// <summary>
/// Compresses a video and puts it in the original's place: same name, same folder, same dates, with every metadata tag;
/// the library entry keeps its transcript, tags, ratings and everything else. The original is only replaced once the copy
/// has been checked, and the swap is a single step (Windows' ReplaceFile, as Office saves), so OneDrive sees a new version of
/// the same file and keeps the previous one in its version history.
/// </summary>
public sealed class VideoCompressor(FfmpegTools tools)
{
    /// <summary>The copy being put in place (in the original's folder), so one left behind by a crash can be cleared away.</summary>
    public const string StagedKey = "CompressionStaged";

    /// <summary>
    /// Compresses <paramref name="path"/> into <paramref name="output"/> (which takes the original's dates) and checks the
    /// copy against it. Never touches the original.
    /// </summary>
    public async Task<CheckedCopy> CompressCopyAsync(string path, string output, IProgress<double>? progress, CancellationToken ct)
    {
        var original = new FileInfo(path);
        var before = await VideoProbe.RunAsync(tools, path, ct);
        if (VideoCompression.WhyNot(before) is { } reason) return new CheckedCopy(original.Length, 0, [], reason);
        if (!await tools.HasX265Async(ct)) throw new InvalidOperationException("This FFmpeg has no HEVC (x265) encoder; install the full build: " + FfmpegTools.InstallCommand);

        var duration = before.DurationSeconds;
        var (exit, _, errors) = await FfmpegTools.RunAsync(tools.Ffmpeg, VideoCompression.Arguments(before, path, output), line =>
        {
            // -progress: "out_time_us=12345678" every half second or so.
            if (progress is not null && duration > 0 && line.StartsWith("out_time_us=", StringComparison.Ordinal) &&
                long.TryParse(line.AsSpan(12), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us))
                progress.Report(Math.Clamp(us / 1e6 / duration, 0, 1));
        }, ct);
        if (exit != 0 || !File.Exists(output)) throw new IOException($"FFmpeg couldn't compress {original.Name}: {Last(errors)}");

        // The camera's own metadata (date, place, camera, its other keys), exactly as it wrote it.
        try
        {
            Mp4Metadata.CopyMovieMetadata(path, output);
        }
        catch (InvalidDataException ex)
        {
            return new CheckedCopy(original.Length, new FileInfo(output).Length, [$"its details couldn't be copied over ({ex.Message})"]);
        }

        File.SetCreationTimeUtc(output, original.CreationTimeUtc);
        File.SetLastWriteTimeUtc(output, original.LastWriteTimeUtc);
        var size = new FileInfo(output).Length;
        return new CheckedCopy(original.Length, size, await CheckAsync(path, before, output, ct));
    }

    /// <summary>Everything the copy lost or changed, compared with the original.</summary>
    private async Task<List<string>> CheckAsync(string path, VideoProbe before, string copy, CancellationToken ct)
    {
        var problems = new List<string>();
        var after = await VideoProbe.RunAsync(tools, copy, ct);
        if (after.VideoCodec != "hevc") problems.Add("the copy has no HEVC picture");
        if (Math.Abs(after.DurationSeconds - before.DurationSeconds) > Math.Max(0.5, before.DurationSeconds / 100))
            problems.Add($"the copy is {after.DurationSeconds:0.0} s long instead of {before.DurationSeconds:0.0} s");
        if (before.AudioIndex is not null && after.AudioIndex is null) problems.Add("the copy has no sound");
        problems.AddRange(CompressionCheck.CompareTags(before.Tags, after.Tags));

        // As the library reads them: the copy under the original's name, with the original's dates (it has them now).
        var original = new FileInfo(path);
        var copied = new FileInfo(copy);
        var was = LibraryIndexer.BuildItem(path, original.Length, original.LastWriteTimeUtc.Ticks, MediaKind.Video);
        var now = LibraryIndexer.BuildItem(path, copied.Length, copied.LastWriteTimeUtc.Ticks, MediaKind.Video, contentPath: copy);
        problems.AddRange(CompressionCheck.CompareItems(was, now));
        return problems;
    }

    /// <summary>
    /// Compresses the video and, once the copy checks out, replaces the original with it and updates the library (keeping
    /// what was worked out from the original). <paramref name="holdIndexing"/> keeps the indexer from reading the file
    /// halfway through the swap. The original is untouched unless the result is <see cref="CompressResult.Compressed"/>.
    /// </summary>
    public async Task<CompressOutcome> CompressInPlaceAsync(MediaItem item, string root, GalleryDatabase database, MediaRepository media,
        string workFolder, Func<CancellationToken, Task<IDisposable>> holdIndexing, IProgress<double>? progress, CancellationToken ct)
    {
        if (VideoCompression.WhyNot(item) is { } reason) return new CompressOutcome(CompressResult.LeftAsIs, Note: reason);
        var original = new FileInfo(item.Path);
        if (!original.Exists) return new CompressOutcome(CompressResult.Failed, Note: "the file isn't there any more");
        if (CloudFiles.IsOnlineOnly(original.Attributes)) return new CompressOutcome(CompressResult.LeftAsIs, Note: "only in OneDrive, not on this PC");
        if (original.IsReadOnly) return new CompressOutcome(CompressResult.LeftAsIs, Note: "the file is read-only");
        if (original.Length != item.FileSize || original.LastWriteTimeUtc.Ticks != item.FileModified)
            return new CompressOutcome(CompressResult.InUse, Note: "the file changed since it was indexed");
        var (size, modified, written) = (original.Length, original.LastWriteTimeUtc.Ticks, original.LastWriteTimeUtc);
        var before = LibraryIndexer.BuildItem(item.Path, size, modified, MediaKind.Video); // as the library reads the original

        Directory.CreateDirectory(workFolder);
        var work = Path.Combine(workFolder, $"{item.Id}-{Guid.NewGuid():N}{Path.GetExtension(item.Path).ToLowerInvariant()}");
        var staged = Path.Combine(Path.GetDirectoryName(item.Path)!, $".{Path.GetFileName(item.Path)}.compressing");
        try
        {
            var copy = await CompressCopyAsync(item.Path, work, progress, ct);
            if (copy.LeftAsIs is { } why) return new CompressOutcome(CompressResult.LeftAsIs, size, Note: why);
            if (copy.Problems.Count > 0)
                return new CompressOutcome(CompressResult.Failed, size, copy.Size, "the copy didn't keep everything: " + string.Join("; ", copy.Problems));
            if (copy.Size > size * VideoCompression.MaxKeptShare)
                return new CompressOutcome(CompressResult.LeftAsIs, size, copy.Size,
                    $"already compact (it would only go down to {copy.Size * 100.0 / size:0}% of its size)");

            using (await holdIndexing(ct))
            {
                // Beside the original (a swap needs the same drive), under a name neither the library nor its watcher takes
                // for a video, and only for the moment of the swap. Remembered, so one left behind by a crash is cleared away.
                media.SetSyncValue(StagedKey, staged);
                File.Copy(work, staged, overwrite: true);
                File.SetLastWriteTimeUtc(staged, written);
                var stagedInfo = new FileInfo(staged);
                var (newSize, newModified) = (stagedInfo.Length, stagedInfo.LastWriteTimeUtc.Ticks);

                original.Refresh();
                if (!original.Exists || original.Length != size || original.LastWriteTimeUtc.Ticks != modified)
                    return new CompressOutcome(CompressResult.InUse, Note: "the video changed while it was being compressed");
                // The library first, so nothing (a transcript…) is dropped as belonging to an older file.
                if (!media.CarryOverFileChange(item.Id, size, modified, newSize, newModified))
                    return new CompressOutcome(CompressResult.InUse, Note: "its library entry changed while it was being compressed");
                try
                {
                    ReplaceWithRetry(staged, item.Path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    media.CarryOverFileChange(item.Id, newSize, newModified, size, modified);
                    return new CompressOutcome(CompressResult.InUse, Note: $"the video couldn't be replaced ({ex.Message.Trim()})");
                }
                // From here on the video is the compressed one, whatever else happens.
                try
                {
                    media.SetSyncValue(StagedKey, "");

                    // The swap keeps the original's creation date; the copy brought its modified date. Make sure of both.
                    var replaced = new FileInfo(item.Path);
                    if (replaced.LastWriteTimeUtc != written)
                    {
                        File.SetLastWriteTimeUtc(item.Path, written);
                        replaced.Refresh();
                    }
                    if (replaced.Length != newSize || replaced.LastWriteTimeUtc.Ticks != newModified)
                        media.CarryOverFileChange(item.Id, newSize, newModified, replaced.Length, replaced.LastWriteTimeUtc.Ticks);

                    // Read the new file into the library: its size and length, and (unchanged) its date and place. The copy
                    // was checked the same way before the swap, so this only confirms it.
                    var indexed = new LibraryIndexer(database, media).IndexFile(item.Path, root);
                    var drift = indexed is null ? ["it couldn't be read back"] : CompressionCheck.CompareItems(before, indexed);
                    if (drift.Count > 0)
                    {
                        Log.Error($"After compressing {item.Path} the library reads it differently: {string.Join("; ", drift)}");
                        return new CompressOutcome(CompressResult.Compressed, size, newSize, "read back differently: " + string.Join("; ", drift));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
                {
                    Log.Error($"Compressed {item.Path}, but updating the library afterwards failed (the next index run catches up)", ex);
                    return new CompressOutcome(CompressResult.Compressed, size, newSize, $"the library wasn't updated straight away ({ex.Message})");
                }
                return new CompressOutcome(CompressResult.Compressed, size, newSize);
            }
        }
        finally
        {
            TryDelete(work);
            TryDelete(staged);
            if (!File.Exists(staged) && media.GetSyncValue(StagedKey) == staged) media.SetSyncValue(StagedKey, "");
        }
    }

    /// <summary>Clears away a copy left beside an original by a crash halfway through a swap.</summary>
    public static void CleanUpAfterCrash(MediaRepository media, string workFolder)
    {
        if (media.GetSyncValue(StagedKey) is { Length: > 0 } staged)
        {
            TryDelete(staged);
            media.SetSyncValue(StagedKey, "");
        }
        if (Directory.Exists(workFolder))
            foreach (var file in Directory.EnumerateFiles(workFolder)) TryDelete(file);
    }

    /// <summary>A video that was just playing (or OneDrive looking at it) can take a moment to be let go of.</summary>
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

    private static string Last(string errors) => errors.Length <= 600 ? errors : "…" + errors[^600..];
}
