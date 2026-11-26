using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace PhotoGallery.Core.Metadata;

/// <summary>
/// Writes the few things an exported MP4 needs that the Windows encoder doesn't: capture time (mvhd), rotation
/// (the video track's tkhd matrix — lossless, honoured by players the same way phone videos are) and location
/// (udta/©xyz). Times and the matrix are patched in place; the location is appended, which is only done when
/// <c>moov</c> is the last box so no media offsets move.
/// </summary>
public static class Mp4Metadata
{
    private static readonly DateTime Epoch1904 = new(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    public static void Patch(string path, DateTime? createdUtc, int rotationDegrees, (double Latitude, double Longitude)? location)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (QuickTimeReader.FindTopLevel(file, "moov") is not var (bodyOffset, bodyLength)) throw new InvalidDataException("No moov box.");
        var headerOffset = bodyOffset - 8;
        var moov = new byte[bodyLength];
        file.Seek(bodyOffset, SeekOrigin.Begin);
        file.ReadExactly(moov);

        foreach (var (type, start, end) in Children(moov, 0, moov.Length))
        {
            if (type == "mvhd" && createdUtc is { } created) SetTimes(moov, start, created);
            if (type == "trak" && rotationDegrees % 360 != 0) SetVideoRotation(moov, start, end, rotationDegrees);
        }
        file.Seek(bodyOffset, SeekOrigin.Begin);
        file.Write(moov);

        var moovIsLast = bodyOffset + bodyLength == file.Length;
        if (location is { } gps && moovIsLast && BinaryPrimitives.ReadUInt32BigEndian(ReadAt(file, headerOffset, 4)) == bodyLength + 8)
        {
            var xyz = XyzBox(gps.Latitude, gps.Longitude);
            var udta = Box("udta", xyz);
            file.Seek(0, SeekOrigin.End);
            file.Write(udta);
            Span<byte> size = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(size, (uint)(bodyLength + 8 + udta.Length));
            file.Seek(headerOffset, SeekOrigin.Begin);
            file.Write(size);
        }
    }

    /// <summary>
    /// Gives <paramref name="copy"/> (a re-encode of <paramref name="original"/>) the original's movie-level metadata byte for
    /// byte: moov's meta (a phone's QuickTime keys: date, place, camera…) and udta (©xyz and the like) replace whatever the
    /// encoder wrote there, which wouldn't be where or how the camera put it. The copy's moov must be its last box (FFmpeg's
    /// layout without faststart), so no media offsets move. Throws if either file's moov can't be taken apart cleanly.
    /// </summary>
    public static void CopyMovieMetadata(string original, string copy)
    {
        byte[] kept;
        (ulong Created, ulong Modified)? times;
        using (var source = new FileStream(original, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            var moov = ReadMoov(source, out _, out _);
            var children = WholeChildren(moov);
            kept = [.. children.Where(c => c.Type is "meta" or "udta").SelectMany(c => moov[c.Start..c.End])];
            times = MovieTimes(moov, children);
        }

        using var target = new FileStream(copy, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var body = ReadMoov(target, out var headerOffset, out var bodyOffset);
        if (bodyOffset + body.Length != target.Length) throw new InvalidDataException("The copy's moov box isn't at its end.");
        var copyChildren = WholeChildren(body);
        // The movie's own creation and modification times too (FFmpeg drops ones it takes for unset, like 1970-01-01).
        if (times is { } t && copyChildren.FirstOrDefault(c => c.Type == "mvhd") is { Type: not null } mvhd)
            SetMovieTimes(body, mvhd, t.Created, t.Modified);
        byte[] others = [.. copyChildren.Where(c => c.Type is not ("meta" or "udta")).SelectMany(c => body[c.Start..c.End])];
        var moovBox = Box("moov", [.. others, .. kept]);
        target.SetLength(headerOffset);
        target.Seek(headerOffset, SeekOrigin.Begin);
        target.Write(moovBox);
        target.Flush(flushToDisk: true);
    }

    /// <summary>mvhd's creation and modification times (seconds since 1904), as stored.</summary>
    private static (ulong, ulong)? MovieTimes(byte[] moov, List<(string Type, int Start, int End)> children)
    {
        if (children.FirstOrDefault(c => c.Type == "mvhd") is not { Type: not null } mvhd) return null;
        var body = mvhd.Start + 8;
        if (moov[body] == 1)
            return body + 20 <= mvhd.End
                ? (BinaryPrimitives.ReadUInt64BigEndian(moov.AsSpan(body + 4)), BinaryPrimitives.ReadUInt64BigEndian(moov.AsSpan(body + 12)))
                : null;
        return body + 12 <= mvhd.End
            ? (BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(body + 4)), BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(body + 8)))
            : null;
    }

    private static void SetMovieTimes(byte[] moov, (string Type, int Start, int End) mvhd, ulong created, ulong modified)
    {
        var body = mvhd.Start + 8;
        if (moov[body] == 1 && body + 20 <= mvhd.End)
        {
            BinaryPrimitives.WriteUInt64BigEndian(moov.AsSpan(body + 4), created);
            BinaryPrimitives.WriteUInt64BigEndian(moov.AsSpan(body + 12), modified);
        }
        else if (moov[body] == 0 && body + 12 <= mvhd.End && created <= uint.MaxValue && modified <= uint.MaxValue)
        {
            BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(body + 4), (uint)created);
            BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(body + 8), (uint)modified);
        }
    }

    /// <summary>The moov box's body, and where its header and body start.</summary>
    private static byte[] ReadMoov(FileStream file, out long headerOffset, out long bodyOffset)
    {
        if (QuickTimeReader.FindTopLevel(file, "moov") is not var (offset, length)) throw new InvalidDataException("No moov box.");
        if (length > 256L * 1024 * 1024) throw new InvalidDataException("The moov box is implausibly large.");
        // An 8-byte header, or a 16-byte one with a 64-bit size.
        headerOffset = Encoding.Latin1.GetString(ReadAt(file, offset - 4, 4)) == "moov" ? offset - 8 : offset - 16;
        bodyOffset = offset;
        return ReadAt(file, offset, (int)length);
    }

    /// <summary>Every child box, which must fill the parent exactly (anything else and the box is left alone).</summary>
    private static List<(string Type, int Start, int End)> WholeChildren(byte[] body)
    {
        var list = new List<(string, int, int)>();
        var pos = 0;
        while (pos < body.Length)
        {
            if (pos + 8 > body.Length) throw new InvalidDataException("A box ends partway through a header.");
            long size = BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(pos));
            var header = 8;
            if (size == 1)
            {
                if (pos + 16 > body.Length) throw new InvalidDataException("A box ends partway through a header.");
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(body.AsSpan(pos + 8));
                header = 16;
            }
            else if (size == 0)
            {
                size = body.Length - pos;
            }
            if (size < header || pos + size > body.Length) throw new InvalidDataException("A box's size doesn't fit its parent.");
            list.Add((Encoding.Latin1.GetString(body, pos + 4, 4), pos, (int)(pos + size)));
            pos += (int)size;
        }
        return list;
    }

    private static void SetTimes(byte[] moov, int body, DateTime createdUtc)
    {
        var seconds = (ulong)Math.Max(0, (createdUtc.ToUniversalTime() - Epoch1904).TotalSeconds);
        if (moov[body] == 1)
        {
            BinaryPrimitives.WriteUInt64BigEndian(moov.AsSpan(body + 4), seconds);  // creation
            BinaryPrimitives.WriteUInt64BigEndian(moov.AsSpan(body + 12), seconds); // modification
        }
        else
        {
            BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(body + 4), (uint)seconds);
            BinaryPrimitives.WriteUInt32BigEndian(moov.AsSpan(body + 8), (uint)seconds);
        }
    }

    /// <summary>Sets the display matrix of the trak's tkhd if it's a video track (non-zero size).</summary>
    private static void SetVideoRotation(byte[] moov, int trakStart, int trakEnd, int degrees)
    {
        foreach (var (type, start, end) in Children(moov, trakStart, trakEnd))
        {
            if (type != "tkhd") continue;
            var v1 = moov[start] == 1;
            var matrix = start + (v1 ? 52 : 40);
            var sizeAt = start + (v1 ? 88 : 76);
            if (sizeAt + 8 > end) return;
            var width = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(sizeAt)) >> 16;
            var height = BinaryPrimitives.ReadUInt32BigEndian(moov.AsSpan(sizeAt + 4)) >> 16;
            if (width == 0 || height == 0) return; // audio or metadata track
            const int One = 0x10000;
            int[] values = (((degrees % 360) + 360) % 360) switch
            {
                90 => [0, One, 0, -One, 0, 0, (int)(height << 16), 0, 0x40000000],
                180 => [-One, 0, 0, 0, -One, 0, (int)(width << 16), (int)(height << 16), 0x40000000],
                270 => [0, -One, 0, One, 0, 0, 0, (int)(width << 16), 0x40000000],
                _ => [One, 0, 0, 0, One, 0, 0, 0, 0x40000000],
            };
            for (var i = 0; i < 9; i++) BinaryPrimitives.WriteInt32BigEndian(moov.AsSpan(matrix + i * 4), values[i]);
            return;
        }
    }

    /// <summary>©xyz as QuickTime and phones write it: [u16 length][u16 language]["+47.6344-117.2687/"].</summary>
    private static byte[] XyzBox(double latitude, double longitude)
    {
        var text = Encoding.ASCII.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{latitude:+00.0000;-00.0000}{longitude:+000.0000;-000.0000}/"));
        var body = new byte[4 + text.Length];
        BinaryPrimitives.WriteUInt16BigEndian(body, (ushort)text.Length);
        BinaryPrimitives.WriteUInt16BigEndian(body.AsSpan(2), 0x15C7); // "und" packed language
        text.CopyTo(body, 4);
        return Box("©xyz", body);
    }

    private static byte[] Box(string type, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.Latin1.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static IEnumerable<(string Type, int BodyStart, int End)> Children(byte[] data, int start, int end)
    {
        var pos = start;
        while (pos + 8 <= end)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            if (size < 8 || pos + size > end) yield break;
            yield return (Encoding.Latin1.GetString(data, pos + 4, 4), pos + 8, pos + size);
            pos += size;
        }
    }

    private static byte[] ReadAt(Stream stream, long offset, int count)
    {
        var buffer = new byte[count];
        stream.Seek(offset, SeekOrigin.Begin);
        stream.ReadExactly(buffer);
        return buffer;
    }
}
