using System.Globalization;
using System.Text.Json;

namespace PhotoGallery.Core.Compression;

/// <summary>What ffprobe says about a video: its picture, the sound to keep, and the file's metadata tags.</summary>
public sealed record VideoProbe
{
    public double DurationSeconds { get; init; }
    /// <summary>Index (among all the file's streams) of the video, or -1 if there's none.</summary>
    public int VideoIndex { get; init; } = -1;
    public string? VideoCodec { get; init; }
    /// <summary>Coded size; see <see cref="DisplaySize"/>.</summary>
    public int Width { get; init; }
    public int Height { get; init; }
    /// <summary>Degrees the picture is turned when shown (from the display matrix).</summary>
    public int Rotation { get; init; }
    /// <summary>The base frame rate ("60/1", "30000/1001"), and the average over the whole video.</summary>
    public string? FrameRate { get; init; }
    public double AverageFrameRate { get; init; }
    public string? PixelFormat { get; init; }
    public int BitsPerSample { get; init; }
    public string? ColorPrimaries { get; init; }
    public string? ColorTransfer { get; init; }
    public string? ColorSpace { get; init; }
    public string? ColorRange { get; init; }
    public bool DolbyVision { get; init; }
    /// <summary>The sound to keep: the first AAC track (an iPhone's stereo one, not its spatial audio), else the first.</summary>
    public int? AudioIndex { get; init; }
    public string? AudioCodec { get; init; }
    public int AudioChannels { get; init; }
    /// <summary>The file's own metadata (date, place, camera…), as FFmpeg names it.</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    public (int Width, int Height) DisplaySize => Math.Abs(Rotation) % 180 == 90 ? (Height, Width) : (Width, Height);

    /// <summary>
    /// The base frame rate as a number, or the average when the base one is missing or implausible (a phone's varying frame
    /// times can make the base rate far higher than the frames really come).
    /// </summary>
    public double FrameRateValue =>
        ParseRate(FrameRate) is { } rate && rate <= 300 && (AverageFrameRate <= 0 || rate <= AverageFrameRate * 1.5) ? rate : AverageFrameRate;

    public bool IsHdr => ColorTransfer is "arib-std-b67" or "smpte2084";

    public static async Task<VideoProbe> RunAsync(FfmpegTools tools, string path, CancellationToken ct)
    {
        var (exit, output, errors) = await FfmpegTools.RunAsync(tools.Ffprobe,
            ["-v", "error", "-print_format", "json", "-show_format", "-show_streams", path], null, ct);
        if (exit != 0) throw new IOException($"ffprobe couldn't read {Path.GetFileName(path)}: {errors}");
        return Parse(output);
    }

    public static VideoProbe Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        var format = root.TryGetProperty("format", out var f) ? f : default;
        var streams = root.TryGetProperty("streams", out var s) ? s.EnumerateArray().ToList() : [];

        var video = streams.FirstOrDefault(st => Str(st, "codec_type") == "video" && !IsAttachedPicture(st));
        var audios = streams.Where(st => Str(st, "codec_type") == "audio").ToList();
        var audio = audios.FirstOrDefault(st => Str(st, "codec_name") == "aac");
        if (audio.ValueKind == JsonValueKind.Undefined && audios.Count > 0) audio = audios[0];

        var hasVideo = video.ValueKind == JsonValueKind.Object;
        var sideData = hasVideo && video.TryGetProperty("side_data_list", out var sd) ? sd.EnumerateArray().ToList() : [];
        var rotation = sideData.Select(d => d.TryGetProperty("rotation", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : (int?)null)
            .FirstOrDefault(r => r is not null)
            ?? (hasVideo && video.TryGetProperty("tags", out var vt) && int.TryParse(Str(vt, "rotate"), out var rotate) ? rotate : 0);

        var tags = new Dictionary<string, string>(StringComparer.Ordinal);
        if (format.ValueKind == JsonValueKind.Object && format.TryGetProperty("tags", out var t))
            foreach (var tag in t.EnumerateObject())
                if (tag.Value.ValueKind == JsonValueKind.String) tags[tag.Name] = tag.Value.GetString()!;

        return new VideoProbe
        {
            DurationSeconds = double.TryParse(Str(format, "duration"), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : 0,
            VideoIndex = hasVideo ? Int(video, "index") ?? -1 : -1,
            VideoCodec = hasVideo ? Str(video, "codec_name") : null,
            Width = hasVideo ? Int(video, "width") ?? 0 : 0,
            Height = hasVideo ? Int(video, "height") ?? 0 : 0,
            Rotation = rotation,
            FrameRate = hasVideo ? Str(video, "r_frame_rate") : null,
            AverageFrameRate = hasVideo ? ParseRate(Str(video, "avg_frame_rate")) ?? 0 : 0,
            PixelFormat = hasVideo ? Str(video, "pix_fmt") : null,
            BitsPerSample = hasVideo && int.TryParse(Str(video, "bits_per_raw_sample"), out var bits) ? bits : 0,
            ColorPrimaries = Known(hasVideo ? Str(video, "color_primaries") : null),
            ColorTransfer = Known(hasVideo ? Str(video, "color_transfer") : null),
            ColorSpace = Known(hasVideo ? Str(video, "color_space") : null),
            ColorRange = Known(hasVideo ? Str(video, "color_range") : null),
            DolbyVision = sideData.Any(d => Str(d, "side_data_type")?.Contains("DOVI", StringComparison.OrdinalIgnoreCase) == true),
            AudioIndex = audio.ValueKind == JsonValueKind.Object ? Int(audio, "index") : null,
            AudioCodec = audio.ValueKind == JsonValueKind.Object ? Str(audio, "codec_name") : null,
            AudioChannels = audio.ValueKind == JsonValueKind.Object ? Int(audio, "channels") ?? 0 : 0,
            Tags = tags,
        };
    }

    /// <summary>"30000/1001" → 29.97; null for "0/0" and the like.</summary>
    internal static double? ParseRate(string? rate)
    {
        if (rate is null) return null;
        var parts = rate.Split('/');
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var num)) return null;
        var den = 1.0;
        if (parts.Length == 2 && !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out den)) return null;
        return den > 0 && num > 0 ? num / den : null;
    }

    private static bool IsAttachedPicture(JsonElement stream) =>
        stream.TryGetProperty("disposition", out var d) && d.TryGetProperty("attached_pic", out var a) && a.ValueKind == JsonValueKind.Number && a.GetInt32() == 1;

    private static string? Known(string? value) => value is null or "unknown" or "reserved" or "unspecified" ? null : value;

    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    private static int? Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
}
