using System.Globalization;
using Dapper;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Indexing;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Metadata;
using PhotoGallery.Core.Similarity;

namespace PhotoGallery.Core.Tests;

/// <summary>Photos and videos without a date of their own: where they go in the timeline, and staying there.</summary>
public sealed class DateTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pg-dates-{Guid.NewGuid():N}");
    private readonly string _library;
    private readonly GalleryDatabase _database;
    private readonly MediaRepository _media;
    private readonly DateRepository _dates;

    public DateTests()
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

    // ---------- A day in a name ----------

    [Theory]
    [InlineData("Wedding Rehearsal 2000-06-01.mp4", "2000-06-01")]
    [InlineData("2009-12-12 064.jpg", "2009-12-12")]
    [InlineData("20020830.bmp", "2002-08-30")]
    [InlineData("IMG-20200805-WA0001.jpg", "2020-08-05")] // WhatsApp: no metadata, the day in the name
    [InlineData("Grant 1990-12-28 Snowman Carol.mp4", "1990-12-28")]
    [InlineData("2011_09_24", "2011-09-24")]
    public void A_day_alone_in_a_name_is_read(string name, string day) =>
        Assert.Equal(DateOnly.Parse(day, CultureInfo.InvariantCulture), FileNameDates.ParseDay(name));

    [Theory]
    [InlineData("2002-11 to 2002-12-28")] // a range
    [InlineData("Christmas 2000-12-24 and 2000-12-25.jpg")] // two days
    [InlineData("15235819_10154269190404220_3134092129423814822_o.jpg")] // digits inside a longer number
    [InlineData("IMG_0840.JPG")]
    [InlineData("2000-0601.jpg")] // separators that don't match
    [InlineData("2021-02-30.jpg")] // no such day
    public void What_isnt_one_day_isnt_read(string name) => Assert.Null(FileNameDates.ParseDay(name));

    [Fact]
    public void A_day_in_the_name_is_noon_unless_the_file_was_saved_that_day()
    {
        var wedding = Index(MakeFile("Wedding Rehearsal 2000-06-01.jpg", written: new DateTime(2010, 12, 19, 10, 0, 0)));
        var party = Index(MakeFile("Party 2010-12-19.jpg", written: new DateTime(2010, 12, 19, 18, 30, 0)));

        Assert.Equal((new DateTime(2000, 6, 1, 12, 0, 0), DateSource.FileName), (wedding.TakenLocal, wedding.DateSource));
        Assert.Equal((new DateTime(2010, 12, 19, 18, 30, 0), DateSource.FileName), (party.TakenLocal, party.DateSource));
    }

    // ---------- The file's own time ----------

    [Fact]
    public void A_file_without_a_date_goes_by_the_earlier_of_created_and_written()
    {
        var item = Index(MakeFile(@"Headshots\a.jpg", written: new DateTime(2026, 12, 7, 6, 4, 50), created: new DateTime(2026, 11, 14, 3, 58, 13)));

        Assert.Equal((new DateTime(2026, 11, 14, 3, 58, 13), DateSource.FileModified), (item.TakenLocal, item.DateSource));
    }

    [Fact]
    public async Task Changing_a_file_without_a_date_doesnt_move_it_in_the_timeline()
    {
        var path = MakeFile(@"Headshots\a.jpg", written: new DateTime(2026, 11, 14, 10, 0, 0));
        await IndexLibraryAsync();
        var id = _media.GetIndexState()[path].Id;

        // OneDrive rewrote it (made a favorite there): both of its times are today's.
        var today = new DateTime(2026, 12, 7, 6, 4, 50);
        File.SetCreationTime(path, today);
        File.SetLastWriteTime(path, today);
        var result = await IndexLibraryAsync();

        Assert.Equal(1, result.Updated);
        Assert.Equal(new DateTime(2026, 11, 14, 10, 0, 0), _media.Get(id)!.TakenLocal);
    }

    [Fact]
    public async Task A_video_OneDrive_gives_a_new_time_keeps_its_thumbnail_and_a_photo_gets_a_new_one()
    {
        var video = MakeFile(@"Camera\clip.mp4", written: new DateTime(2026, 12, 1, 9, 0, 0));
        var photo = MakeFile(@"Camera\a.jpg", written: new DateTime(2026, 12, 1, 9, 0, 0));
        await IndexLibraryAsync();

        // OneDrive changed its own details of both (captions published, made a favorite): new times, the same bytes.
        var touched = new DateTime(2026, 12, 30, 5, 31, 36);
        File.SetLastWriteTime(video, touched);
        File.SetLastWriteTime(photo, touched);
        var (result, changed) = await IndexNotingChangesAsync();

        Assert.Equal(2, result.Updated); // both take their new times...
        var state = _media.GetIndexState();
        Assert.Equal(File.GetLastWriteTimeUtc(video).Ticks, state[video].FileModified);
        Assert.Equal([state[photo].Id], changed); // ...and only the photo's thumbnail is made again

        File.WriteAllBytes(video, [1, 2, 3, 4]); // a new size: a new video
        (_, changed) = await IndexNotingChangesAsync();
        Assert.Equal([state[video].Id], changed);
    }

    /// <summary>Indexes the library, noting whose bytes changed (their thumbnails are made again).</summary>
    private async Task<(IndexResult Result, List<long> Changed)> IndexNotingChangesAsync()
    {
        var changed = new List<long>();
        var indexer = new LibraryIndexer(_database, _media);
        indexer.ItemsChanged += changed.AddRange;
        return (await indexer.RunAsync([_library], ct: TestContext.Current.CancellationToken), changed);
    }

    [Fact]
    public async Task Files_without_a_date_are_read_again_once_to_put_back_those_moved_before()
    {
        var path = MakeFile(@"Headshots\a.jpg", written: new DateTime(2026, 12, 7, 6, 4, 50), created: new DateTime(2026, 11, 14, 3, 58, 13));
        var dated = MakeFile(@"Camera\b.jpg", written: new DateTime(2026, 12, 1, 9, 0, 0));
        await IndexLibraryAsync();
        var id = _media.GetIndexState()[path].Id;
        // As an earlier build left it: the file's written time, moved to when OneDrive rewrote it.
        using (var db = _database.Open())
            db.Execute("UPDATE Media SET DateTaken = @taken WHERE Id = @id", new { taken = MediaRepository.ToUnix(new DateTime(2026, 12, 6, 22, 4, 50)), id });
        _media.SetSyncValue("UndatedVersion", "0");

        var result = await IndexLibraryAsync();

        Assert.Equal(2, result.Updated); // the two without a date; the rest aren't read again
        Assert.Equal(new DateTime(2026, 11, 14, 3, 58, 13), _media.Get(id)!.TakenLocal);
        Assert.Equal(0, (await IndexLibraryAsync()).Updated); // only once
        Assert.True(File.Exists(dated));
    }

    // ---------- Estimates in the library ----------

    [Fact]
    public void An_estimate_stays_through_reindexing_until_the_file_has_a_date_of_its_own()
    {
        var item = Add(@"Camera Roll\2005\IMAG0042.JPG", new DateTime(2010, 7, 22, 9, 0, 0), DateSource.FileModified);
        var estimate = new DateEstimate(item.Id, MediaRepository.ToUnix(new DateTime(2005, 9, 24, 9, 42, 0)), -420, DateSource.EstimatedFromNeighbours, null);
        Assert.Equal(1, _dates.Save([estimate]));
        Assert.Equal(0, _dates.Save([estimate])); // the same again: nothing changes

        Add(@"Camera Roll\2005\IMAG0042.JPG", new DateTime(2026, 1, 1), DateSource.FileModified); // the file changed
        var kept = _media.Get(item.Id)!;
        Assert.Equal((new DateTime(2005, 9, 24, 9, 42, 0), DateSource.EstimatedFromNeighbours, -420),
            (kept.TakenLocal, kept.DateSource, kept.UtcOffset));

        Add(@"Camera Roll\2005\IMAG0042.JPG", new DateTime(2005, 9, 24, 9, 41, 30), DateSource.Exif); // now it has one
        var own = _media.Get(item.Id)!;
        Assert.Equal((new DateTime(2005, 9, 24, 9, 41, 30), DateSource.Exif, (long?)null), (own.TakenLocal, own.DateSource, own.DateFromId));
    }

    [Fact]
    public void Estimating_dates_the_library_and_leaves_its_own_dates_and_screenshots_alone()
    {
        var before = Add(@"Camera Roll\2005\IMAG0040.JPG", new DateTime(2005, 9, 24, 9, 40, 0), DateSource.Exif);
        var middle = Add(@"Camera Roll\2005\IMAG0042.JPG", new DateTime(2010, 7, 22, 9, 0, 0), DateSource.FileModified);
        Add(@"Camera Roll\2005\IMAG0044.JPG", new DateTime(2005, 9, 24, 9, 44, 0), DateSource.Exif);
        var screenshot = Add(@"Camera Roll\2005\IMAG0043.PNG", new DateTime(2010, 7, 22, 9, 0, 0), DateSource.FileModified, screenshot: true);

        Assert.Equal(1, _dates.EstimateAll(index: null));
        Assert.Equal(0, _dates.EstimateAll(index: null)); // nothing new

        var dated = _media.Get(middle.Id)!;
        Assert.Equal((new DateTime(2005, 9, 24, 9, 42, 0), DateSource.EstimatedFromNeighbours, before.Id),
            (dated.TakenLocal, dated.DateSource, dated.DateFromId));
        Assert.Equal(DateSource.FileModified, _media.Get(screenshot.Id)!.DateSource);
    }

    // ---------- The clues ----------

    [Fact]
    public void Numbered_neighbours_date_a_photo_between_them()
    {
        var estimates = Estimate(
            F(1, @"Camera Roll\2005\IMAG0040.JPG", T(2005, 9, 24, 9, 40), DateSource.Exif, offset: -420),
            F(2, @"Camera Roll\2005\IMAG0043.JPG", T(2010, 7, 22)),
            F(3, @"Camera Roll\2005\IMAG0044.JPG", T(2005, 9, 24, 9, 44), DateSource.Exif, offset: -420));

        Assert.Equal([new DateEstimate(2, T(2005, 9, 24, 9, 43), -420, DateSource.EstimatedFromNeighbours, 3)], estimates);
    }

    [Fact]
    public void The_other_half_of_a_live_photo_gives_its_date()
    {
        var estimates = Estimate(
            F(1, @"Camera Roll\IMG_0042.MOV", T(2015, 3, 1, 10, 0), DateSource.Container, offset: -480),
            F(2, @"Camera Roll\IMG_0042.JPG", T(2016, 1, 1)));

        Assert.Equal([new DateEstimate(2, T(2015, 3, 1, 10, 0), -480, DateSource.EstimatedFromNeighbours, 1)], estimates);
    }

    [Fact]
    public void Neighbours_days_apart_or_far_off_say_nothing()
    {
        Assert.Empty(Estimate(
            F(1, @"Scans\IMG_0040.JPG", T(2005, 9, 24), DateSource.Exif),
            F(2, @"Scans\IMG_0042.JPG", T(2010, 7, 22)),
            F(3, @"Scans\IMG_0044.JPG", T(2005, 10, 10), DateSource.Exif)));
        Assert.Empty(Estimate(
            F(1, @"Scans\IMG_0030.JPG", T(2005, 9, 24, 9, 0), DateSource.Exif),
            F(2, @"Scans\IMG_0042.JPG", T(2010, 7, 22)),
            F(3, @"Scans\IMG_0044.JPG", T(2005, 9, 24, 9, 44), DateSource.Exif)));
        Assert.Empty(Estimate( // other names in the folder aren't neighbours
            F(1, @"Scans\DSC0041.JPG", T(2005, 9, 24, 9, 0), DateSource.Exif),
            F(2, @"Scans\IMG_0042.JPG", T(2010, 7, 22)),
            F(3, @"Scans\DSC0043.JPG", T(2005, 9, 24, 9, 44), DateSource.Exif)));
    }

    [Fact]
    public void A_folder_named_for_a_day_its_photos_were_taken_dates_what_isnt_from_that_day()
    {
        var estimates = Estimate(
            F(1, @"Camera Roll\2011\2011-09-24\030.JPG", T(2000, 1, 4)), // a camera whose clock wasn't set
            F(2, @"Camera Roll\2011\2011-09-24\IMG_0707.JPG", T(2011, 9, 24, 15, 30)), // its own time is that day
            F(3, @"Camera Roll\2011\2011-09-24\IMG_9001.JPG", T(2011, 9, 24, 15, 0), DateSource.Exif),
            F(4, @"Camera Roll\2011\2011-09-24\IMG_9050.JPG", T(2011, 9, 25, 9, 0), DateSource.Exif),
            F(5, @"Camera Roll\2002\2002-11 to 2002-12-28\IMG_0003.jpg", T(2007, 1, 2)), // a range: no day
            F(6, @"Camera Roll\2002\2002-11 to 2002-12-28\IMG_0080.jpg", T(2002, 12, 1), DateSource.Exif));

        Assert.Equal([new DateEstimate(1, T(2011, 9, 24), null, DateSource.EstimatedFromFolder, null)], estimates);
    }

    [Fact]
    public void A_folder_named_for_the_day_photos_were_imported_says_nothing()
    {
        Assert.Empty(Estimate( // its photos are from months before
            F(1, @"Camera Roll\2016\2016-09-03 001\IMG_4506.JPG", T(2016, 4, 20, 12, 47)),
            F(2, @"Camera Roll\2016\2016-09-03 001\IMG_4187.JPG", T(2016, 3, 17), DateSource.Exif),
            F(3, @"Camera Roll\2016\2016-09-03 001\IMG_5727.JPG", T(2016, 6, 17), DateSource.Exif)));
        Assert.Empty(Estimate( // nothing in it has a date of its own to say
            F(1, @"Camera Roll\2007\2007-01-19 Meyer Slides\Slide 065.jpg", T(2007, 1, 12))));
    }

    [Fact]
    public void A_year_folder_overrules_a_clue_that_says_another_year()
    {
        // Prints scanned in 2010 (the scanner dated them), filed under the year they're from.
        Assert.Empty(Estimate(
            F(1, @"Camera Roll\2001\Mega006.jpg", T(2010, 8, 23, 20, 40), DateSource.Exif),
            F(2, @"Camera Roll\2001\Mega007.jpg", T(2001, 11, 11)),
            F(3, @"Camera Roll\2001\Mega008.jpg", T(2010, 8, 23, 20, 44), DateSource.Exif)));
        Assert.Equal(2001, DateEstimator.YearOf(@"D:\Pictures\Camera Roll\2001\Mega007.jpg"));
        Assert.Equal(2011, DateEstimator.YearOf(@"D:\Pictures\Camera Roll\2011\2011-09-24\IMG_0706.JPG"));
        Assert.Null(DateEstimator.YearOf(@"D:\Pictures\Camera Roll\1900s\Grant\Polar Bear.mp4"));
    }

    [Fact]
    public void A_copy_of_a_photo_with_its_date_takes_that_date()
    {
        var picture = Vector((0, 1));
        var copy = Vector((0, 0.98f), (1, 0.199f)); // 0.98 alike: the same picture, saved again
        var lookalike = Vector((0, 0.93f), (1, 0.368f)); // 0.93: the same place, another photo
        var scene = Vector((5, 1));
        var files = new[]
        {
            F(1, @"Camera Roll\2009\2009-12-12\2009-12-12 064.JPG", T(2009, 12, 12, 14, 0), DateSource.Exif, 3888, 2592, offset: -480),
            F(2, @"Mam's Memorial\Carol 10.jpg", T(2024, 7, 4), width: 1620, height: 1080), // half the size: a copy
            F(3, @"Headshots\crop.jpg", T(2019, 9, 25), width: 1200, height: 1200), // cropped square: not a copy
            F(4, @"Other\elsewhere.jpg", T(2018, 12, 10), width: 1944, height: 1296), // only looks alike
            F(5, @"Camera Roll\2012\IMG_0074.JPG", T(2013, 12, 4), DateSource.Exif, 640, 480),
            F(6, @"Camera Roll\2012\IMG_0085.JPG", T(2012, 9, 13), width: 640, height: 480), // same size and format: shot again
        };
        var index = new SimilarityIndex([1, 2, 3, 4, 5, 6], [.. picture, .. copy, .. picture, .. lookalike, .. scene, .. scene]);

        var copies = DateEstimator.FindCopies(files, index);

        Assert.Equal(new Dictionary<long, long> { [2] = 1 }, copies);
        Assert.Equal([new DateEstimate(2, T(2009, 12, 12, 14, 0), -480, DateSource.EstimatedFromCopy, 1)], DateEstimator.Estimate(files, copies));
    }

    [Fact]
    public void A_copy_turned_on_its_side_or_named_as_a_copy_is_still_a_copy()
    {
        var original = F(1, @"a\IMG_1.heic", T(2023, 4, 15), DateSource.Exif, 4032, 3024);
        Assert.True(DateEstimator.IsCopy(F(2, @"b\Fiskars.jpg", T(2023, 4, 16), width: 1134, height: 1512), original)); // turned, smaller
        Assert.True(DateEstimator.IsCopy(F(3, @"a\IMG_1 (2).heic", T(2023, 4, 16), width: 4032, height: 3024), original)); // same, "(2)"
        Assert.False(DateEstimator.IsCopy(F(4, @"a\IMG_2.heic", T(2023, 4, 16), width: 4032, height: 3024), original)); // another shot
        Assert.False(DateEstimator.IsCopy(F(5, @"b\wide.jpg", T(2023, 4, 16), width: 1920, height: 1080), original)); // another shape
    }

    // ---------- Helpers ----------

    private static List<DateEstimate> Estimate(params DatedFile[] files) => DateEstimator.Estimate(files, new Dictionary<long, long>());

    private static DatedFile F(long id, string path, long taken, DateSource source = DateSource.FileModified, int width = 4000, int height = 3000, int? offset = null) =>
        new(id, @"D:\Pictures\" + path, taken, source, width, height, offset);

    private static long T(int year, int month, int day, int hour = 12, int minute = 0) => MediaRepository.ToUnix(new DateTime(year, month, day, hour, minute, 0));

    private static sbyte[] Vector(params (int Index, float Value)[] parts)
    {
        var v = new float[Embedding.Dimensions];
        foreach (var (i, value) in parts) v[i] = value;
        return Embedding.Quantize(v);
    }

    private string MakeFile(string relative, DateTime written, DateTime? created = null)
    {
        var path = Path.Combine(_library, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, [1, 2, 3]); // no metadata: only its name and times say when
        File.SetCreationTime(path, created ?? written);
        File.SetLastWriteTime(path, written);
        return path;
    }

    private MediaItem Index(string path)
    {
        var item = new LibraryIndexer(_database, _media).IndexFile(path, _library);
        Assert.NotNull(item);
        return _media.Get(item.Id)!;
    }

    private Task<IndexResult> IndexLibraryAsync() => new LibraryIndexer(_database, _media).RunAsync([_library], ct: TestContext.Current.CancellationToken);

    /// <summary>A row as the indexer would write it, without a file.</summary>
    private MediaItem Add(string relative, DateTime taken, DateSource source, bool screenshot = false)
    {
        var item = new MediaItem
        {
            Path = Path.Combine(_library, relative),
            FileName = Path.GetFileName(relative),
            FileSize = 100,
            FileModified = 1,
            Kind = MediaKind.Photo,
            DateTaken = MediaRepository.ToUnix(taken),
            DateSource = source,
            Width = 4000,
            Height = 3000,
            IsScreenshot = screenshot,
        };
        using var db = _database.Open();
        using var tx = db.BeginTransaction();
        var folder = Path.GetDirectoryName(item.Path)!;
        item.FolderId = _media.EnsureFolder(db, tx, _media.GetFolderIds(), folder, _library);
        _media.Upsert(db, tx, item, folder);
        tx.Commit();
        return item;
    }
}
