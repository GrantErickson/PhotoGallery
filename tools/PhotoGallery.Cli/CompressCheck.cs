using System.Diagnostics;
using System.Globalization;
using PhotoGallery.Core;
using PhotoGallery.Core.Compression;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Metadata;

namespace PhotoGallery.Cli;

/// <summary>
/// compress-check &lt;output folder&gt; &lt;video...&gt;: compresses copies of videos into the folder exactly as the app would,
/// runs the same checks, and shows what the gallery reads from each before and after. The videos and the library are
/// never touched.
/// </summary>
internal static class CompressCheck
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length < 2)
        {
            Console.WriteLine("Usage: compress-check <output folder> <video...>");
            return 2;
        }
        var tools = FfmpegTools.Find(AppSettings.Load(AppPaths.Default).FfmpegPath);
        if (tools is null)
        {
            Console.WriteLine($"FFmpeg not found. Install it: {FfmpegTools.InstallCommand}");
            return 1;
        }
        var folder = Path.GetFullPath(args[0]);
        Directory.CreateDirectory(folder);
        var failures = 0;
        foreach (var video in args[1..].Select(Path.GetFullPath))
        {
            var output = Path.Combine(folder, Path.GetFileName(video));
            if (string.Equals(output, video, StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine($"{video}: the output folder is the video's own folder; pick another");
                return 2;
            }
            Console.WriteLine($"== {video}");
            var clock = Stopwatch.StartNew();
            var copy = await new VideoCompressor(tools).CompressCopyAsync(video, output,
                new Progress<double>(p => Console.Write($"\r   {p,4:P0}")), CancellationToken.None);
            Console.WriteLine();
            if (copy.LeftAsIs is { } why)
            {
                Console.WriteLine($"   left as it is: {why}");
                continue;
            }
            var before = MediaMetadataReader.Read(video, MediaKind.Video);
            var after = MediaMetadataReader.Read(output, MediaKind.Video, Path.GetFileName(video));
            Console.WriteLine($"   {copy.OriginalSize / 1048576.0:N0} MB -> {copy.Size / 1048576.0:N1} MB ({copy.Size * 100.0 / copy.OriginalSize:0.0}%) " +
                              $"in {clock.Elapsed.TotalSeconds:0}s ({before.DurationMs / 1000.0 / clock.Elapsed.TotalSeconds:0.0}x real time)");
            Console.WriteLine($"   before: {Describe(before)}");
            Console.WriteLine($"   after:  {Describe(after)}");
            if (copy.Problems.Count == 0) Console.WriteLine("   OK: it would replace the original");
            else
            {
                failures++;
                foreach (var problem in copy.Problems) Console.WriteLine($"   PROBLEM: {problem}");
            }
        }
        return failures == 0 ? 0 : 1;
    }

    private static string Describe(MediaMetadata m) => string.Create(CultureInfo.InvariantCulture,
        $"{m.Taken:yyyy-MM-dd HH:mm:ss} ({m.DateSource}, UTC{(m.UtcOffset is { } o ? $"{o / 60.0:+0.##;-0.##}" : "?")}) " +
        $"at {(m.Latitude is { } lat ? $"{lat:F6}, {m.Longitude:F6}" : "no location")} · {m.Make} {m.Model} · {m.Width}x{m.Height} · " +
        $"{m.DurationMs / 1000.0:0.0}s{(m.ContentId is null ? "" : " · Live Photo id")}");
}
