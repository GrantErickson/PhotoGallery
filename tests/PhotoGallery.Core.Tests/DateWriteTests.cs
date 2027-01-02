using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using Dapper;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Indexing;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Metadata;
using static PhotoGallery.Core.Tests.Mp4Builder;

namespace PhotoGallery.Core.Tests;

/// <summary>Dates changed by hand: kept in the library whatever the files say, and written into the files, changing nothing else.</summary>
public sealed class DateWriteTests : IDisposable
{
    private static readonly DateTime Was = new(2004, 6, 3, 10, 12, 0);
    private static readonly DateTime Now = new(2011, 9, 24, 15, 30, 45);

    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pg-datewrite-{Guid.NewGuid():N}");
    private readonly string _library;
    private readonly GalleryDatabase _database;
    private readonly MediaRepository _media;
    private readonly DateRepository _dates;

    public DateWriteTests()
    {
        _library = Path.Combine(_dir, "Pictures");
        Directory.CreateDirectory(_library);
        _database = new GalleryDatabase(Path.Combine(_dir, "gallery.db"));
        _database.Migrate();
        _media = new MediaRepository(_database);
        _dates = new DateRepository(_database);
    }

    public void Dispose()
    {
        _database.CloseConnections(); // only this test's database: other test classes run at the same time
        Directory.Delete(_dir, recursive: true);
    }

    // ---------- Building files ----------

    private sealed class Tiff(bool big)
    {
        private readonly List<byte> _bytes = [];
        public int Count => _bytes.Count;
        public void U16(int v) { if (big) { _bytes.Add((byte)(v >> 8)); _bytes.Add((byte)v); } else { _bytes.Add((byte)v); _bytes.Add((byte)(v >> 8)); } }
        public void U32(long v) { if (big) { U16((int)(v >> 16) & 0xFFFF); U16((int)v & 0xFFFF); } else { U16((int)v & 0xFFFF); U16((int)(v >> 16) & 0xFFFF); } }
        public void Bytes(byte[] b) => _bytes.AddRange(b);
        public void Header() { Bytes(big ? "MM"u8.ToArray() : "II"u8.ToArray()); U16(42); U32(8); }
        public void Entry(int tag, int type, long count, long value) { U16(tag); U16(type); U32(count); U32(value); }
        public byte[] ToArray() => [.. _bytes];
    }

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s + "\0");
    private static byte[] ExifDate(DateTime d) => Ascii(d.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture));

    /// <summary>EXIF with a DateTimeOriginal (and IFD0 DateTime and a Make).</summary>
    private static byte[] ExifWithOriginal(DateTime taken, bool big = false)
    {
        var t = new Tiff(big);
        t.Header();
        // IFD0 at 8: Make, DateTime, the Exif pointer (3 entries: 2 + 36 + 4 = 42 bytes, to 50)
        t.U16(3);
        t.Entry(0x010F, 2, 6, 50);          // Make "Canon" at 50
        t.Entry(0x0132, 2, 20, 56);         // DateTime at 56
        t.Entry(0x8769, 4, 1, 76);          // the Exif IFD at 76
        t.U32(0);
        t.Bytes(Ascii("Canon"));            // 50..56
        t.Bytes(ExifDate(taken));           // 56..76
        t.U16(1);                           // the Exif IFD at 76: DateTimeOriginal (2 + 12 + 4 = 18, to 94)
        t.Entry(0x9003, 2, 20, 94);
        t.U32(0);
        t.Bytes(ExifDate(taken));           // 94..114
        return t.ToArray();
    }

    private static byte[] Jpeg(params byte[][] segments) => [0xFF, 0xD8, .. segments.SelectMany(s => s), 0xFF, 0xD9];

    private static byte[] Segment(byte marker, byte[] payload)
    {
        var length = payload.Length + 2;
        return [0xFF, marker, (byte)(length >> 8), (byte)length, .. payload];
    }

    private static byte[] App1Exif(byte[] tiff) => Segment(0xE1, [.. "Exif\0\0"u8.ToArray(), .. tiff]);
    private static readonly byte[] Jfif = Segment(0xE0, [.. "JFIF\0"u8.ToArray(), 1, 1, 0, 0, 1, 0, 1, 0, 0]);

    private static MediaMetadata ReadPhoto(byte[] bytes, string name = "photo.jpg")
    {
        using var stream = new MemoryStream(bytes);
        return MediaMetadataReader.Read(stream, name, MediaKind.Photo);
    }

    private static byte[] WithDate(byte[] file, DateTime taken)
    {
        var result = ImageDates.WithDate(file, taken, out var why);
        Assert.True(result is not null, why);
        return result;
    }

    // ---------- JPEG ----------

    [Fact]
    public void A_date_a_jpeg_has_is_changed_where_it_is()
    {
        var before = Jpeg(App1Exif(ExifWithOriginal(Was)));

        var after = WithDate(before, Now);

        Assert.Equal(before.Length, after.Length);
        var read = ReadPhoto(after);
        Assert.Equal((Now, DateSource.Exif, "Canon"), (read.Taken, read.DateSource, read.Make));
        // Only the two dates' characters changed (IFD0's DateTime as well as DateTimeOriginal).
        var changed = DateFileWriter.Differences(before, after);
        Assert.Equal(2, changed.Count);
        Assert.All(changed, c => Assert.True(c.New.Length <= 19));
    }

    [Fact]
    public void A_jpeg_without_exif_gets_it_after_its_jfif_header()
    {
        var before = Jpeg(Jfif);

        var after = WithDate(before, Now);

        Assert.Equal(Now, ReadPhoto(after).Taken);
        Assert.Equal(DateSource.Exif, ReadPhoto(after).DateSource);
        Assert.Equal(Jfif, after[2..(2 + Jfif.Length)]); // JFIF still first
        Assert.Equal([0xFF, 0xE1], after[(2 + Jfif.Length)..(4 + Jfif.Length)]);
    }

    [Fact]
    public void Exif_without_an_exif_directory_gets_one_and_keeps_the_rest_where_it_was()
    {
        var t = new Tiff(big: false);
        t.Header();
        t.U16(2);                          // IFD0 at 8: Make and DateTime (2 + 24 + 4 = 30, to 38)
        t.Entry(0x010F, 2, 6, 38);
        t.Entry(0x0132, 2, 20, 44);
        t.U32(0);
        t.Bytes(Ascii("Canon"));           // 38..44
        t.Bytes(ExifDate(Was));            // 44..64
        var tiff = t.ToArray();
        var before = Jpeg(App1Exif(tiff));

        var after = WithDate(before, Now);

        var read = ReadPhoto(after);
        Assert.Equal((Now, DateSource.Exif, "Canon"), (read.Taken, read.DateSource, read.Make));
        // What was there is still there, byte for byte, but for IFD0's DateTime (set to match) and the header's pointer.
        var start = 2 + 4 + 6;
        var old = before.AsSpan(start, tiff.Length).ToArray();
        var now = after.AsSpan(start, tiff.Length).ToArray();
        Assert.Equal(old[38..44], now[38..44]);
        Assert.Equal(ExifDate(Now)[..19], now[44..63]);
    }

    [Fact]
    public void A_big_endian_exif_with_only_a_digitized_date_gets_an_original_and_its_maker_note_stays_put()
    {
        var t = new Tiff(big: true);
        t.Header();
        t.U16(1);                          // IFD0 at 8: the Exif pointer (2 + 12 + 4, to 26)
        t.Entry(0x8769, 4, 1, 26);
        t.U32(0);
        t.U16(2);                          // the Exif IFD at 26: DateTimeDigitized and a maker note (2 + 24 + 4, to 56)
        t.Entry(0x9004, 2, 20, 56);
        t.Entry(0x927C, 7, 8, 76);
        t.U32(0);
        t.Bytes(ExifDate(Was));            // 56..76
        byte[] makerNote = [1, 2, 3, 4, 5, 6, 7, 8];
        t.Bytes(makerNote);                // 76..84
        var tiff = t.ToArray();

        var after = WithDate(Jpeg(App1Exif(tiff)), Now);

        Assert.Equal(Now, ReadPhoto(after).Taken);
        var start = 2 + 4 + 6;
        Assert.Equal(makerNote, after[(start + 76)..(start + 84)]);
        Assert.Equal(ExifDate(Now)[..19], after[(start + 56)..(start + 75)]); // the digitized date set to match
    }

    [Fact]
    public void Xmp_dates_change_in_the_form_they_were_written_in()
    {
        var xmp = """
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF><rdf:Description xmp:CreateDate="2004-06-03T10:12:00-07:00"
              xmp:ModifyDate="2019-01-01T00:00:00" exif:DateTimeOriginal="2004-06-03T10:12:00.25">
              <photoshop:DateCreated>2004-06-03</photoshop:DateCreated></rdf:Description></rdf:RDF></x:xmpmeta>
            """;
        var before = Jpeg(App1Exif(ExifWithOriginal(Was)), Segment(0xE1, [.. "http://ns.adobe.com/xap/1.0/\0"u8.ToArray(), .. Encoding.UTF8.GetBytes(xmp)]));

        var after = Encoding.Latin1.GetString(WithDate(before, Now));

        Assert.Contains("xmp:CreateDate=\"2011-09-24T15:30:45-07:00\"", after);
        Assert.Contains("exif:DateTimeOriginal=\"2011-09-24T15:30:45.25\"", after);
        Assert.Contains("<photoshop:DateCreated>2011-09-24</photoshop:DateCreated>", after);
        Assert.Contains("xmp:ModifyDate=\"2019-01-01T00:00:00\"", after); // not when it was taken
    }

    // ---------- PNG ----------

    private static byte[] PngChunk(string type, byte[] data)
    {
        var chunk = new byte[12 + data.Length];
        BinaryPrimitives.WriteUInt32BigEndian(chunk, (uint)data.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
        data.CopyTo(chunk, 8);
        BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), ImageDates.Crc32(chunk.AsSpan(4, 4 + data.Length)));
        return chunk;
    }

    private static byte[] Png(params byte[][] extra)
    {
        byte[] ihdr = [0, 0, 0, 2, 0, 0, 0, 3, 8, 0, 0, 0, 0]; // 2 × 3, greyscale
        return [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, .. PngChunk("IHDR", ihdr), .. extra.SelectMany(e => e),
                .. PngChunk("IDAT", [0x78, 0x9C, 1, 2, 3]), .. PngChunk("IEND", [])];
    }

    /// <summary>Each chunk's checksum is right.</summary>
    private static void AssertChunksSound(byte[] png)
    {
        var pos = 8;
        while (pos + 12 <= png.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos));
            Assert.Equal(ImageDates.Crc32(png.AsSpan(pos + 4, 4 + length)), BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(pos + 8 + length)));
            pos += 12 + length;
        }
        Assert.Equal(png.Length, pos);
    }

    [Fact]
    public void A_png_without_exif_gets_it_before_its_picture()
    {
        var after = WithDate(Png(), Now);

        AssertChunksSound(after);
        var read = ReadPhoto(after, "screen.png");
        Assert.Equal((Now, DateSource.Exif, 2, 3), (read.Taken, read.DateSource, read.Width, read.Height));
        Assert.True(after.AsSpan().IndexOf("eXIf"u8) < after.AsSpan().IndexOf("IDAT"u8));
        // And XMP, which is where Windows looks for a PNG's date: written once, and changed (not added again) next time.
        Assert.True(after.AsSpan().IndexOf("iTXtXML:com.adobe.xmp"u8) is > 0 and var xmp && xmp < after.AsSpan().IndexOf("IDAT"u8));
        Assert.Contains("<exif:DateTimeOriginal>2011-09-24T15:30:45</exif:DateTimeOriginal>", Encoding.UTF8.GetString(after));
        var again = WithDate(after, Was);
        Assert.Equal(after.Length, again.Length);
        AssertChunksSound(again);
        Assert.Contains($"<xmp:CreateDate>{Was:yyyy-MM-dd'T'HH:mm:ss}</xmp:CreateDate>", Encoding.UTF8.GetString(again));
    }

    [Fact]
    public void A_pngs_exif_and_xmp_are_changed_with_their_checksums()
    {
        var before = Png(PngChunk("eXIf", ExifWithOriginal(Was)), PngChunk("iTXt", [.. "XML:com.adobe.xmp\0\0\0\0\0"u8, .. XmpDates.New(Was)]));

        var after = WithDate(before, Now);

        Assert.Equal(before.Length, after.Length);
        AssertChunksSound(after);
        Assert.Equal(Now, ReadPhoto(after, "screen.png").Taken);
        Assert.Contains("<photoshop:DateCreated>2011-09-24T15:30:45</photoshop:DateCreated>", Encoding.UTF8.GetString(after));
    }

    // ---------- HEIC ----------

    /// <summary>The bones of a HEIC: the meta box listing an Exif item, and the item's bytes in mdat.</summary>
    private static byte[] Heic(byte[] tiff)
    {
        byte[] item = [0, 0, 0, 6, .. "Exif\0\0"u8.ToArray(), .. tiff];
        var infe = Box("infe", [2, 0, 0, 0, 0, 1, 0, 0, .. "Exif"u8.ToArray(), 0]);  // version 2, item 1
        var iinf = Box("iinf", [0, 0, 0, 0, 0, 1], infe);
        byte[] ftyp = Box("ftyp", "heic"u8.ToArray(), U32(0), "mif1heic"u8.ToArray());
        // iloc version 0: offsets and lengths of 4 bytes, no base offset; one item with one extent (where mdat's content starts).
        byte[] Iloc(uint at) => Box("iloc", [0, 0, 0, 0, 0x44, 0x00, 0, 1, 0, 1, 0, 0, 0, 1, .. U32(at), .. U32((uint)item.Length)]);
        var meta0 = Box("meta", U32(0), Box("hdlr", Bytes(24)), iinf, Iloc(0));
        var at = (uint)(ftyp.Length + meta0.Length + 8);
        return [.. ftyp, .. Box("meta", U32(0), Box("hdlr", Bytes(24)), iinf, Iloc(at)), .. Box("mdat", item)];
    }

    /// <summary>A HEIC whose EXIF says 4032 x 3024, and whose picture is the size (and turn) given.</summary>
    private static byte[] HeicPicture(uint width, uint height, byte quarterTurns = 0)
    {
        // TIFF: IFD0 (the Exif pointer) at 8, the Exif IFD (ExifImageWidth, ExifImageHeight) at 26.
        byte[] tiff = [.. "II*\0"u8, 8, 0, 0, 0,
            1, 0, 0x69, 0x87, 4, 0, 1, 0, 0, 0, 26, 0, 0, 0, 0, 0, 0, 0,
            2, 0, 0x02, 0xA0, 4, 0, 1, 0, 0, 0, 0xC0, 0x0F, 0, 0, 0x03, 0xA0, 4, 0, 1, 0, 0, 0, 0xD0, 0x0B, 0, 0, 0, 0, 0, 0];
        byte[] item = [0, 0, 0, 6, .. "Exif\0\0"u8.ToArray(), .. tiff];
        var iinf = Box("iinf", [0, 0, 0, 0, 0, 2],
            Box("infe", [2, 0, 0, 0, 0, 1, 0, 0, .. "Exif"u8.ToArray(), 0]),
            Box("infe", [2, 0, 0, 0, 0, 2, 0, 0, .. "hvc1"u8.ToArray(), 0]));
        var pitm = Box("pitm", [0, 0, 0, 0, 0, 2]); // the picture is item 2
        var ipco = Box("ipco", Box("ispe", U32(0), U32(width), U32(height)), Box("irot", [quarterTurns]));
        var ipma = Box("ipma", [0, 0, 0, 0, 0, 0, 0, 1, 0, 2, 2, 1, 2]); // item 2 has properties 1 and 2
        var iprp = Box("iprp", ipco, ipma);
        byte[] ftyp = Box("ftyp", "heic"u8.ToArray(), U32(0), "mif1heic"u8.ToArray());
        byte[] Iloc(uint at) => Box("iloc", [0, 0, 0, 0, 0x44, 0x00, 0, 1, 0, 1, 0, 0, 0, 1, .. U32(at), .. U32((uint)item.Length)]);
        byte[] Meta(uint at) => Box("meta", U32(0), Box("hdlr", Bytes(24)), pitm, iinf, Iloc(at), iprp);
        return [.. ftyp, .. Meta((uint)(ftyp.Length + Meta(0).Length + 8)), .. Box("mdat", item)];
    }

    [Fact]
    public void A_heics_size_is_its_pictures_not_what_the_camera_first_took()
    {
        // Cropped on the phone: the EXIF still says 4032 x 3024.
        var cropped = ReadPhoto(HeicPicture(624, 832), "cropped.heic");
        Assert.Equal((624, 832), (cropped.Width, cropped.Height));
        // Turned a quarter: shown on its side.
        var turned = ReadPhoto(HeicPicture(4032, 2268, quarterTurns: 3), "turned.heic");
        Assert.Equal((2268, 4032), (turned.Width, turned.Height));
    }

    [Fact]
    public async Task Heics_read_by_the_old_rule_are_read_again_once()
    {
        var ct = TestContext.Current.CancellationToken;
        var heic = Index(MakePhoto(@"2022\cropped.heic", HeicPicture(624, 832)));
        var png = Index(MakePhoto(@"2022\screen.png", Png()));
        using (var db = _database.Open())
            db.Execute("UPDATE Media SET Width = 4032, Height = 3024"); // as the old rule (and nothing, for the PNG) left them
        var indexer = new LibraryIndexer(_database, _media);

        _media.SetSyncValue("MetadataVersion", "3");
        _media.SetSyncValue("UndatedVersion", "99"); // so the undated PNG isn't read again for that
        await indexer.RunAsync([_library], ct: ct);

        Assert.Equal((624, 832), _media.GetSize(heic.Id));
        Assert.Equal((4032, 3024), _media.GetSize(png.Id)); // not a HEIC: not read again
        Assert.Equal(LibraryIndexer.MetadataVersion.ToString(CultureInfo.InvariantCulture), _media.GetSyncValue("MetadataVersion"));

        using (var db = _database.Open())
            db.Execute("UPDATE Media SET Width = 4032, Height = 3024");
        await indexer.RunAsync([_library], ct: ct);
        Assert.Equal((4032, 3024), _media.GetSize(heic.Id)); // once
    }

    [Fact]
    public void A_heics_date_is_changed_where_it_is()
    {
        var before = Heic(ExifWithOriginal(Was));

        var after = WithDate(before, Now);

        Assert.Equal(before.Length, after.Length);
        var (at, length) = ImageDates.FindExifItem(after)!.Value;
        var tiff = after[((int)at + 4 + 6)..((int)(at + length))];
        var layout = ExifDates.Read(tiff)!;
        Assert.Equal(2, layout.Dates.Count);
        Assert.All(layout.Dates, d => Assert.Equal(ExifDate(Now)[..19], tiff[d.Offset..(d.Offset + 19)]));
    }

    [Fact]
    public void A_heic_without_a_date_isnt_given_one()
    {
        var t = new Tiff(big: false);
        t.Header();
        t.U16(0);
        t.U32(0);
        Assert.Null(ImageDates.WithDate(Heic(t.ToArray()), Now, out var why));
        Assert.NotNull(why);
    }

    // ---------- Videos ----------

    private static byte[] Tkhd(uint created) => Box("tkhd", U32(0), U32(created), U32(created), Bytes(72));

    private static void Apply(byte[] file, List<BytePatch> patches)
    {
        foreach (var patch in patches)
        {
            Assert.Equal(patch.Old, file[(int)patch.Offset..((int)patch.Offset + patch.Old.Length)]);
            patch.New.CopyTo(file, patch.Offset);
        }
    }

    private static uint Since1904(DateTime utc) => (uint)(utc - new DateTime(1904, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;

    [Fact]
    public void A_videos_time_is_its_movies_and_its_tracks_move_with_it()
    {
        var wasUtc = TimeZoneInfo.ConvertTimeToUtc(Was, TimeZoneInfo.Local);
        byte[] file = [.. Box("ftyp", "isom"u8.ToArray(), U32(0)), .. Box("mdat", Bytes(32)),
            .. Box("moov", Mvhd(Since1904(wasUtc), 600, 1200), Box("trak", Tkhd(Since1904(wasUtc) + 2)))];

        using (var stream = new MemoryStream(file)) Apply(file, VideoDates.Plan(stream, Now, out _)!);

        using var read = new MemoryStream(file);
        var info = QuickTimeReader.Read(read)!;
        var nowUtc = TimeZoneInfo.ConvertTimeToUtc(Now, TimeZoneInfo.Local);
        Assert.Equal(nowUtc, info.CreatedUtc);
        Assert.Equal(Now, info.CreatedUtc!.Value.ToLocalTime()); // as the library reads it
        var tkhd = file.AsSpan().IndexOf("tkhd"u8) + 4 + 4;
        Assert.Equal(Since1904(nowUtc) + 2, BinaryPrimitives.ReadUInt32BigEndian(file.AsSpan(tkhd))); // two seconds after, as before
    }

    [Fact]
    public void An_iphone_videos_date_keeps_its_time_zone()
    {
        byte[] file = [.. Box("ftyp", "qt  "u8.ToArray(), U32(0)), .. Box("mdat", Bytes(32)),
            .. Box("moov", Mvhd(Since1904(new DateTime(2004, 6, 3, 16, 12, 0, DateTimeKind.Utc)), 600, 1200),
                AppleMeta(("com.apple.quicktime.creationdate", "2004-06-03T10:12:00-0600")))];

        using (var stream = new MemoryStream(file)) Apply(file, VideoDates.Plan(stream, Now, out _)!);

        using var read = new MemoryStream(file);
        var info = QuickTimeReader.Read(read)!;
        Assert.Equal(new DateTimeOffset(Now, TimeSpan.FromHours(-6)), info.AppleCreationDate);
        Assert.Equal(new DateTime(2011, 9, 24, 21, 30, 45, DateTimeKind.Utc), info.CreatedUtc);
    }

    // ---------- Choosing dates ----------

    [Fact]
    public void Moving_photos_keeps_their_order_and_spacing_and_setting_one_date_keeps_their_order()
    {
        (long, long)[] items = [(1, 1000), (2, 1060), (3, 990)];

        Assert.Equal([new DateChange(1, 5000), new DateChange(2, 5060), new DateChange(3, 4990)], DateChanges.Shift(items, 1, 5000));
        Assert.Equal([new DateChange(3, 7000), new DateChange(1, 7001), new DateChange(2, 7002)], DateChanges.SetAll(items, 7000));
        Assert.Equal("1 year, 2 days and 3 hours later", DateChanges.Describe((long)(new DateTime(2002, 1, 3, 3, 0, 0) - new DateTime(2001, 1, 1)).TotalSeconds));
        Assert.Equal("5 minutes earlier", DateChanges.Describe(-300));
    }

    // ---------- The library ----------

    private string MakePhoto(string relative, byte[] content, DateTime? written = null)
    {
        var path = Path.Combine(_library, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
        File.SetLastWriteTimeUtc(path, written ?? new DateTime(2020, 5, 1, 8, 0, 0, DateTimeKind.Utc));
        return path;
    }

    private MediaItem Index(string path)
    {
        var item = new LibraryIndexer(_database, _media).IndexFile(path, _library);
        Assert.NotNull(item);
        return _media.Get(item.Id)!;
    }

    private void SetDate(long id, DateTime taken) => Assert.Equal(1, _dates.SetDates([new DateChange(id, MediaRepository.ToUnix(taken))]));

    private static Task<IDisposable> NoHold(CancellationToken ct) => Task.FromResult<IDisposable>(new MemoryStream());

    private Task<DateFileOutcome> WriteAsync(long id) =>
        DateFileWriter.WriteAsync(_media.Get(id)!, _library, _database, _media, NoHold, TestContext.Current.CancellationToken);

    [Fact]
    public void A_date_set_by_hand_stays_when_the_file_is_read_again_and_estimates_leave_it_alone()
    {
        var path = MakePhoto("a.jpg", Jpeg(App1Exif(ExifWithOriginal(Was))));
        var photo = Index(path);

        SetDate(photo.Id, Now);
        File.SetLastWriteTimeUtc(path, new DateTime(2021, 1, 1, 0, 0, 0, DateTimeKind.Utc)); // as if it changed
        Index(path);
        _dates.Save([new DateEstimate(photo.Id, MediaRepository.ToUnix(Was), null, DateSource.EstimatedFromFolder, null)]);

        var got = _media.Get(photo.Id)!;
        Assert.Equal((Now, DateSource.Set, DateWrite.Waiting), (got.TakenLocal, got.DateSource, got.DateWrite));
        Assert.Equal((MediaRepository.ToUnix(Was), DateSource.Exif), (got.DateBefore, got.DateSourceBefore));
    }

    [Fact]
    public void Giving_a_photo_the_date_its_file_has_changes_nothing_but_one_from_its_name_is_written_in()
    {
        var own = Index(MakePhoto("a.jpg", Jpeg(App1Exif(ExifWithOriginal(Was)))));
        Assert.Equal(0, _dates.SetDates([new DateChange(own.Id, own.DateTaken)]));
        Assert.Equal((DateSource.Exif, DateWrite.None), (_media.Get(own.Id)!.DateSource, _media.Get(own.Id)!.DateWrite));

        var named = Index(MakePhoto("IMG_20110924_153045.jpg", Jpeg(Jfif)));
        Assert.Equal(DateSource.FileName, named.DateSource);
        Assert.Equal(1, _dates.SetDates([new DateChange(named.Id, named.DateTaken)]));
        Assert.Equal((DateSource.Set, DateWrite.Waiting), (_media.Get(named.Id)!.DateSource, _media.Get(named.Id)!.DateWrite));
    }

    [Fact]
    public void A_live_photos_video_moves_with_it_and_both_can_be_put_back()
    {
        var still = Index(MakePhoto("IMG_1.jpg", Jpeg(App1Exif(ExifWithOriginal(Was)))));
        var video = Index(MakePhoto("IMG_1.mp4", MinimalMp4()));
        using (var db = _database.Open())
            db.Execute("UPDATE Media SET Motion = 1, PairedId = @v WHERE Id = @s; UPDATE Media SET DateTaken = @t WHERE Id = @v",
                new { s = still.Id, v = video.Id, t = MediaRepository.ToUnix(Was.AddSeconds(-1)) });

        SetDate(still.Id, Now);
        Assert.Equal(Now.AddSeconds(-1), _media.Get(video.Id)!.TakenLocal);

        Assert.Equal(1, _dates.PutBack([still.Id]));
        Assert.Equal(Was, _media.Get(still.Id)!.TakenLocal);
        Assert.Equal(Was.AddSeconds(-1), _media.Get(video.Id)!.TakenLocal);
        Assert.Equal((DateSource.Exif, DateWrite.Waiting, (long?)null), (_media.Get(still.Id)!.DateSource, _media.Get(still.Id)!.DateWrite, _media.Get(still.Id)!.DateBefore));
    }

    [Fact]
    public async Task Writing_a_date_into_a_photo_keeps_its_size_and_modified_date()
    {
        var written = new DateTime(2020, 5, 1, 8, 0, 0, DateTimeKind.Utc);
        var path = MakePhoto("a.jpg", Jpeg(App1Exif(ExifWithOriginal(Was))), written);
        var photo = Index(path);
        var size = new FileInfo(path).Length;
        SetDate(photo.Id, Now);

        Assert.Equal(DateFileResult.Written, (await WriteAsync(photo.Id)).Result);

        Assert.Equal(Now, MediaMetadataReader.Read(path, MediaKind.Photo).Taken);
        Assert.Equal((size, written), (new FileInfo(path).Length, File.GetLastWriteTimeUtc(path)));
        Assert.Equal(DateFileResult.AlreadyThere, (await WriteAsync(photo.Id)).Result);
    }

    [Fact]
    public async Task A_scan_without_a_date_gets_one_and_the_library_follows_its_new_size()
    {
        var written = new DateTime(2020, 5, 1, 8, 0, 0, DateTimeKind.Utc);
        var path = MakePhoto("scan 12.jpg", Jpeg(Jfif), written);
        var scan = Index(path);
        SetDate(scan.Id, Now);
        // What was worked out from the picture belongs to the new file too: it's the same picture.
        using (var db = _database.Open())
            db.Execute(
                """
                INSERT INTO Embeddings (MediaId, FileSize, FileModified, Vector) SELECT Id, FileSize, FileModified, x'01' FROM Media WHERE Id = @id;
                INSERT INTO ThumbPacks (MediaId, Computer, Pack, Offset, Length, FileSize, FileModified, Edited)
                SELECT Id, 'Main', 1, 0, 10, FileSize, FileModified, 0 FROM Media WHERE Id = @id;
                """, new { id = scan.Id });

        Assert.Equal(DateFileResult.Written, (await WriteAsync(scan.Id)).Result);

        var read = MediaMetadataReader.Read(path, MediaKind.Photo);
        Assert.Equal((Now, DateSource.Exif), (read.Taken, read.DateSource));
        var got = _media.Get(scan.Id)!;
        Assert.Equal(new FileInfo(path).Length, got.FileSize);
        using (var db = _database.Open())
        {
            Assert.Equal(got.FileSize, db.ExecuteScalar<long>("SELECT FileSize FROM Embeddings WHERE MediaId = @Id", got));
            Assert.Equal(got.FileModified, db.ExecuteScalar<long>("SELECT FileModified FROM ThumbPacks WHERE MediaId = @Id", got));
        }
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));
        Assert.Equal((Now, DateSource.Set), (got.TakenLocal, got.DateSource));
        Assert.Empty(Directory.GetFiles(_library, ".*")); // nothing left beside it
    }

    [Fact]
    public async Task A_file_changed_since_it_was_indexed_is_left_for_later_and_one_that_cant_hold_a_date_is_said_so()
    {
        var path = MakePhoto("a.jpg", Jpeg(App1Exif(ExifWithOriginal(Was))));
        var photo = Index(path);
        SetDate(photo.Id, Now);
        var content = File.ReadAllBytes(path);
        File.SetLastWriteTimeUtc(path, new DateTime(2022, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Equal(DateFileResult.Busy, (await WriteAsync(photo.Id)).Result);
        Assert.Equal(content, File.ReadAllBytes(path));

        var bmp = Index(MakePhoto("old.bmp", [(byte)'B', (byte)'M', .. new byte[60]]));
        SetDate(bmp.Id, Now);
        Assert.Equal(DateFileResult.CantHold, (await WriteAsync(bmp.Id)).Result);
    }

    [Fact]
    public async Task A_videos_date_is_written_in_place()
    {
        var wasUtc = TimeZoneInfo.ConvertTimeToUtc(Was, TimeZoneInfo.Local);
        var path = MakePhoto("clip.mp4", [.. Box("ftyp", "isom"u8.ToArray(), U32(0)), .. Box("mdat", Bytes(32)), .. Box("moov", Mvhd(Since1904(wasUtc), 600, 1200))]);
        var clip = Index(path);
        Assert.Equal(Was, clip.TakenLocal);
        SetDate(clip.Id, Now);

        Assert.Equal(DateFileResult.Written, (await WriteAsync(clip.Id)).Result);

        Assert.Equal((Now, DateSource.Container), (MediaMetadataReader.Read(path, MediaKind.Video).Taken, MediaMetadataReader.Read(path, MediaKind.Video).DateSource));
    }
}
