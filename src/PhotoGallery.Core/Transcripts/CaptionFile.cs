using System.Globalization;
using System.Text;

namespace PhotoGallery.Core.Transcripts;

/// <summary>A transcript as captions (WebVTT), the form OneDrive's player takes for a video's caption track.</summary>
public static class CaptionFile
{
    /// <summary>The name the track goes by in OneDrive (its player's captions panel shows it).</summary>
    public const string DisplayName = "Photo Gallery transcript.vtt";

    /// <summary>A cue shown for less than this is stretched to it, so a short word can be read.</summary>
    private const double MinCue = 0.8;

    /// <summary>
    /// WebVTT with one cue per recognised segment, cleaned as for reading (no fillers, sound labels or repeated lines).
    /// A cue ends before the next starts, so two are never on screen at once.
    /// </summary>
    public static string ToWebVtt(IReadOnlyList<TranscriptSegment> segments)
    {
        var cues = TranscriptFormatter.Clean(segments);
        var vtt = new StringBuilder("WEBVTT\n");
        for (var i = 0; i < cues.Count; i++)
        {
            var start = Math.Max(0, cues[i].Start);
            var end = Math.Max(cues[i].End, start + MinCue);
            if (i + 1 < cues.Count && cues[i + 1].Start > start) end = Math.Min(end, cues[i + 1].Start);
            vtt.Append('\n').Append(Time(start)).Append(" --> ").Append(Time(end)).Append('\n')
               .Append(Escape(cues[i].Text)).Append('\n');
        }
        return vtt.ToString();
    }

    /// <summary>
    /// The language Whisper recognised ("en") as the regional tag OneDrive's captions use ("en-US"); one it isn't known
    /// to take is sent as it is (if OneDrive refuses it, that video is set aside).
    /// </summary>
    public static string LanguageTag(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return Regions["en"];
        var code = language.Trim();
        if (code.Contains('-')) return code; // already regional
        return Regions.TryGetValue(code.ToLowerInvariant(), out var tag) ? tag : code;
    }

    private static readonly Dictionary<string, string> Regions = new()
    {
        ["en"] = "en-US", ["es"] = "es-ES", ["fr"] = "fr-FR", ["de"] = "de-DE", ["it"] = "it-IT", ["pt"] = "pt-BR",
        ["nl"] = "nl-NL", ["sv"] = "sv-SE", ["da"] = "da-DK", ["no"] = "nb-NO", ["nb"] = "nb-NO", ["fi"] = "fi-FI",
        ["pl"] = "pl-PL", ["cs"] = "cs-CZ", ["hu"] = "hu-HU", ["ro"] = "ro-RO", ["el"] = "el-GR", ["tr"] = "tr-TR",
        ["ru"] = "ru-RU", ["uk"] = "uk-UA", ["ar"] = "ar-SA", ["he"] = "he-IL", ["hi"] = "hi-IN", ["th"] = "th-TH",
        ["vi"] = "vi-VN", ["id"] = "id-ID", ["ja"] = "ja-JP", ["ko"] = "ko-KR", ["zh"] = "zh-CN",
    };

    private static string Time(double seconds)
    {
        var t = TimeSpan.FromMilliseconds(Math.Round(seconds * 1000));
        return string.Create(CultureInfo.InvariantCulture, $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}.{t.Milliseconds:000}");
    }

    /// <summary>WebVTT reads &amp;, &lt; and &gt; as markup (escaping &gt; also keeps "-->" out of a cue's text).</summary>
    private static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
}
