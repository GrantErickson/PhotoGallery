using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PhotoGallery.Core.Metadata;

/// <summary>
/// The dates in an EXIF (TIFF) block, each "yyyy:MM:dd HH:mm:ss": when the photo was taken (DateTimeOriginal, the one
/// the library, Windows and OneDrive go by), digitised (DateTimeDigitized) and last changed (IFD0 DateTime). Changing
/// them is done in place, so nothing else in the block moves. Adding DateTimeOriginal appends a new copy of the
/// directory it belongs in and points to that instead: the rest (maker notes, which keep their own offsets into the
/// block, a thumbnail) stays where it was.
/// </summary>
internal static class ExifDates
{
    public const ushort ModifyDate = 0x0132, ExifPointer = 0x8769, DateTimeOriginal = 0x9003, DateTimeDigitized = 0x9004;
    private const ushort Ascii = 2, Long = 4, IfdType = 13;

    /// <summary>A date field: its tag, where its characters are in the block, and how many there are.</summary>
    internal readonly record struct Field(ushort Tag, int Offset, int Count);

    internal sealed class Layout
    {
        public required bool BigEndian { get; init; }
        public required int Ifd0 { get; init; }
        /// <summary>Where IFD0's entry pointing to the Exif directory keeps its value; -1 without one.</summary>
        public int ExifPointerAt { get; set; } = -1;
        public int ExifIfd { get; set; } = -1;
        public List<Field> Dates { get; } = [];
        public bool HasOriginal => Dates.Any(d => d.Tag == DateTimeOriginal);
    }

    /// <summary>The way EXIF writes a moment.</summary>
    public static string Format(DateTime taken) => taken.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>The block's layout, or null if it isn't a TIFF block that can be read safely.</summary>
    public static Layout? Read(ReadOnlySpan<byte> tiff)
    {
        if (tiff.Length < 8) return null;
        bool big;
        if (tiff[0] == 'I' && tiff[1] == 'I') big = false;
        else if (tiff[0] == 'M' && tiff[1] == 'M') big = true;
        else return null;
        if (U16(tiff, 2, big) != 42) return null;
        var ifd0 = Offset(U32(tiff, 4, big));
        if (!Fits(tiff, ifd0, big)) return null;

        var layout = new Layout { BigEndian = big, Ifd0 = ifd0 };
        foreach (var entry in Entries(tiff, ifd0, big))
        {
            var tag = U16(tiff, entry, big);
            var type = U16(tiff, entry + 2, big);
            if (tag == ModifyDate) AddDate(tiff, layout, entry, tag);
            else if (tag == ExifPointer && type is Long or IfdType && U32(tiff, entry + 4, big) == 1)
            {
                var exif = Offset(U32(tiff, entry + 8, big));
                if (!Fits(tiff, exif, big)) return null; // a pointer to nowhere: not a block to change
                layout.ExifPointerAt = entry + 8;
                layout.ExifIfd = exif;
            }
        }
        if (layout.ExifIfd >= 0)
            foreach (var entry in Entries(tiff, layout.ExifIfd, big))
            {
                var tag = U16(tiff, entry, big);
                if (tag is DateTimeOriginal or DateTimeDigitized) AddDate(tiff, layout, entry, tag);
            }
        return layout;
    }

    /// <summary>
    /// Notes a date field whose characters are where its entry says and look like a date (or a blank one, as cameras
    /// without a clock write): anything else is left alone.
    /// </summary>
    private static void AddDate(ReadOnlySpan<byte> tiff, Layout layout, int entry, ushort tag)
    {
        var big = layout.BigEndian;
        if (U16(tiff, entry + 2, big) != Ascii) return;
        var count = U32(tiff, entry + 4, big);
        if (count is < 19 or > 64) return;
        var at = Offset(U32(tiff, entry + 8, big)); // always out of line: more than four characters
        if (at < 8 || at + (long)count > tiff.Length) return;
        foreach (var c in tiff.Slice(at, 19))
            if (c is not ((>= (byte)'0' and <= (byte)'9') or (byte)':' or (byte)' ' or 0)) return;
        if (layout.Dates.Any(d => d.Offset == at)) return; // two entries sharing one value: changed once
        layout.Dates.Add(new Field(tag, at, (int)count));
    }

    /// <summary>Writes <paramref name="taken"/> into every date field of the block (in place).</summary>
    public static void SetAll(Span<byte> tiff, Layout layout, DateTime taken)
    {
        var text = Encoding.ASCII.GetBytes(Format(taken));
        foreach (var field in layout.Dates)
        {
            text.CopyTo(tiff[field.Offset..]);
            if (field.Count >= 20) tiff[field.Offset + 19] = 0;
        }
    }

    /// <summary>
    /// The block with a DateTimeOriginal of <paramref name="taken"/> added (it has none): a new Exif directory, the old
    /// one's entries and the new one, at the end, and IFD0 pointing to it (a new IFD0 too, when it had no Exif
    /// directory). Everything already there keeps its place.
    /// </summary>
    public static byte[] WithOriginal(ReadOnlySpan<byte> tiff, Layout layout, DateTime taken)
    {
        var big = layout.BigEndian;
        var output = new List<byte>(tiff.Length + 128);
        output.AddRange(tiff.ToArray());
        if (output.Count % 2 == 1) output.Add(0); // directories start on a word boundary

        // One it had that isn't a readable date gives way to the new one.
        var exifEntries = layout.ExifIfd >= 0 ? EntryBytes(tiff, layout.ExifIfd, big).Where(e => Tag(e, big) != DateTimeOriginal).ToList() : [];
        var exifNext = layout.ExifIfd >= 0 ? NextIfd(tiff, layout.ExifIfd, big) : 0u;
        var exifAt = output.Count;
        var valueAt = exifAt + 2 + (exifEntries.Count + 1) * 12 + 4;
        exifEntries.Add(Entry(DateTimeOriginal, Ascii, 20, (uint)valueAt, big));
        WriteIfd(output, exifEntries, exifNext, big);
        output.AddRange(Encoding.ASCII.GetBytes(Format(taken)));
        output.Add(0);

        var bytes = output.ToArray();
        if (layout.ExifPointerAt >= 0)
        {
            WriteU32(bytes, layout.ExifPointerAt, (uint)exifAt, big);
            return bytes;
        }

        // No Exif directory: a copy of IFD0 that points to the new one, and the header pointing to that copy.
        output = [.. bytes];
        if (output.Count % 2 == 1) output.Add(0);
        var ifd0Entries = EntryBytes(tiff, layout.Ifd0, big).Where(e => Tag(e, big) != ExifPointer).ToList();
        ifd0Entries.Add(Entry(ExifPointer, Long, 1, (uint)exifAt, big));
        var ifd0At = output.Count;
        WriteIfd(output, ifd0Entries, NextIfd(tiff, layout.Ifd0, big), big);
        bytes = output.ToArray();
        WriteU32(bytes, 4, (uint)ifd0At, big);
        return bytes;
    }

    /// <summary>A block holding only a DateTimeOriginal, for a photo with no EXIF at all.</summary>
    public static byte[] New(DateTime taken)
    {
        var output = new List<byte>(64) { (byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0 };
        WriteIfd(output, [Entry(ExifPointer, Long, 1, 26, big: false)], 0, big: false);         // IFD0 at 8, 18 bytes
        WriteIfd(output, [Entry(DateTimeOriginal, Ascii, 20, 44, big: false)], 0, big: false);  // the Exif IFD at 26
        output.AddRange(Encoding.ASCII.GetBytes(Format(taken)));                                 // its value at 44
        output.Add(0);
        return [.. output];
    }

    private static void WriteIfd(List<byte> output, List<byte[]> entries, uint next, bool big)
    {
        var b = new byte[4];
        WriteU16(b, 0, (ushort)entries.Count, big);
        output.AddRange(b.AsSpan(0, 2).ToArray());
        // Entries go in tag order (readers may stop at the first out of order).
        foreach (var entry in entries.OrderBy(e => Tag(e, big)))
            output.AddRange(entry);
        WriteU32(b, 0, next, big);
        output.AddRange(b);
    }

    private static ushort Tag(byte[] entry, bool big) => U16(entry, 0, big);

    private static byte[] Entry(ushort tag, ushort type, uint count, uint value, bool big)
    {
        var e = new byte[12];
        WriteU16(e, 0, tag, big);
        WriteU16(e, 2, type, big);
        WriteU32(e, 4, count, big);
        WriteU32(e, 8, value, big);
        return e;
    }

    /// <summary>A directory's entries as they are (12 bytes each), values in line or offsets into the block alike.</summary>
    private static List<byte[]> EntryBytes(ReadOnlySpan<byte> tiff, int ifd, bool big)
    {
        var list = new List<byte[]>();
        foreach (var entry in Entries(tiff, ifd, big)) list.Add(tiff.Slice(entry, 12).ToArray());
        return list;
    }

    private static List<int> Entries(ReadOnlySpan<byte> tiff, int ifd, bool big)
    {
        var count = U16(tiff, ifd, big);
        var list = new List<int>(count);
        for (var i = 0; i < count; i++) list.Add(ifd + 2 + i * 12);
        return list;
    }

    private static uint NextIfd(ReadOnlySpan<byte> tiff, int ifd, bool big) => U32(tiff, ifd + 2 + U16(tiff, ifd, big) * 12, big);

    /// <summary>A directory that's wholly inside the block (its entries and the pointer after them).</summary>
    private static bool Fits(ReadOnlySpan<byte> tiff, int ifd, bool big) =>
        ifd >= 8 && ifd + 2 <= tiff.Length && ifd + 2 + U16(tiff, ifd, big) * 12 + 4 <= tiff.Length && U16(tiff, ifd, big) <= 1000;

    private static int Offset(uint value) => value > int.MaxValue ? -1 : (int)value;

    private static ushort U16(ReadOnlySpan<byte> b, int at, bool big) =>
        big ? BinaryPrimitives.ReadUInt16BigEndian(b[at..]) : BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);

    private static uint U32(ReadOnlySpan<byte> b, int at, bool big) =>
        big ? BinaryPrimitives.ReadUInt32BigEndian(b[at..]) : BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);

    private static void WriteU16(Span<byte> b, int at, ushort v, bool big)
    {
        if (big) BinaryPrimitives.WriteUInt16BigEndian(b[at..], v);
        else BinaryPrimitives.WriteUInt16LittleEndian(b[at..], v);
    }

    private static void WriteU32(Span<byte> b, int at, uint v, bool big)
    {
        if (big) BinaryPrimitives.WriteUInt32BigEndian(b[at..], v);
        else BinaryPrimitives.WriteUInt32LittleEndian(b[at..], v);
    }
}
