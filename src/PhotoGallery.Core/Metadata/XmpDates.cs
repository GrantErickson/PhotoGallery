using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PhotoGallery.Core.Metadata;

/// <summary>
/// The dates taken an XMP packet repeats (written by Lightroom, Photoshop, Windows…): exif:DateTimeOriginal,
/// exif:DateTimeDigitized, xmp:CreateDate and photoshop:DateCreated. Some apps go by them before EXIF's, so they're
/// changed along with it, in place: only the digits of the date and time change, in the form each was written in
/// (a day alone stays a day), and a time zone or fraction after them stays as it was.
/// </summary>
internal static partial class XmpDates
{
    private static readonly byte[] Start = "<x:xmpmeta"u8.ToArray(), OldStart = "<x:xapmeta"u8.ToArray();
    private const int MaxPacket = 4 * 1024 * 1024;

    /// <summary>A packet holding only the date taken, for a file that has none (its time as the camera's clock showed it).</summary>
    public static byte[] New(DateTime taken)
    {
        var at = taken.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);
        return Encoding.UTF8.GetBytes(
            "<?xpacket begin=\"\uFEFF\" id=\"W5M0MpCehiHzreSzNTczkc9d\"?>" +
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description rdf:about=\"\" xmlns:exif=\"http://ns.adobe.com/exif/1.0/\" xmlns:xmp=\"http://ns.adobe.com/xap/1.0/\" " +
            "xmlns:photoshop=\"http://ns.adobe.com/photoshop/1.0/\">" +
            $"<exif:DateTimeOriginal>{at}</exif:DateTimeOriginal><xmp:CreateDate>{at}</xmp:CreateDate><photoshop:DateCreated>{at}</photoshop:DateCreated>" +
            "</rdf:Description></rdf:RDF></x:xmpmeta><?xpacket end=\"w\"?>");
    }

    /// <summary>Changes the dates in every XMP packet in <paramref name="bytes"/>; returns how many it changed.</summary>
    public static int SetAll(Span<byte> bytes, DateTime taken)
    {
        var changed = 0;
        foreach (var start in new[] { Start, OldStart })
        {
            var from = 0;
            while (from < bytes.Length)
            {
                var at = bytes[from..].IndexOf(start);
                if (at < 0) break;
                at += from;
                var packet = bytes.Slice(at, Math.Min(MaxPacket, bytes.Length - at));
                var end = packet.IndexOf("</x:x"u8);
                if (end > 0) packet = packet[..end];
                changed += SetIn(packet, taken);
                from = at + packet.Length;
            }
        }
        return changed;
    }

    private static int SetIn(Span<byte> packet, DateTime taken)
    {
        // Latin-1 keeps one character per byte, so a match's place in the text is its place in the bytes.
        var text = Encoding.Latin1.GetString(packet);
        var changed = 0;
        foreach (Match match in DateValue().Matches(text))
        {
            var value = match.Groups[1];
            var shaped = Shape(value.Value, taken);
            if (shaped is null || shaped == value.Value) continue;
            Encoding.ASCII.GetBytes(shaped).CopyTo(packet[value.Index..]);
            changed++;
        }
        return changed;
    }

    /// <summary><paramref name="taken"/> written as <paramref name="value"/> was: the same length, or null for a form it doesn't know.</summary>
    internal static string? Shape(string value, DateTime taken) => value.Length switch
    {
        4 => taken.ToString("yyyy", CultureInfo.InvariantCulture),
        7 => taken.ToString("yyyy-MM", CultureInfo.InvariantCulture),
        10 => taken.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        16 => taken.ToString("yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture),
        19 => taken.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture),
        _ => null,
    };

    /// <summary>A date property as an attribute (name="…") or an element (&lt;name&gt;…): its date and time.</summary>
    [GeneratedRegex(@"(?:exif:DateTimeOriginal|exif:DateTimeDigitized|xmp:CreateDate|xap:CreateDate|photoshop:DateCreated)\s*(?:=\s*[""']|>)\s*(\d{4}(?:-\d{2}(?:-\d{2}(?:T\d{2}:\d{2}(?::\d{2})?)?)?)?)",
        RegexOptions.CultureInvariant)]
    private static partial Regex DateValue();
}
