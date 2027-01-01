using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Similarity;

namespace PhotoGallery.Core.Tests;

public sealed class SimilarityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pg-sim-{Guid.NewGuid():N}");
    private readonly GalleryDatabase _database;
    private readonly MediaRepository _media;
    private readonly EmbeddingRepository _embeddings;

    public SimilarityTests()
    {
        Directory.CreateDirectory(_dir);
        _database = new GalleryDatabase(Path.Combine(_dir, "gallery.db"));
        _database.Migrate();
        _media = new MediaRepository(_database);
        _embeddings = new EmbeddingRepository(_database);
    }

    public void Dispose()
    {
        _database.CloseConnections(); // only this test's database: other test classes run at the same time
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Words_are_merged_by_rank_and_padded_to_77_tokens()
    {
        var vocab = new Dictionary<string, int>
        {
            ["<|startoftext|>"] = 100, ["<|endoftext|>"] = 101,
            ["a</w>"] = 1, ["c"] = 2, ["a"] = 3, ["t</w>"] = 4, ["ca"] = 5, ["cat</w>"] = 6, ["s</w>"] = 7, ["!</w>"] = 8, ["cats</w>"] = 9, ["t"] = 10,
        };
        var tokenizer = new ClipTokenizer(vocab, ["#version: 0.2", "c a", "ca t</w>", "ca t", "cat s</w>"]);

        var ids = tokenizer.Encode("  A   Cat!  cats ");

        Assert.Equal(ClipTokenizer.Length, ids.Length);
        Assert.Equal([100L, 1, 6, 8, 9, 101], ids[..6]);
        Assert.All(ids[6..], id => Assert.Equal(101, id));

        var long_ = tokenizer.Encode(string.Join(' ', Enumerable.Repeat("cat", 200)));
        Assert.Equal(ClipTokenizer.Length, long_.Length);
        Assert.Equal(101, long_[^1]); // truncated, still ends with the end marker
    }

    private static float[] Direction(params (int Index, float Value)[] parts)
    {
        var v = new float[Embedding.Dimensions];
        foreach (var (i, value) in parts) v[i] = value;
        return v;
    }

    [Fact]
    public void Quantized_vectors_keep_cosine_similarity_and_search_finds_the_nearest()
    {
        var a = Embedding.Quantize(Direction((0, 3), (1, 4)));        // (0.6, 0.8)
        var b = Embedding.Quantize(Direction((0, 4), (1, 3)));        // (0.8, 0.6): cos 0.96 with a
        var c = Embedding.Quantize(Direction((2, 1)));                // orthogonal
        Assert.Equal(1, Embedding.Similarity(a, a), 0.01);
        Assert.Equal(0.96, Embedding.Similarity(a, b), 0.01);
        Assert.Equal(0, Embedding.Similarity(a, c), 0.01);

        var index = new SimilarityIndex([10, 20, 30], [.. a, .. b, .. c]);
        var found = index.Search(a, count: 5, minSimilarity: 0.5, except: 10);
        Assert.Equal([20L], found.Select(f => f.Id));
        Assert.Equal([10L, 20, 30], index.Search(a, count: 3).Select(f => f.Id));
        Assert.Equal(b, index.VectorOf(20).ToArray());
    }

    [Fact]
    public void Embeddings_added_later_are_searchable_and_can_be_replaced()
    {
        var index = SimilarityIndex.Empty;
        var x = Embedding.Quantize(Direction((0, 1)));
        var y = Embedding.Quantize(Direction((1, 1)));
        for (var id = 1; id <= 1500; id++) index.Add(id, id == 700 ? x : y); // grows past its first capacity
        Assert.Equal(1500, index.Count);
        Assert.Equal(700, index.Search(x, 1)[0].Id);

        index.Add(700, y);
        Assert.Equal(1500, index.Count);
        Assert.True(index.Search(x, 1)[0].Similarity < 0.1);
    }

    [Fact]
    public void Removed_embeddings_are_no_longer_found()
    {
        var x = Embedding.Quantize(Direction((0, 1)));
        var y = Embedding.Quantize(Direction((1, 1)));
        var index = new SimilarityIndex([1, 2, 3], [.. x, .. y, .. y]);

        index.Remove(1);
        index.Remove(42); // not there

        Assert.Equal(2, index.Count);
        Assert.False(index.Contains(1));
        Assert.Equal([2L, 3], index.Search(y, 5).Select(r => r.Id).Order());
        Assert.Equal(y, index.VectorOf(3).ToArray()); // moved into the freed row
    }

    [Fact]
    public void Removing_items_announces_their_ids()
    {
        var a = Add("a.jpg");
        var b = Add("b.jpg");
        var announced = new List<long>();
        _media.Removed += ids => announced.AddRange(ids);

        _media.Remove([a]);
        _media.RemoveRoot(@"D:\Lib");

        Assert.Equal([a, b], announced);
    }

    [Fact]
    public void People_filter_needs_everyone_chosen_and_dates_sort_both_ways()
    {
        var both = Add("both.jpg");
        var onlyAnne = Add("anne.jpg");
        var nobody = Add("nobody.jpg");
        using (var db = _database.Open())
        {
            var anne = db.ExecuteScalar<long>("INSERT INTO People (Name) VALUES ('Anne') RETURNING Id");
            var emily = db.ExecuteScalar<long>("INSERT INTO People (Name) VALUES ('Emily') RETURNING Id");
            db.Execute("INSERT INTO MediaFaces (MediaId, PersonId) VALUES (@both, @anne), (@both, @emily), (@onlyAnne, @anne)", new { both, onlyAnne, anne, emily });
            db.Execute("UPDATE Media SET DateTaken = Id * 100");
            Assert.Equal([both], _media.Query(new MediaFilter { People = [anne, emily] }).Select(m => m.Id));
            Assert.Equal([onlyAnne, both], _media.Query(new MediaFilter { People = [anne] }).Select(m => m.Id));
        }
        Assert.Equal([both, onlyAnne, nobody], _media.Query(new MediaFilter { Order = MediaOrder.Oldest }).Select(m => m.Id));
        Assert.Equal([nobody, onlyAnne, both], _media.Query(new MediaFilter { Ids = [both, nobody, onlyAnne], Order = MediaOrder.Newest }).Select(m => m.Id));
    }

    [Fact]
    public void Word_search_finds_every_word_best_match_first()
    {
        var cake = Add("birthday cake.jpg");
        Add("cake.jpg");
        var party = Add("birthday party cake at the lake.jpg");
        Assert.Equal([cake, party], _media.SearchWords("birthday cake").Order());
        Assert.Empty(_media.SearchWords("   "));
    }

    [Fact]
    public void Listed_order_keeps_the_order_of_the_ids()
    {
        var a = Add("a.jpg");
        var b = Add("b.jpg");
        var c = Add("c.jpg");
        Assert.Equal([b, c, a], _media.Query(new MediaFilter { Ids = [b, c, a], Order = MediaOrder.Listed }).Select(m => m.Id));
    }

    private long Add(string name, long size = 1, bool hidden = false, MediaKind kind = MediaKind.Photo, bool screenshot = false)
    {
        using var db = _database.Open();
        using var tx = db.BeginTransaction();
        var item = new MediaItem { Path = $@"D:\Lib\{name}", FileName = name, FileSize = size, FileModified = 1, Kind = kind, IsScreenshot = screenshot };
        item.FolderId = _media.EnsureFolder(db, tx, _media.GetFolderIds(), @"D:\Lib", @"D:\Lib");
        _media.Upsert(db, tx, item, @"D:\Lib");
        tx.Commit();
        return item.Id;
    }

    [Fact]
    public void Embeddings_are_stored_loaded_and_redone_when_the_file_changes()
    {
        var beach = Add("beach.jpg");
        var dog = Add("dog.jpg");
        var broken = Add("broken.jpg");
        Assert.Equal([beach, dog, broken], _embeddings.GetBacklog(10).Select(b => b.Id).Order());

        var v1 = Embedding.Quantize(Direction((0, 1)));
        var v2 = Embedding.Quantize(Direction((1, 1)));
        _embeddings.Save([(beach, v1), (dog, v2), (broken, null)]);
        Assert.Empty(_embeddings.GetBacklog(10));
        Assert.Equal((3, 3), _embeddings.GetProgress());

        var index = _embeddings.LoadIndex();
        Assert.Equal(2, index.Count); // the unreadable one isn't searchable
        Assert.Equal(v2, index.VectorOf(dog).ToArray());

        Add("dog.jpg", size: 2); // changed: redone, and not searchable meanwhile
        Assert.Equal([dog], _embeddings.GetBacklog(10).Select(b => b.Id));
        Assert.False(_embeddings.LoadIndex().Contains(dog));
    }

    [Fact]
    public void Utility_score_is_how_much_nearer_a_record_than_a_memory_nudged_by_text_and_faces()
    {
        var receipt = Embedding.Quantize(Direction((0, 1)));
        var beach = Embedding.Quantize(Direction((1, 1)));
        var photo = Embedding.Quantize(Direction((0, 3), (1, 1))); // mostly receipt
        sbyte[][] records = [receipt], memories = [beach];

        var plain = UtilityShots.Score(photo, records, memories, words: 0, faces: 0);
        Assert.Equal(Embedding.Similarity(photo, receipt) - Embedding.Similarity(photo, beach), plain, 1e-9);
        Assert.True(plain > UtilityShots.Threshold);
        Assert.Equal(plain + UtilityShots.TextBonus, UtilityShots.Score(photo, records, memories, UtilityShots.ManyWords, 0), 1e-9);
        Assert.Equal(plain - UtilityShots.FacePenalty, UtilityShots.Score(photo, records, memories, 0, faces: 2), 1e-9);
        Assert.True(UtilityShots.Score(Embedding.Quantize(Direction((1, 1), (0, 0.2f))), records, memories, 0, 0) < UtilityShots.Threshold);
        Assert.Equal((0, Embedding.Similarity(photo, receipt)), UtilityShots.Closest(photo, records));
    }

    [Fact]
    public void Utility_shots_are_scored_once_and_left_out_like_screenshots_unless_chosen_by_hand()
    {
        var receipt = Add("receipt.jpg");
        var beach = Add("beach.jpg");
        var broken = Add("broken.jpg");
        var video = Add("clip.mp4", kind: MediaKind.Video);
        var screenshot = Add("Screenshot 1.png", screenshot: true);
        var v = Embedding.Quantize(Direction((0, 1)));
        _embeddings.Save([(receipt, v), (beach, v), (broken, null), (video, v), (screenshot, v)]);

        // Photos that can be compared (not the unreadable one or the video), with their hints.
        Assert.Equal([receipt, beach, screenshot], _media.GetUtilityBacklog().Select(b => b.Id).Order());
        _media.SetUtility([(receipt, UtilityShots.Threshold + 0.05), (beach, UtilityShots.Threshold - 0.05), (screenshot, -1)]);
        Assert.Empty(_media.GetUtilityBacklog());
        Assert.Equal(3, _media.GetUtilityBacklog(scoredToo: true).Count);
        Assert.Equal((3L, 3L, 1L), _media.GetUtilityProgress());
        Assert.Equal(1, _media.GetStats().UtilityShots);
        Assert.Equal((5L, 3L, 1L, 1L), (_media.GetStats().Total, _media.GetStats().Photos, _media.GetStats().Videos, _media.GetStats().Screenshots));

        List<long> Timeline() => [.. _media.Query(MediaFilter.Timeline).Select(m => m.Id).Order()];
        List<long> OnlyThem() => [.. _media.Query(new MediaFilter { ScreenshotsOnly = true, IncludeScreenshots = true }).Select(m => m.Id).Order()];
        Assert.Equal([beach, broken, video], Timeline());
        Assert.Equal([receipt, screenshot], OnlyThem());
        Assert.True(_media.Get(receipt)!.IsClutter);
        Assert.False(_media.Get(beach)!.IsClutter);
        Assert.True(_media.Get(screenshot)!.IsClutter); // a screenshot, whatever it looks like
        Assert.Equal((2L, 0L), _media.GetUtilityState([receipt, beach, screenshot])); // what the gallery's menu ticks

        // Chosen by hand, either way, even for a screenshot; then left to the app again.
        _media.SetUtilityOverride([receipt, screenshot], false);
        _media.SetUtilityOverride([beach], true);
        Assert.Equal([receipt, broken, video, screenshot], Timeline());
        Assert.Equal([beach], OnlyThem());
        Assert.False(_media.Get(receipt)!.UtilityOverride);
        Assert.True(_media.Get(beach)!.IsClutter);
        Assert.Equal((1L, 1L), _media.GetUtilityState([beach]));
        Assert.Equal((0L, 1L), _media.GetUtilityState([receipt, video]));
        _media.SetUtilityOverride([receipt, beach, screenshot], null);
        Assert.Null(_media.Get(beach)!.UtilityOverride);
        Assert.Equal([beach, broken, video], Timeline());

        // A changed file is scored again once it has a new embedding; so is everything when the scoring changes.
        Add("receipt.jpg", size: 2);
        Assert.Null(_media.Get(receipt)!.Utility);
        Assert.Contains(receipt, Timeline());
        Assert.Empty(_media.GetUtilityBacklog());
        _embeddings.Save([(receipt, v)]);
        Assert.Equal([receipt], _media.GetUtilityBacklog().Select(b => b.Id));
        _media.ResetUtility();
        Assert.Equal(3, _media.GetUtilityBacklog().Count);
    }

    [Fact]
    public void Quality_score_is_the_aesthetic_predictor_on_the_embedding()
    {
        // Worked out in Python from the predictor's five original layers (not the multiplied-out weights) for this
        // embedding as stored: each component ×127.
        var stored = Enumerable.Range(0, Embedding.Dimensions).Select(i => (sbyte)(i * 37 % 255 - 127)).ToArray();
        Assert.Equal(12.185205950313449, PhotoQuality.Score(stored), 1e-3);
        Assert.Equal(5.236645844819847, PhotoQuality.Score(new sbyte[Embedding.Dimensions]), 1e-5); // the bias
        Assert.Throws<ArgumentException>(() => PhotoQuality.Score(new sbyte[10]));

        Assert.Equal(QualityLevel.Any, PhotoQuality.LevelOf(null));
        Assert.Equal(QualityLevel.Any, PhotoQuality.LevelOf(PhotoQuality.Good - 0.01));
        Assert.Equal(QualityLevel.Good, PhotoQuality.LevelOf(PhotoQuality.Good));
        Assert.Equal(QualityLevel.Great, PhotoQuality.LevelOf(PhotoQuality.Best - 0.01));
        Assert.Equal(QualityLevel.Best, PhotoQuality.LevelOf(7));
        Assert.Null(PhotoQuality.Threshold(QualityLevel.Any));
        Assert.Equal(PhotoQuality.Great, PhotoQuality.Threshold(QualityLevel.Great));
    }

    [Fact]
    public void Quality_is_scored_once_filtered_by_level_and_sorted_best_looking_first()
    {
        var sunset = Add("sunset.jpg");
        var family = Add("family.jpg");
        var snapshot = Add("snapshot.jpg");
        var video = Add("clip.mp4", kind: MediaKind.Video);
        var broken = Add("broken.jpg");
        var v = Embedding.Quantize(Direction((0, 1)));
        _embeddings.Save([(sunset, v), (family, v), (snapshot, v), (video, v), (broken, null)]);

        // Photos and videos that can be compared (not the unreadable one).
        Assert.Equal([sunset, family, snapshot, video], _media.GetQualityBacklog().Order());
        _media.SetQuality([(sunset, 5.61234), (family, 5.2), (snapshot, 4.3), (video, 4.95)]);
        Assert.Empty(_media.GetQualityBacklog());
        Assert.Equal(5.612, _media.Get(sunset)!.Quality);
        Assert.Equal((4L, 4L, 2L, 1L), _media.GetQualityProgress());

        List<long> AtLeast(QualityLevel level) =>
            [.. _media.Query(MediaFilter.Timeline with { MinQuality = PhotoQuality.Threshold(level) }).Select(m => m.Id).Order()];
        Assert.Equal([sunset, family, snapshot, video, broken], AtLeast(QualityLevel.Any));
        Assert.Equal([sunset, family, video], AtLeast(QualityLevel.Good));
        Assert.Equal([sunset, family], AtLeast(QualityLevel.Great));
        Assert.Equal([sunset], AtLeast(QualityLevel.Best));
        Assert.Equal(2, _media.Count(MediaFilter.Timeline with { MinQuality = PhotoQuality.Great }));

        // Not scored yet: last.
        Assert.Equal([sunset, family, video, snapshot, broken],
            _media.Query(new MediaFilter { Ids = [broken, snapshot, video, family, sunset], Order = MediaOrder.BestLooking }).Select(m => m.Id));

        // A changed file is scored again once it has a new embedding; so is everything when the scoring changes.
        Add("sunset.jpg", size: 2);
        Assert.Null(_media.Get(sunset)!.Quality);
        Assert.Empty(AtLeast(QualityLevel.Best));
        Assert.Empty(_media.GetQualityBacklog());
        _embeddings.Save([(sunset, v)]);
        Assert.Equal([sunset], _media.GetQualityBacklog());
        Add("family.jpg"); // the same file again: the score stays
        Assert.Equal(5.2, _media.Get(family)!.Quality);
        _media.ResetQuality();
        Assert.Equal(4, _media.GetQualityBacklog().Count);
    }

    [Fact]
    public void A_photo_you_rated_goes_by_its_stars_for_quality_and_best_first()
    {
        var loved = Add("loved.jpg"); // ordinary to the model, but five stars
        var fine = Add("fine.jpg");   // three stars
        var poor = Add("poor.jpg");   // the model loves it, but one star
        var great = Add("great.jpg"); // not rated: its score
        var plain = Add("plain.jpg"); // not rated, ordinary
        _media.SetQuality([(loved, 4.2), (fine, 4.0), (poor, 6.0), (great, 5.2), (plain, 4.5)]);
        _media.SetRating([loved], 5);
        _media.SetRating([fine], 3);
        _media.SetRating([poor], 1);

        List<long> AtLeast(QualityLevel level) =>
            [.. _media.Query(MediaFilter.Timeline with { MinQuality = PhotoQuality.Threshold(level) }).Select(m => m.Id).Order()];
        Assert.Equal([loved, fine, great], AtLeast(QualityLevel.Good));
        Assert.Equal([loved, great], AtLeast(QualityLevel.Great));
        Assert.Equal([loved], AtLeast(QualityLevel.Best));
        Assert.Equal(2, _media.Count(MediaFilter.Timeline with { MinQuality = PhotoQuality.Great }));
        Assert.Equal((3, 4, 5), (PhotoQuality.StarsFor(PhotoQuality.Good), PhotoQuality.StarsFor(PhotoQuality.Great), PhotoQuality.StarsFor(PhotoQuality.Best)));

        // Best first: by level (stars, or else the score), then by score; one or two stars after every photo not rated.
        var best = MediaFilter.Timeline with { Order = MediaOrder.BestLooking };
        var order = _media.Query(best).Select(m => m.Id).ToList();
        Assert.Equal([loved, great, fine, plain, poor], order);
        // Keeping your place agrees: each photo, missing, is placed where it was.
        var all = _media.Query(MediaFilter.Timeline);
        foreach (var id in order)
        {
            var others = _media.Query(best).Where(i => i.Id != id).ToList();
            Assert.Equal(Math.Min(order.IndexOf(id), others.Count - 1),
                KeepInView.Find(others, all.Single(i => i.Id == id), KeepInView.Sort.BestLooking, null));
        }
    }

    [Fact]
    public void Moments_are_similar_shots_taken_one_after_another_and_never_drift_or_run_long()
    {
        var a = Embedding.Quantize(Direction((0, 1)));
        var a2 = Embedding.Quantize(Direction((0, 1), (1, 0.2f))); // cos 0.98 with a
        var b = Embedding.Quantize(Direction((1, 1)));             // something else
        // A series that turns 15° a shot: each like the one before (0.97), the third no longer like the first (0.87).
        sbyte[] Turned(double degrees) => Embedding.Quantize(Direction((2, (float)Math.Cos(degrees * Math.PI / 180)), (3, (float)Math.Sin(degrees * Math.PI / 180))));
        var index = new SimilarityIndex(
            [1, 2, 3, 4, 5, 10, 11, 12, 13, 20, 21, 22, 23],
            [.. a, .. a2, .. b, .. a, .. a, .. a, .. a, .. a, .. a, .. Turned(0), .. Turned(15), .. Turned(30), .. Turned(45)]);
        (long, long)[] photos =
        [
            (1, 0), (2, 30), (3, 60), (4, 90), // 4 is the same shot again, after something else
            (5, 400),                          // the same, but too long after
            (6, 410),                          // no embedding: on its own
            (10, 1000), (11, 1100), (12, 1200), (13, 1310), // each within two minutes, but 13 would make it 310 seconds long
            (20, 2000), (21, 2010), (22, 2020), (23, 2030),
        ];

        var moments = Moments.Find(photos, index);

        Assert.Equal(new Dictionary<long, long>
        {
            [1] = 1, [2] = 1, [4] = 1,
            [10] = 10, [11] = 10, [12] = 10,
            [20] = 20, [21] = 20, [22] = 22, [23] = 22,
        }, moments);
    }

    [Fact]
    public void One_per_moment_shows_the_best_of_each_where_it_was_and_a_moment_shows_them_all()
    {
        var first = Add("burst1.jpg");
        var second = Add("burst2.jpg");
        var third = Add("burst3.jpg");
        var alone = Add("alone.jpg");
        var video = Add("clip.mp4", kind: MediaKind.Video);
        using (var db = _database.Open()) db.Execute("UPDATE Media SET DateTaken = Id * 10");
        Assert.Equal([first, second, third, alone], _media.GetMomentCandidates().Select(c => c.Id)); // photos, in the order taken

        var burst = new Dictionary<long, long> { [first] = first, [second] = first, [third] = first };
        Assert.Equal(3, _media.SetMoments(burst));
        Assert.Equal(0, _media.SetMoments(burst)); // only what changed is written
        Assert.Equal(first, _media.Get(third)!.MomentId);
        Assert.Equal(3, _media.GetMomentSize(first));
        Assert.Equal((1L, 3L), _media.GetMomentStats());
        _media.SetQuality([(second, 5.5), (third, 5.0)]);

        List<(long Id, int Size)> Shown(MediaFilter filter) => [.. _media.Query(filter with { OnePerMoment = true }).Select(m => (m.Id, m.MomentSize))];
        var oldest = new MediaFilter { Order = MediaOrder.Oldest };
        // The best looking stands for the moment, with its size; one on its own is shown as ever.
        Assert.Equal([(second, 3), (alone, 0), (video, 0)], Shown(oldest));
        Assert.Equal(3, _media.Count(oldest with { OnePerMoment = true }));
        // Stars come first.
        _media.SetRating([third], 4);
        Assert.Equal([(third, 3), (alone, 0), (video, 0)], Shown(oldest));
        // Only the ones that match the other filters stand for it, but the size counts all of them (four stars is great, not best).
        Assert.Equal([(second, 3)], Shown(oldest with { MinQuality = PhotoQuality.Best }));
        Assert.Equal([(third, 3)], Shown(oldest with { MinQuality = PhotoQuality.Great }));
        // A moment: all of it, whatever One per moment says.
        Assert.Equal([first, second, third], _media.Query(new MediaFilter { MomentId = first, Order = MediaOrder.Oldest, OnePerMoment = true }).Select(m => m.Id));
        Assert.Equal(3, _media.Count(new MediaFilter { MomentId = first, OnePerMoment = true }));

        // Best looking first, even in an album (which otherwise keeps its own order).
        var collections = new CollectionRepository(_database);
        var album = collections.CreateAlbum("Calendar");
        collections.AddToAlbum(album, [first, second, third]);
        Assert.Equal([first, second, third], _media.Query(new MediaFilter { AlbumId = album }).Select(m => m.Id));
        Assert.Equal([second, third, first], _media.Query(new MediaFilter { AlbumId = album, Order = MediaOrder.BestLooking }).Select(m => m.Id));

        // Grouped again: one left out is on its own once more.
        Assert.Equal(1, _media.SetMoments(new Dictionary<long, long> { [first] = first, [second] = first }));
        Assert.Null(_media.Get(third)!.MomentId);
        Assert.Equal([(second, 2), (third, 0), (alone, 0), (video, 0)], Shown(oldest));
    }
}
