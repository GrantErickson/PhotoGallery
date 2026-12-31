using System.Buffers.Binary;
using System.Text;

namespace PhotoGallery.Core.Metadata;

/// <summary>
/// Puts a date taken into a photo's bytes, changing as little as it can: the dates it has are changed in place (EXIF,
/// and XMP's copies), so the file keeps its size and everything else in it. Where it has none, a JPEG or PNG gets one
/// added (an EXIF block, or a DateTimeOriginal in the one it has); HEIC and raw files are only changed in place.
/// </summary>
internal static class ImageDates
{
    /// <summary>The file with <paramref name="taken"/> as its date, or null (and why) if it can't hold one.</summary>
    public static byte[]? WithDate(byte[] file, DateTime taken, out string? why)
    {
        why = null;
        if (file.Length > 3 && file[0] == 0xFF && file[1] == 0xD8 && file[2] == 0xFF) return Jpeg(file, taken, out why);
        if (file.AsSpan().StartsWith(PngSignature)) return Png(file, taken, out why);
        if (file.Length > 8 && (file.AsSpan().StartsWith("II*\0"u8) || file.AsSpan().StartsWith("MM\0*"u8))) return Tiff(file, taken, out why);
        if (file.Length > 12 && file.AsSpan(4, 4).SequenceEqual("ftyp"u8)) return Heif(file, taken, out why);
        why = "files of this kind can't hold a date";
        return null;
    }

    // ---- JPEG ----

    private static byte[]? Jpeg(byte[] file, DateTime taken, out string? why)
    {
        why = null;
        var found = FindJpegExif(file);
        byte[] result;
        if (found.Exif is var (start, end, tiffStart))
        {
            var tiff = file.AsSpan(tiffStart, end - tiffStart);
            var layout = ExifDates.Read(tiff);
            if (layout is null)
            {
                why = "its details can't be read";
                return null;
            }
            if (layout.HasOriginal) result = (byte[])file.Clone();
            else
            {
                var grown = ExifDates.WithOriginal(tiff, layout, taken);
                if (grown.Length + 8 > 0xFFFF)
                {
                    why = "its details have no room for a date";
                    return null;
                }
                result = [.. file.AsSpan(0, start), .. App1(grown), .. file.AsSpan(end)];
            }
        }
        else
        {
            // No EXIF: a block of its own, first (after a JFIF header, which comes first by its own rules).
            var at = found.App0End > 0 ? found.App0End : 2;
            result = [.. file.AsSpan(0, at), .. App1(ExifDates.New(taken)), .. file.AsSpan(at)];
        }

        if (FindJpegExif(result).Exif is not var (_, newEnd, newTiff) || ExifDates.Read(result.AsSpan(newTiff, newEnd - newTiff)) is not { HasOriginal: true } newLayout)
        {
            why = "its new details couldn't be read back";
            return null;
        }
        ExifDates.SetAll(result.AsSpan(newTiff, newEnd - newTiff), newLayout, taken);
        XmpDates.SetAll(result, taken);
        return result;
    }

    /// <summary>The first EXIF segment (where it starts and ends, and where its TIFF block starts), and where a leading JFIF header ends.</summary>
    private static ((int Start, int End, int Tiff)? Exif, int App0End) FindJpegExif(byte[] file)
    {
        (int, int, int)? exif = null;
        var app0End = -1;
        var pos = 2;
        while (pos + 4 <= file.Length)
        {
            if (file[pos] != 0xFF) break;
            var marker = file[pos + 1];
            if (marker == 0xFF)
            {
                pos++; // fill
                continue;
            }
            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                pos += 2;
                continue;
            }
            if (marker is 0xDA or 0xD9) break; // the picture itself, or the end
            var length = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(pos + 2));
            if (length < 2 || pos + 2 + length > file.Length) break;
            var payload = pos + 4;
            if (marker == 0xE1 && exif is null && length >= 2 + 6 + 8 && file.AsSpan(payload).StartsWith("Exif\0\0"u8))
                exif = (pos, pos + 2 + length, payload + 6);
            if (marker == 0xE0 && pos == 2) app0End = pos + 2 + length;
            pos += 2 + length;
        }
        return (exif, app0End);
    }

    private static byte[] App1(byte[] tiff)
    {
        var length = 2 + 6 + tiff.Length;
        return [0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. "Exif\0\0"u8, .. tiff];
    }

    // ---- PNG ----

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>
    /// A PNG's EXIF is its eXIf chunk (before the picture data); XMP is an iTXt chunk. Each chunk has a checksum, so a
    /// changed one is written again whole. One with no XMP gets that too: Windows (Explorer, Photos) reads a PNG's date
    /// only from there, not from its EXIF.
    /// </summary>
    private static byte[]? Png(byte[] file, DateTime taken, out string? why)
    {
        why = null;
        var output = new List<byte>(file.Length + 640);
        output.AddRange(PngSignature.ToArray());
        var pos = 8;
        // One it has is changed wherever it is (some put it after the picture data); otherwise one goes before that.
        var needsNew = !HasChunk(file, "eXIf");
        var needsXmp = !HasXmp(file);
        var exifDone = false;
        while (pos + 12 <= file.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            if (length > int.MaxValue - 12 || pos + 12 + (long)length > file.Length)
            {
                why = "it's damaged";
                return null;
            }
            var type = Encoding.ASCII.GetString(file, pos + 4, 4);
            var data = file.AsSpan(pos + 8, (int)length);
            var whole = file.AsSpan(pos, 12 + (int)length);
            pos += 12 + (int)length;

            if (type == "eXIf" && !exifDone)
            {
                exifDone = true;
                var prefix = data.StartsWith("Exif\0\0"u8) ? 6 : 0;
                var tiff = data[prefix..];
                var layout = ExifDates.Read(tiff);
                if (layout is null)
                {
                    why = "its details can't be read";
                    return null;
                }
                byte[] block;
                if (layout.HasOriginal)
                {
                    block = tiff.ToArray();
                    ExifDates.SetAll(block, layout, taken);
                }
                else block = Dated(ExifDates.WithOriginal(tiff, layout, taken), taken);
                output.AddRange(Chunk("eXIf", [.. data[..prefix], .. block]));
                continue;
            }
            if (type is "IDAT" && needsNew && !exifDone)
            {
                exifDone = true; // a new one goes before the picture data
                output.AddRange(Chunk("eXIf", ExifDates.New(taken)));
            }
            if (type is "IDAT" && needsXmp)
            {
                needsXmp = false;
                output.AddRange(Chunk("iTXt", [.. "XML:com.adobe.xmp\0\0\0\0\0"u8, .. XmpDates.New(taken)]));
            }
            if (type == "iTXt" && data.StartsWith("XML:com.adobe.xmp\0"u8) && data.Length > 19 && data[18] == 0) // not compressed
            {
                var copy = data.ToArray();
                if (XmpDates.SetAll(copy, taken) > 0)
                {
                    output.AddRange(Chunk("iTXt", copy));
                    continue;
                }
            }
            output.AddRange(whole.ToArray());
            if (type == "IEND") break;
        }
        if (!exifDone)
        {
            why = "it has no picture data";
            return null;
        }
        output.AddRange(file.AsSpan(pos).ToArray()); // anything after the end, as it was
        return [.. output];
    }

    private static bool HasChunk(byte[] file, string wanted)
    {
        var pos = 8;
        while (pos + 12 <= file.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            if (length > int.MaxValue - 12 || pos + 12 + (long)length > file.Length) return false;
            var type = Encoding.ASCII.GetString(file, pos + 4, 4);
            if (type == wanted) return true;
            if (type == "IEND") return false;
            pos += 12 + (int)length;
        }
        return false;
    }

    /// <summary>Whether it has an XMP packet (an iTXt chunk with its keyword, compressed or not).</summary>
    private static bool HasXmp(byte[] file)
    {
        var pos = 8;
        while (pos + 12 <= file.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            if (length > int.MaxValue - 12 || pos + 12 + (long)length > file.Length) return false;
            var type = Encoding.ASCII.GetString(file, pos + 4, 4);
            if (type == "iTXt" && file.AsSpan(pos + 8, (int)length).StartsWith("XML:com.adobe.xmp\0"u8)) return true;
            if (type == "IEND") return false;
            pos += 12 + (int)length;
        }
        return false;
    }

    /// <summary>A block just given a DateTimeOriginal, with its other dates set to match.</summary>
    private static byte[] Dated(byte[] tiff, DateTime taken)
    {
        if (ExifDates.Read(tiff) is { } layout) ExifDates.SetAll(tiff, layout, taken);
        return tiff;
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc32(chunk.AsSpan(4, 4 + data.Length)));
        return chunk;
    }

    private static readonly uint[] CrcTable = MakeCrcTable();

    private static uint[] MakeCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    internal static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in bytes) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    // ---- TIFF-based raw files (DNG, CR2, NEF…) ----

    /// <summary>The whole file is a TIFF block: its dates are changed in place, never added.</summary>
    private static byte[]? Tiff(byte[] file, DateTime taken, out string? why)
    {
        why = null;
        var layout = ExifDates.Read(file);
        if (layout is not { HasOriginal: true })
        {
            why = layout is null ? "its details can't be read" : "it has no date taken to change";
            return null;
        }
        var result = (byte[])file.Clone();
        ExifDates.SetAll(result, layout, taken);
        XmpDates.SetAll(result, taken);
        return result;
    }

    // ---- HEIC / HEIF ----

    /// <summary>
    /// HEIC keeps EXIF as an item (its place in the file listed in the meta box's iloc): its dates are changed in place,
    /// never added, as anything bigger would mean moving the picture's data and every offset to it.
    /// </summary>
    private static byte[]? Heif(byte[] file, DateTime taken, out string? why)
    {
        why = null;
        if (FindExifItem(file) is not var (at, length))
        {
            why = "it has no date taken to change";
            return null;
        }
        if (length < 4 + 8)
        {
            why = "its details can't be read";
            return null;
        }
        var headerOffset = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan((int)at));
        if (headerOffset > length - 4 - 8)
        {
            why = "its details can't be read";
            return null;
        }
        var tiffStart = (int)(at + 4 + headerOffset);
        var tiffLength = (int)(length - 4 - headerOffset);
        var layout = ExifDates.Read(file.AsSpan(tiffStart, tiffLength));
        if (layout is not { HasOriginal: true })
        {
            why = layout is null ? "its details can't be read" : "it has no date taken to change";
            return null;
        }
        var result = (byte[])file.Clone();
        ExifDates.SetAll(result.AsSpan(tiffStart, tiffLength), layout, taken);
        XmpDates.SetAll(result, taken);
        return result;
    }

    /// <summary>Where the Exif item's bytes are in the file: one extent, stored in the file (not in the meta box).</summary>
    internal static (long At, long Length)? FindExifItem(byte[] file)
    {
        if (Boxes(file, 0, file.Length).FirstOrDefault(b => b.Type == "meta") is not { Type: not null } meta) return null;
        var children = Boxes(file, meta.Body + 4, meta.End); // a full box: version and flags first
        if (children.FirstOrDefault(b => b.Type == "iinf") is not { Type: not null } iinf ||
            children.FirstOrDefault(b => b.Type == "iloc") is not { Type: not null } iloc)
            return null;

        uint? exifId = null;
        var v = file[iinf.Body];
        var entries = v == 0 ? iinf.Body + 4 + 2 : iinf.Body + 4 + 4;
        foreach (var infe in Boxes(file, entries, iinf.End))
        {
            if (infe.Type != "infe" || infe.End - infe.Body < 12) continue;
            var version = file[infe.Body];
            if (version < 2) continue;
            var p = infe.Body + 4;
            uint id;
            if (version == 2)
            {
                id = BinaryPrimitives.ReadUInt16BigEndian(file.AsSpan(p));
                p += 2;
            }
            else
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(p));
                p += 4;
            }
            p += 2; // protection index
            if (p + 4 <= infe.End && file.AsSpan(p, 4).SequenceEqual("Exif"u8))
            {
                exifId = id;
                break;
            }
        }
        if (exifId is null) return null;

        var span = file.AsSpan(iloc.Body, iloc.End - iloc.Body);
        var ilocVersion = span[0];
        if (ilocVersion > 2 || span.Length < 8) return null;
        var offsetSize = span[4] >> 4;
        var lengthSize = span[4] & 0xF;
        var baseOffsetSize = span[5] >> 4;
        var indexSize = ilocVersion is 1 or 2 ? span[5] & 0xF : 0;
        var q = 6;
        long count;
        if (ilocVersion < 2)
        {
            count = BinaryPrimitives.ReadUInt16BigEndian(span[q..]);
            q += 2;
        }
        else
        {
            count = BinaryPrimitives.ReadUInt32BigEndian(span[q..]);
            q += 4;
        }
        var itemHeader = (ilocVersion < 2 ? 2 : 4) + (ilocVersion is 1 or 2 ? 2 : 0) + 2 + baseOffsetSize + 2;
        for (var i = 0; i < count; i++)
        {
            if (q + itemHeader > span.Length) return null;
            uint id;
            if (ilocVersion < 2)
            {
                id = BinaryPrimitives.ReadUInt16BigEndian(span[q..]);
                q += 2;
            }
            else
            {
                id = BinaryPrimitives.ReadUInt32BigEndian(span[q..]);
                q += 4;
            }
            var method = 0;
            if (ilocVersion is 1 or 2)
            {
                method = BinaryPrimitives.ReadUInt16BigEndian(span[q..]) & 0xF;
                q += 2;
            }
            q += 2; // data reference index
            var baseOffset = ReadSized(span, ref q, baseOffsetSize);
            var extents = BinaryPrimitives.ReadUInt16BigEndian(span[q..]);
            q += 2;
            long first = -1, firstLength = 0;
            for (var e = 0; e < extents; e++)
            {
                if (q + indexSize + offsetSize + lengthSize > span.Length) return null;
                ReadSized(span, ref q, indexSize);
                var offset = ReadSized(span, ref q, offsetSize);
                var len = ReadSized(span, ref q, lengthSize);
                if (e == 0) (first, firstLength) = (offset, len);
            }
            if (id != exifId) continue;
            if (method != 0 || extents != 1 || baseOffset is < 0 || first < 0) return null;
            var at = baseOffset + first;
            return at >= 0 && firstLength > 0 && at + firstLength <= file.Length ? (at, firstLength) : null;
        }
        return null;
    }

    private static long ReadSized(ReadOnlySpan<byte> span, ref int q, int size)
    {
        long value = size switch
        {
            0 => 0,
            4 => BinaryPrimitives.ReadUInt32BigEndian(span[q..]),
            8 => (long)BinaryPrimitives.ReadUInt64BigEndian(span[q..]),
            _ => -1,
        };
        q += size;
        return value;
    }

    internal readonly record struct Box(string? Type, int Body, int End);

    /// <summary>The boxes between <paramref name="from"/> and <paramref name="to"/>: each one's type, where its contents start, and its end.</summary>
    internal static List<Box> Boxes(byte[] file, int from, int to)
    {
        var list = new List<Box>();
        var pos = from;
        while (pos + 8 <= to)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(pos));
            var header = 8;
            if (size == 1)
            {
                if (pos + 16 > to) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(file.AsSpan(pos + 8));
                header = 16;
            }
            else if (size == 0) size = to - pos;
            if (size < header || pos + size > to) break;
            list.Add(new Box(Encoding.Latin1.GetString(file, pos + 4, 4), pos + header, (int)(pos + size)));
            pos += (int)size;
        }
        return list;
    }
}
