using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PhotoGallery.Core.Metadata;

/// <summary>A change to a file's bytes in place: the same number of bytes at the same place.</summary>
internal sealed record BytePatch(long Offset, byte[] Old, byte[] New);

/// <summary>
/// Puts a date taken into a QuickTime or MP4 video, in place (its size never changes, nor anything but the date's
/// bytes): an iPhone's creation date (com.apple.quicktime.creationdate, wall-clock time and zone, the one the library
/// goes by first), the movie's creation time (mvhd, UTC; its tracks' move with it), and a ©day if it has one. Only the
/// movie's header (moov) is read, never the video itself.
/// </summary>
internal static partial class VideoDates
{
    private const long MaxMoovBytes = 64L * 1024 * 1024;
    private static readonly DateTime Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>The changes that give the video <paramref name="taken"/> (local wall clock), or null (and why) if it can't hold it.</summary>
    public static List<BytePatch>? Plan(Stream stream, DateTime taken, out string? why)
    {
        why = null;
        if (QuickTimeReader.FindTopLevel(stream, "moov") is not var (moovAt, moovLength) || moovLength > MaxMoovBytes || moovLength < 8)
        {
            why = "its header can't be read";
            return null;
        }
        var moov = new byte[moovLength];
        stream.Seek(moovAt, SeekOrigin.Begin);
        stream.ReadExactly(moov);

        var patches = new List<BytePatch>();
        void Patch(int at, byte[] value)
        {
            var old = moov.AsSpan(at, value.Length).ToArray();
            if (!old.AsSpan().SequenceEqual(value)) patches.Add(new BytePatch(moovAt + at, old, value));
        }

        var top = ImageDates.Boxes(moov, 0, moov.Length);

        // iPhone: the moment in local time with its zone. Written first, as it says what the zone is.
        TimeSpan? zone = null;
        if (top.FirstOrDefault(b => b.Type == "meta") is { Type: not null } meta && AppleCreationDate(moov, meta) is var (dateAt, dateLength))
        {
            var text = Encoding.ASCII.GetString(moov, dateAt, dateLength);
            if (!LeadingMoment().IsMatch(text))
            {
                why = "its date is written in a way that can't be changed";
                return null;
            }
            if (DateTimeOffset.TryParse(FixOffset(text), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)) zone = parsed.Offset;
            Patch(dateAt, Encoding.ASCII.GetBytes(taken.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture)));
        }

        // The movie's creation time, in UTC: from the iPhone's zone, or as the library reads it back (in this PC's zone).
        DateTime utc;
        if (zone is { } z) utc = DateTime.SpecifyKind(taken - z, DateTimeKind.Utc);
        else
        {
            var local = DateTime.SpecifyKind(taken, DateTimeKind.Unspecified);
            if (TimeZoneInfo.Local.IsInvalidTime(local))
            {
                why = "that time didn't happen in this PC's time zone (the clocks went forward)";
                return null;
            }
            utc = TimeZoneInfo.ConvertTimeToUtc(local, TimeZoneInfo.Local);
        }
        // Without an iPhone date, the movie's time is the date: before 1990 it's taken for a clock that was never set.
        if (utc < Epoch1904 || zone is null && utc < Epoch1904.AddYears(86))
        {
            why = "this video can't be dated before 1990";
            return null;
        }
        var seconds = (ulong)(utc - Epoch1904).TotalSeconds;

        if (top.FirstOrDefault(b => b.Type == "mvhd") is not { Type: not null } mvhd || mvhd.End - mvhd.Body < 32)
        {
            why = "its header can't be read";
            return null;
        }
        var oldMovie = Created(moov, mvhd);
        SetCreated(moov, mvhd, seconds, Patch);
        // Each track's own creation time moves by as much (a track that never had one keeps none).
        var shift = oldMovie > 0 ? (long)seconds - (long)oldMovie : 0;
        foreach (var trak in top.Where(b => b.Type == "trak"))
        {
            var trakChildren = ImageDates.Boxes(moov, trak.Body, trak.End);
            var headers = trakChildren.Where(b => b.Type == "tkhd").ToList();
            if (trakChildren.FirstOrDefault(b => b.Type == "mdia") is { Type: not null } mdia)
                headers.AddRange(ImageDates.Boxes(moov, mdia.Body, mdia.End).Where(b => b.Type == "mdhd"));
            foreach (var header in headers)
            {
                if (header.End - header.Body < 20) continue;
                var old = Created(moov, header);
                if (old == 0 || shift == 0) continue;
                var moved = (long)old + shift;
                if (moved > 0) SetCreated(moov, header, (ulong)moved, Patch);
            }
        }

        // ©day (a QuickTime text in udta, or an ilst item in udta's meta), in the form it's in.
        if (top.FirstOrDefault(b => b.Type == "udta") is { Type: not null } udta)
            foreach (var (at, length) in DayValues(moov, udta))
            {
                var value = Encoding.ASCII.GetString(moov, at, length);
                var lead = LeadingDay().Match(value);
                if (!lead.Success || XmpDates.Shape(lead.Value, taken) is not { } shaped) continue;
                Patch(at, Encoding.ASCII.GetBytes(shaped));
            }

        return patches;
    }

    private static ulong Created(byte[] moov, ImageDates.Box header) =>
        moov[header.Body] == 1
            ? BinaryPrimitives.ReadUInt64BigEndian(moov.AsSpan(header.Body + 4))
            : BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(header.Body + 4));

    private static void SetCreated(byte[] moov, ImageDates.Box header, ulong seconds, Action<int, byte[]> patch)
    {
        if (moov[header.Body] == 1)
        {
            var b = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(b, seconds);
            patch(header.Body + 4, b);
        }
        else
        {
            var b = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(b, (uint)Math.Min(seconds, uint.MaxValue));
            patch(header.Body + 4, b);
        }
    }

    /// <summary>Where the iPhone's creation date's text is: Apple's meta (keys + ilst) in moov.</summary>
    private static (int At, int Length)? AppleCreationDate(byte[] moov, ImageDates.Box meta)
    {
        var body = meta.Body;
        if (meta.End - body >= 12 && BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(body)) == 0) body += 4; // ISO full box
        var children = ImageDates.Boxes(moov, body, meta.End);
        if (children.FirstOrDefault(b => b.Type == "keys") is not { Type: not null } keys ||
            children.FirstOrDefault(b => b.Type == "ilst") is not { Type: not null } ilst)
            return null;

        if (keys.End - keys.Body < 8) return null;
        var count = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(keys.Body + 4));
        var p = keys.Body + 8;
        uint? index = null;
        for (uint i = 1; i <= count && p + 8 <= keys.End; i++)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(p));
            if (size < 8 || p + size > keys.End) break;
            if (Encoding.UTF8.GetString(moov, p + 8, size - 8) == "com.apple.quicktime.creationdate") index = i;
            p += size;
        }
        if (index is null) return null;

        foreach (var item in ImageDates.Boxes(moov, ilst.Body, ilst.End))
        {
            if (BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(item.Body - 4)) != index) continue;
            foreach (var data in ImageDates.Boxes(moov, item.Body, item.End))
            {
                if (data.Type != "data" || data.End - data.Body < 8 + 19) continue;
                if ((BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(data.Body)) & 0xFFFFFF) != 1) continue; // UTF-8
                return (data.Body + 8, data.End - data.Body - 8);
            }
        }
        return null;
    }

    /// <summary>Where the text of each ©day is in udta.</summary>
    private static IEnumerable<(int At, int Length)> DayValues(byte[] moov, ImageDates.Box udta)
    {
        foreach (var box in ImageDates.Boxes(moov, udta.Body, udta.End))
        {
            if (box.Type == "©day" && box.End - box.Body > 4)
            {
                var length = BinaryPrimitives.ReadUInt16BigEndian(moov.AsSpan(box.Body));
                if (4 + length <= box.End - box.Body) yield return (box.Body + 4, length); // QuickTime: length, language, text
            }
            else if (box.Type == "meta" && box.End - box.Body > 12)
            {
                foreach (var ilst in ImageDates.Boxes(moov, box.Body + 4, box.End).Where(b => b.Type == "ilst"))
                    foreach (var item in ImageDates.Boxes(moov, ilst.Body, ilst.End).Where(b => b.Type == "©day"))
                        foreach (var data in ImageDates.Boxes(moov, item.Body, item.End).Where(b => b.Type == "data" && b.End - b.Body > 8))
                            yield return (data.Body + 8, data.End - data.Body - 8);
            }
        }
    }

    /// <summary>"2019-07-27T20:43:29-0600" → "2019-07-27T20:43:29-06:00" so DateTimeOffset can parse it.</summary>
    private static string FixOffset(string s) =>
        s.Length > 5 && s[^5] is '+' or '-' && char.IsDigit(s[^1]) ? s.Insert(s.Length - 2, ":") : s;

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}")]
    private static partial Regex LeadingMoment();

    [GeneratedRegex(@"^\d{4}(?:-\d{2}(?:-\d{2}(?:T\d{2}:\d{2}(?::\d{2})?)?)?)?")]
    private static partial Regex LeadingDay();
}
