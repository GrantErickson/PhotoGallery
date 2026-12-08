using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Tests;

public sealed class RepositoryTests : IDisposable
{
    private const string Root = @"D:\Lib";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"pg-test-{Guid.NewGuid():N}.db");
    private readonly GalleryDatabase _db;
    private readonly MediaRepository _media;
    private readonly CollectionRepository _collections;

    public RepositoryTests()
    {
        _db = new GalleryDatabase(_dbPath);
        _db.Migrate();
        _media = new MediaRepository(_db);
        _collections = new CollectionRepository(_db);
    }

    public void Dispose()
    {
        _db.CloseConnections(); // only this test's database: other test classes run at the same time
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" }) File.Delete(f);
    }

    private MediaItem Add(string relative, MediaKind kind = MediaKind.Photo, DateTime? taken = null, string? contentId = null,
        long durationMs = 0, bool screenshot = false, long motionLength = 0, string? model = null, DateSource dateSource = DateSource.FileModified)
    {
        var item = new MediaItem
        {
            Path = Path.Combine(Root, relative),
            FileName = Path.GetFileName(relative),
            FileSize = 100,
            FileModified = 1,
            Kind = kind,
            DateTaken = MediaRepository.ToUnix(taken ?? new DateTime(2020, 1, 1)),
            DateSource = dateSource,
            ContentId = contentId,
            DurationMs = durationMs,
            IsScreenshot = screenshot,
            MotionLength = motionLength,
            MotionOffset = motionLength > 0 ? 10 : 0,
            Motion = motionLength > 0 ? MotionSource.Embedded : MotionSource.None,
            CameraModel = model,
        };
        using var db = _db.Open();
        using var tx = db.BeginTransaction();
        var folders = _media.GetFolderIds();
        var folder = Path.GetDirectoryName(item.Path)!;
        item.FolderId = _media.EnsureFolder(db, tx, folders, folder, Root);
        _media.Upsert(db, tx, item, folder);
        tx.Commit();
        return item;
    }

    [Fact]
    public void Folders_are_created_as_a_tree_under_the_root()
    {
        Add(@"2024\04\a.jpg");

        var folders = _media.GetFolders();

        Assert.Equal([Root, @"D:\Lib\2024", @"D:\Lib\2024\04"], folders.Select(f => f.Path));
        Assert.Null(folders[0].ParentId);
        Assert.Equal(folders[0].Id, folders[1].ParentId);
        Assert.Equal(folders[1].Id, folders[2].ParentId);
    }

    [Fact]
    public void Reindex_updates_in_place_and_keeps_rating()
    {
        var item = Add("a.jpg", dateSource: DateSource.Exif);
        _media.SetRating([item.Id], 4);

        var again = Add("a.jpg", taken: new DateTime(2021, 5, 5), dateSource: DateSource.Exif); // the file's own date changed

        Assert.Equal(item.Id, again.Id);
        var stored = _media.Get(item.Id)!;
        Assert.Equal(4, stored.Rating);
        Assert.Equal(new DateTime(2021, 5, 5), stored.TakenLocal);
    }

    [Fact]
    public void Live_photo_pairs_by_content_id_and_hides_the_mov()
    {
        var still = Add("IMG_0840.JPG", contentId: "ABC");
        var mov = Add("IMG_0840.MOV", MediaKind.Video, contentId: "ABC", durationMs: 2800);
        var cloudOnly = Add("20260924_031147076_iOS.heic", contentId: "XYZ");
        var ordinaryVideo = Add("Ding A Ding.MOV", MediaKind.Video, durationMs: 12000);
        var pixel = Add("PXL_1.MP.jpg", motionLength: 5000);

        _media.RecomputeMotion();

        var s = _media.Get(still.Id)!;
        Assert.Equal(MotionSource.LocalPair, s.Motion);
        Assert.Equal(mov.Id, s.PairedId);
        Assert.True(_media.Get(mov.Id)!.IsHidden);
        Assert.Equal(MotionSource.Cloud, _media.Get(cloudOnly.Id)!.Motion);
        Assert.Equal(MotionSource.Embedded, _media.Get(pixel.Id)!.Motion);
        Assert.False(_media.Get(ordinaryVideo.Id)!.IsHidden);

        var timeline = _media.Query(MediaFilter.Timeline).Select(m => m.Id).ToList();
        Assert.DoesNotContain(mov.Id, timeline);
        Assert.Contains(ordinaryVideo.Id, timeline);
    }

    [Fact]
    public void Cloud_missing_survives_recompute()
    {
        var still = Add("x_iOS.heic", contentId: "XYZ");
        _media.RecomputeMotion();
        _media.SetMotion(still.Id, MotionSource.CloudMissing);

        _media.RecomputeMotion();

        Assert.Equal(MotionSource.CloudMissing, _media.Get(still.Id)!.Motion);
    }

    [Fact]
    public void Reindex_keeps_pairing_state_until_recompute()
    {
        var still = Add("IMG_1.JPG", contentId: "P");
        Add("IMG_1.MOV", MediaKind.Video, contentId: "P", durationMs: 2000);
        var cloud = Add("x_iOS.heic", contentId: "Q");
        _media.RecomputeMotion();
        _media.SetMotion(cloud.Id, MotionSource.CloudMissing);

        Add("IMG_1.JPG", contentId: "P");
        Add("x_iOS.heic", contentId: "Q");

        Assert.Equal(MotionSource.LocalPair, _media.Get(still.Id)!.Motion);
        Assert.Equal(MotionSource.CloudMissing, _media.Get(cloud.Id)!.Motion);
    }

    [Fact]
    public void Removed_items_leave_albums_tags_and_search()
    {
        var keep = Add("keep.jpg");
        var gone = Add("blurry.jpg");
        var album = _collections.CreateAlbum("Trip");
        _collections.AddToAlbum(album, [keep.Id, gone.Id]);
        _collections.AddTag([keep.Id, gone.Id], "Beach");

        _media.Remove([gone.Id]);

        Assert.Null(_media.Get(gone.Id));
        Assert.Equal([keep.Id], _media.Query(new MediaFilter { AlbumId = album }).Select(m => m.Id));
        Assert.Equal([keep.Id], _media.Query(new MediaFilter { Text = "beach" }).Select(m => m.Id));
        Assert.Empty(_media.Query(new MediaFilter { Text = "blurry" }));
    }

    [Fact]
    public void Tag_suggestions_offer_the_tags_in_use_then_match_what_is_typed()
    {
        var a = Add("a.jpg");
        var b = Add("b.jpg");
        _collections.AddTag([a.Id], "Chelsea");
        _collections.AddTag([a.Id, b.Id], "Beach");
        _collections.AddTag([b.Id], "Seaside");

        Assert.Equal(["Beach", "Chelsea", "Seaside"], _collections.SuggestTagNames("")); // most used first
        Assert.Equal(["Seaside", "Chelsea"], _collections.SuggestTagNames(" sea ")); // starting with it first
        Assert.Equal(["Beach"], _collections.SuggestTagNames("BEACH"));
        Assert.Empty(_collections.SuggestTagNames("zebra"));

        _collections.AddTag([b.Id], "beach"); // the same tag, whatever the case
        Assert.Equal(["Beach", "Chelsea", "Seaside"], _collections.SuggestTagNames(""));

        // OneDrive's tags come after the ones added here, however often they're used.
        using (var db = _db.Open())
        {
            var insert = db.CreateCommand();
            insert.CommandText = """
                INSERT INTO Tags (Name, Source) VALUES ('Outdoor', 1);
                INSERT INTO MediaTags (MediaId, TagId) SELECT Id, (SELECT Id FROM Tags WHERE Source = 1) FROM Media;
                """;
            insert.ExecuteNonQuery();
        }
        Assert.Equal(["Beach", "Chelsea", "Seaside", "Outdoor"], _collections.SuggestTagNames(""));
        Assert.Equal(["Outdoor"], _collections.SuggestTagNames("out"));
    }

    [Fact]
    public void Timeline_is_newest_first_and_hides_screenshots_unless_asked()
    {
        var old = Add("old.jpg", taken: new DateTime(2010, 1, 1));
        var shot = Add("IMG_1.PNG", taken: new DateTime(2015, 1, 1), screenshot: true);
        var recent = Add("new.jpg", taken: new DateTime(2020, 1, 1));

        Assert.Equal([recent.Id, old.Id], _media.Query(MediaFilter.Timeline).Select(m => m.Id));
        Assert.Equal([recent.Id, shot.Id, old.Id], _media.Query(new MediaFilter { IncludeScreenshots = true }).Select(m => m.Id));
    }

    [Fact]
    public void Filters_by_kind_folder_date_and_on_this_day()
    {
        var a = Add(@"2019\a.jpg", taken: new DateTime(2019, 9, 25, 10, 0, 0));
        var b = Add(@"2021\b.mov", MediaKind.Video, taken: new DateTime(2021, 9, 25, 8, 0, 0), durationMs: 20000);
        var c = Add(@"2021\sub\c.jpg", taken: new DateTime(2021, 3, 1));
        var folder2021 = _media.GetFolders().Single(f => f.Name == "2021").Id;

        Assert.Equal([b.Id], _media.Query(new MediaFilter { Kinds = KindFilter.Videos }).Select(m => m.Id));
        Assert.Equal([b.Id, c.Id], _media.Query(new MediaFilter { FolderId = folder2021 }).Select(m => m.Id));
        Assert.Equal([b.Id], _media.Query(new MediaFilter { FolderId = folder2021, IncludeSubfolders = false }).Select(m => m.Id));
        Assert.Equal([b.Id, a.Id], _media.Query(new MediaFilter { MonthDay = (9, 25) }).Select(m => m.Id));
        Assert.Equal([c.Id], _media.Query(new MediaFilter { From = new DateTime(2021, 1, 1), To = new DateTime(2021, 6, 1) }).Select(m => m.Id));
    }

    [Fact]
    public void Filters_by_explicit_ids()
    {
        var a = Add("a.jpg");
        Add("b.jpg");
        var c = Add("c.jpg");

        Assert.Equal([a.Id, c.Id], _media.Query(new MediaFilter { Ids = [a.Id, c.Id] }).Select(m => m.Id).Order());
        Assert.Empty(_media.Query(new MediaFilter { Ids = [] }));
    }

    [Fact]
    public void Text_search_matches_name_folder_camera_and_tags()
    {
        var wedding = Add(@"Lane Wedding 2023\IMG_9095.HEIC", model: "iPhone 14 Pro");
        var other = Add(@"2024\PXL_20240417.jpg", model: "Pixel 8");
        _collections.AddTag([other.Id], "Grandma");

        Assert.Equal([wedding.Id], _media.Query(new MediaFilter { Text = "wedd" }).Select(m => m.Id));
        Assert.Equal([wedding.Id], _media.Query(new MediaFilter { Text = "iphone" }).Select(m => m.Id));
        Assert.Equal([other.Id], _media.Query(new MediaFilter { Text = "grand" }).Select(m => m.Id));
        Assert.Equal([other.Id], _media.Query(new MediaFilter { Text = "pxl 2024" }).Select(m => m.Id));
        Assert.Empty(_media.Query(new MediaFilter { Text = "\"unbalanced" }));
    }

    [Fact]
    public void Albums_keep_insertion_order_and_support_reordering()
    {
        var a = Add("a.jpg", taken: new DateTime(2020, 1, 1));
        var b = Add("b.jpg", taken: new DateTime(2021, 1, 1));
        var c = Add("c.jpg", taken: new DateTime(2022, 1, 1));
        var album = _collections.CreateAlbum("Trip");

        _collections.AddToAlbum(album, [a.Id, c.Id]);
        _collections.AddToAlbum(album, [b.Id, a.Id]); // a is already in it

        Assert.Equal([a.Id, c.Id, b.Id], _media.Query(new MediaFilter { AlbumId = album }).Select(m => m.Id));

        _collections.MoveInAlbum(album, b.Id, 0);
        Assert.Equal([b.Id, a.Id, c.Id], _media.Query(new MediaFilter { AlbumId = album }).Select(m => m.Id));

        _collections.SetAlbumOrder(album, [c.Id, b.Id, a.Id]);
        Assert.Equal([c.Id, b.Id, a.Id], _media.Query(new MediaFilter { AlbumId = album }).Select(m => m.Id));

        var row = Assert.Single(_collections.GetAlbums());
        Assert.Equal(3, row.Count);
        Assert.Equal(c.Id, row.CoverMediaId);
    }

    [Fact]
    public void Removing_last_use_of_a_tag_deletes_it()
    {
        var a = Add("a.jpg");
        _collections.AddTag([a.Id], "Beach");
        var tag = Assert.Single(_collections.GetTagsFor(a.Id));

        _collections.RemoveTag([a.Id], tag.Id);

        Assert.Empty(_collections.GetTags());
        Assert.Empty(_media.Query(new MediaFilter { Text = "beach" }));
    }

    [Fact]
    public void Delete_removes_media_and_search_rows()
    {
        var a = Add("gone.jpg");
        using (var db = _db.Open())
        using (var tx = db.BeginTransaction())
        {
            _media.Delete(db, tx, [a.Id]);
            tx.Commit();
        }

        Assert.Null(_media.Get(a.Id));
        Assert.Empty(_media.Query(new MediaFilter { Text = "gone" }));
    }

    [Fact]
    public void Changing_filters_keeps_the_same_photo_in_view_or_shows_where_it_would_have_been()
    {
        var day = new DateTime(2024, 6, 1, 12, 0, 0);
        var breakfast = Add("breakfast.jpg", taken: day.AddHours(-4)).Id;
        var hike1 = Add("hike1.jpg", taken: day).Id;
        var hike2 = Add("hike2.jpg", taken: day.AddSeconds(5)).Id;
        var hike3 = Add("hike3.jpg", taken: day.AddSeconds(9)).Id;
        var lunch = Add("lunch.jpg", taken: day.AddHours(1)).Id;
        var sunset = Add("sunset.jpg", taken: day.AddHours(8)).Id;
        var sameTime = Add("sunset2.jpg", taken: day.AddHours(8)).Id;
        var unscored = Add("unscored.jpg", taken: day.AddHours(2)).Id;
        _media.SetQuality([(breakfast, 4.1), (hike1, 5.0), (hike2, 5.6), (hike3, 4.8), (lunch, 4.4), (sunset, 5.9), (sameTime, 5.9)]);
        _media.SetMoments(new Dictionary<long, long> { [hike1] = hike1, [hike2] = hike1, [hike3] = hike1 });
        int Find(MediaFilter filter, long anchor, IReadOnlyList<MediaSummary>? before = null) =>
            KeepInView.Find(_media.Query(filter), Summary(anchor), KeepInView.SortOf(filter), before);
        MediaSummary Summary(long id) => _media.Query(MediaFilter.Timeline).Single(i => i.Id == id);
        List<long> Ids(MediaFilter filter) => _media.Query(filter).Select(i => i.Id).ToList();

        // Still there: the same photo, wherever the filter put it.
        var good = new MediaFilter { MinQuality = 5.0 };
        Assert.Equal(Ids(good).IndexOf(hike2), Find(good, hike2));
        var best = MediaFilter.Timeline with { Order = MediaOrder.BestLooking };
        Assert.Equal(1, Find(best, sunset)); // the same score and time as sunset2, which was added later: newest id first
        Assert.Equal(0, Find(best, sameTime));

        // Gone: the nearest in time, by date (lunch is an hour after hike3, the unscored photo two).
        Assert.Equal(Ids(good).IndexOf(hike2), Find(good, lunch));
        Assert.Equal(Ids(good).IndexOf(hike1), Find(good, breakfast));
        Assert.Equal(Ids(good with { Order = MediaOrder.Oldest }).IndexOf(hike1), Find(good with { Order = MediaOrder.Oldest }, breakfast));
        Assert.Equal(-1, Find(new MediaFilter { Kinds = KindFilter.Videos }, lunch));

        // ...the best of its moment, one per moment.
        var moments = new MediaFilter { OnePerMoment = true };
        Assert.DoesNotContain(hike3, Ids(moments));
        Assert.Equal(Ids(moments).IndexOf(hike2), Find(moments, hike3));
        var deleted = _media.Query(MediaFilter.Timeline).Where(i => i.Id != hike2).ToList(); // the rest of the burst: the nearest
        Assert.Equal(deleted.FindIndex(i => i.Id == hike3), KeepInView.Find(deleted, Summary(hike2), KeepInView.Sort.Newest, null));

        // ...where it would come, best first: each photo's place, with it missing, is where it was.
        var bestOrder = Ids(best);
        Assert.Equal([sameTime, sunset, hike2, hike1, hike3, lunch, breakfast, unscored], bestOrder);
        foreach (var id in bestOrder.Except([hike1, hike2, hike3]))
        {
            var others = _media.Query(best).Where(i => i.Id != id).ToList();
            Assert.Equal(Math.Min(bestOrder.IndexOf(id), others.Count - 1), KeepInView.Find(others, Summary(id), KeepInView.Sort.BestLooking, null));
        }
        var great = best with { MinQuality = 5.1 };
        Assert.Equal(Ids(great).IndexOf(hike2), Find(great, hike1)); // the rest of its moment comes before where it would

        // ...in an album's own order, its nearest neighbour there that's still shown (the next one first).
        var album = _collections.CreateAlbum("Trip");
        _collections.AddToAlbum(album, [sunset, breakfast, lunch, hike1, unscored]);
        var inAlbum = new MediaFilter { AlbumId = album };
        var before = _media.Query(inAlbum);
        var goodInAlbum = inAlbum with { MinQuality = 5.0 };
        Assert.Equal([sunset, hike1], Ids(goodInAlbum));
        Assert.Equal(0, Find(goodInAlbum, breakfast, before)); // sunset just before it, nearer than hike1 two after
        Assert.Equal(1, Find(goodInAlbum, lunch, before)); // hike1 just after it (breakfast before it is gone)
        Assert.Equal(1, Find(goodInAlbum, unscored, before)); // the last: hike1 before it
        Assert.Equal(-1, Find(goodInAlbum, breakfast)); // no list to go by

        Assert.Equal(KeepInView.Sort.Newest, KeepInView.SortOf(MediaFilter.Timeline));
        Assert.Equal(KeepInView.Sort.Newest, KeepInView.SortOf(new MediaFilter { Order = MediaOrder.Listed }));
        Assert.Equal(KeepInView.Sort.Own, KeepInView.SortOf(new MediaFilter { Ids = [1], Order = MediaOrder.Listed }));
        Assert.Equal(KeepInView.Sort.BestLooking, KeepInView.SortOf(inAlbum with { Order = MediaOrder.BestLooking }));
        Assert.Equal(KeepInView.Sort.Own, KeepInView.SortOf(new MediaFilter { Order = MediaOrder.Blurriest }));
    }

    [Fact]
    public void The_photos_filters_hide_between_shown_ones_are_counted_with_similar_shots_grouped()
    {
        var day = new DateTime(2024, 6, 1, 12, 0, 0);
        var ids = Enumerable.Range(0, 10).Select(i => Add($"p{i}.jpg", taken: day.AddMinutes(-i)).Id).ToList(); // newest first
        // p2–p4 a burst, p6–p7 another; p1, p5 and p8 the best.
        _media.SetMoments(new Dictionary<long, long> { [ids[2]] = ids[2], [ids[3]] = ids[2], [ids[4]] = ids[2], [ids[6]] = ids[6], [ids[7]] = ids[6] });
        _media.SetQuality([(ids[1], 6.0), (ids[5], 6.0), (ids[8], 6.0), (ids[2], 4.0), (ids[6], 5.0)]);
        var wider = _media.QueryKeys(MediaFilter.Timeline);
        Assert.Equal(_media.Query(MediaFilter.Timeline).Select(i => i.Id), wider.Select(k => k.Id));
        Assert.Equal(ids[2], wider.Single(k => k.Id == ids[4]).MomentId);

        var shown = _media.Query(new MediaFilter { MinQuality = 5.5 });
        Assert.Equal([ids[1], ids[5], ids[8]], shown.Select(i => i.Id));
        var gaps = new HiddenGaps(wider, shown);
        Assert.Equal([3, 2, 1], shown.Select(i => i.HiddenAfter)); // p2–p4; p6, p7; p9 (none before p1 is counted)
        Assert.Equal([1, 1, 1], shown.Select(i => i.HiddenTilesAfter)); // a burst opens as one
        Assert.Equal([ids[2], ids[3], ids[4]], gaps.IdsAfter(ids[1]));
        Assert.Equal([ids[9]], gaps.IdsAfter(ids[8]));
        Assert.Empty(gaps.IdsAfter(ids[0]));

        // What opening a gap shows: one per moment, the best of it, with the moment's size.
        var opened = _media.Query(new MediaFilter { Ids = gaps.IdsAfter(ids[1]), Order = MediaOrder.Listed, IncludeScreenshots = true, OnePerMoment = true });
        Assert.Equal([(ids[2], 3)], opened.Select(i => (i.Id, i.MomentSize)));

        // A moment a shown photo stands for (one per moment) isn't counted again: its number opens it.
        var best = _media.Query(new MediaFilter { MinQuality = 4.5, OnePerMoment = true });
        Assert.Equal([ids[1], ids[5], ids[6], ids[8]], best.Select(i => i.Id));
        _ = new HiddenGaps(wider, best);
        Assert.Equal([3, 0, 1, 1], best.Select(i => i.HiddenAfter));
        Assert.Equal([1, 0, 0, 1], best.Select(i => i.HiddenTilesAfter)); // p7 is in p6's moment
    }
}
