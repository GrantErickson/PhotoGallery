using System.Globalization;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Compression;

/// <summary>
/// The one way videos are compressed: HEVC (x265, CRF 24, medium) at up to 1080p and 30 frames a second, HDR kept (as HLG;
/// Dolby Vision's extra layer goes), the sound copied, and every metadata tag carried over. Chosen from test encodes of
/// iPhone videos of someone talking to the camera: about 15% of their size, and hard to tell from the original.
/// </summary>
public static class VideoCompression
{
    public const int Crf = 24;
    public const string Preset = "medium";
    public const int MaxShortSide = 1080;
    public const double MaxFrameRate = 30;

    /// <summary>Faster than this is slow motion, which a lower frame rate would undo.</summary>
    public const double SlowMotionFrameRate = 61;

    /// <summary>Only replaced when the result is at most this share of the original (it saves at least 15%).</summary>
    public const double MaxKeptShare = 0.85;

    /// <summary>
    /// Roughly what a compressed 1080p video takes, for estimates. Videos of someone talking measured 3.1 Mbps (median) and
    /// busier ones more, so this leans high: what's saved usually beats the estimate.
    /// </summary>
    private const double EstimatedBitsPerSecond1080 = 4_000_000;
    private const double EstimatedAudioBitsPerSecond = 190_000;
    private const double Pixels1080 = 1920.0 * 1080;

    /// <summary>How much faster than real time a 1080p video is compressed (measured on a desktop CPU), for estimates.</summary>
    private const double SpeedAt1080 = 2.5;

    /// <summary>Why this video won't be compressed (a few words), or null if it can be.</summary>
    public static string? WhyNot(MediaItem item)
    {
        if (item.Kind != MediaKind.Video) return "not a video";
        if (item.IsHidden || item.PairedId is not null) return "part of a Live Photo";
        if (item.OnlineOnly) return "only in OneDrive, not on this PC";
        if (Path.GetExtension(item.Path).ToLowerInvariant() is not (".mov" or ".mp4" or ".m4v")) return "not a MOV or MP4 video";
        if (item.DurationMs < 1000) return "too short";
        if (EstimateBytes(item) > item.FileSize * MaxKeptShare) return "already compact";
        return null;
    }

    /// <summary>Why the video as ffprobe sees it won't be compressed, or null.</summary>
    public static string? WhyNot(VideoProbe probe)
    {
        if (probe.VideoIndex < 0 || probe.Width <= 0 || probe.Height <= 0) return "no picture found in it";
        if (probe.FrameRateValue > SlowMotionFrameRate) return "slow motion";
        if (probe.DurationSeconds <= 0) return "its length isn't known";
        return null;
    }

    /// <summary>About how big it will be once compressed (never more than it is now).</summary>
    public static long EstimateBytes(MediaItem item)
    {
        var bits = (EstimatedBitsPerSecond1080 * Math.Pow(OutputPixels(item) / Pixels1080, 0.75) + EstimatedAudioBitsPerSecond) * item.DurationMs / 1000;
        return Math.Min(item.FileSize, (long)(bits / 8));
    }

    /// <summary>Roughly how long compressing takes on this kind of PC.</summary>
    public static TimeSpan EstimateTime(MediaItem item) =>
        TimeSpan.FromSeconds(item.DurationMs / 1000.0 * Math.Max(0.25, OutputPixels(item) / Pixels1080) / SpeedAt1080);

    private static double OutputPixels(MediaItem item)
    {
        var (w, h) = item.Width > 0 && item.Height > 0 ? (item.Width, item.Height) : (1920, 1080);
        var scale = Math.Min(1.0, MaxShortSide / (double)Math.Min(w, h));
        return w * scale * h * scale;
    }

    /// <summary>The FFmpeg command line that compresses <paramref name="input"/> into <paramref name="output"/> (same container).</summary>
    public static List<string> Arguments(VideoProbe probe, string input, string output)
    {
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-y", "-loglevel", "error", "-nostats", "-progress", "pipe:1",
            "-i", input,
            "-map", $"0:{probe.VideoIndex}",
        };
        if (probe.AudioIndex is { } audio) args.AddRange(["-map", $"0:{audio}"]);
        // The creation time (mvhd) and the tracks' own tags. The rest of the file's metadata is copied over afterwards byte
        // for byte (Mp4Metadata.CopyMovieMetadata), which needs moov at the end: no faststart.
        args.AddRange(["-map_metadata", "0"]);

        var filters = new List<string>();
        var (width, height) = probe.DisplaySize; // FFmpeg turns the picture upright first
        if (Math.Min(width, height) > MaxShortSide)
            filters.Add(width >= height ? $"scale=-2:{MaxShortSide}:flags=lanczos" : $"scale={MaxShortSide}:-2:flags=lanczos");
        var halved = HalvedFrameRate(probe);
        if (halved is not null) filters.Add($"fps={halved}");
        if (filters.Count > 0) args.AddRange(["-vf", string.Join(",", filters)]);
        if (halved is null) args.AddRange(["-fps_mode", "passthrough"]); // a phone's varying frame times stay as they were

        var deep = probe.BitsPerSample >= 10 || probe.IsHdr || probe.PixelFormat is { } pf && (pf.Contains("10") || pf.Contains("12"));
        args.AddRange(["-c:v", "libx265", "-preset", Preset, "-crf", Crf.ToString(CultureInfo.InvariantCulture),
            "-pix_fmt", deep ? "yuv420p10le" : "yuv420p", "-x265-params", "log-level=error", "-tag:v", "hvc1"]);
        if (probe.DolbyVision) args.AddRange(["-dolbyvision", "0"]); // plain HDR: the base layer is HLG already
        if (probe.ColorPrimaries is { } primaries) args.AddRange(["-color_primaries", primaries]);
        if (probe.ColorTransfer is { } transfer) args.AddRange(["-color_trc", transfer]);
        if (probe.ColorSpace is { } space) args.AddRange(["-colorspace", space]);
        if (probe.ColorRange is { } range) args.AddRange(["-color_range", range]);

        if (probe.AudioIndex is not null)
        {
            if (probe.AudioCodec == "aac") args.AddRange(["-c:a", "copy"]);
            else
            {
                args.AddRange(["-c:a", "aac", "-b:a", "160k"]);
                if (probe.AudioChannels > 2) args.AddRange(["-ac", "2"]);
            }
        }
        // The same container as the original (".m4v" would otherwise get a muxer that can't hold HEVC).
        args.AddRange(["-f", Path.GetExtension(output).Equals(".mov", StringComparison.OrdinalIgnoreCase) ? "mov" : "mp4", output]);
        return args;
    }

    /// <summary>
    /// Above 30 frames a second, half the rate (60 → 30, 59.94 → 29.97, 50 → 25): every other frame, so motion stays even.
    /// Null when it's 30 or less already.
    /// </summary>
    internal static string? HalvedFrameRate(VideoProbe probe)
    {
        var rate = probe.FrameRateValue;
        if (rate <= MaxFrameRate + 0.5) return null;
        if (rate / 2 > MaxFrameRate + 0.5) return MaxFrameRate.ToString(CultureInfo.InvariantCulture);
        var parts = probe.FrameRate?.Split('/');
        if (parts is [var num, var den] && long.TryParse(num, out var n) && long.TryParse(den, out var d) && d > 0
            && n / (double)d is var exact && Math.Abs(exact - rate) < 0.01)
            return $"{n}/{d * 2}";
        return (Math.Round(rate / 2 * 1000) / 1000).ToString(CultureInfo.InvariantCulture);
    }
}
