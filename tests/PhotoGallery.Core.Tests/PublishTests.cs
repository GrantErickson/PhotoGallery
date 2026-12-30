using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dapper;
using PhotoGallery.Core.Cloud;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Transcripts;

namespace PhotoGallery.Core.Tests;

/// <summary>Publishing to OneDrive, against an in-memory stand-in for OneDrive's web API (never the real one).</summary>
public sealed partial class PublishTests : IDisposable
{
    private const string Secret = "bearer EwAY-secret";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pg-publish-{Guid.NewGuid():N}");
    private readonly GalleryDatabase _database;
    private readonly MediaRepository _media;
    private readonly CollectionRepository _collections;
    private readonly TranscriptRepository _transcripts;
    private readonly PublishRepository _published;
    private readonly FakeOneDrive _oneDrive = new();

    public PublishTests()
    {
        Directory.CreateDirectory(_dir);
        Log.Initialize(_dir);
        _database = new GalleryDatabase(Path.Combine(_dir, "gallery.db"));
        _database.Migrate();
        _media = new MediaRepository(_database);
        _collections = new CollectionRepository(_database);
        _transcripts = new TranscriptRepository(_database);
        _published = new PublishRepository(_database);
    }

    public void Dispose()
    {
        _database.CloseConnections();
        Directory.Delete(_dir, recursive: true);
    }

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Token : IOneDriveWebToken
    {
        public bool IsConnected => true;
        public Task<string?> GetAsync(bool forceRefresh, CancellationToken ct) => Task.FromResult<string?>(Secret);
    }

    private OneDrivePublisher Publisher(int perPass = 1000) =>
        new(new OneDrivePublishClient(new Token(), _oneDrive), _published) { Pace = TimeSpan.Zero, ChangesPerPass = perPass };

    private static readonly PublishOptions Everything = new(Captions: true, Tags: true, Albums: true, FavoritesMinStars: 5);

    /// <summary>A file in the library that OneDrive has as item "D!{id}" (again: indexed again, as it is now).</summary>
    private long Add(string name, MediaKind kind = MediaKind.Photo, long size = 1000, long modified = 1)
    {
        long id;
        using (var db = _database.Open())
        using (var tx = db.BeginTransaction())
        {
            const string folder = @"D:\OneDrive\Pictures";
            var item = new MediaItem { Path = Path.Combine(folder, name), FileName = name, FileSize = size, FileModified = modified, Kind = kind };
            item.FolderId = _media.EnsureFolder(db, tx, _media.GetFolderIds(), folder, folder);
            _media.Upsert(db, tx, item, folder);
            id = item.Id;
            db.Execute("UPDATE Media SET OneDriveItemId = 'D!' || Id WHERE Id = @id", new { id }, tx);
            tx.Commit();
        }
        _oneDrive.Items[$"D!{id}"] = (name, size);
        return id;
    }

    private long AddVideo(string name, string? said = null)
    {
        var id = Add(name, MediaKind.Video);
        _transcripts.Save(new Transcript(id, TranscriptStatus.Done, said is null ? [] : [new TranscriptSegment(1, 3, said)], "en", "test"));
        return id;
    }

    // ---------- Captions ----------

    [Fact]
    public void A_transcript_becomes_WebVTT_cues_cleaned_for_reading_and_never_overlapping()
    {
        var vtt = CaptionFile.ToWebVtt([
            new(0.5, 4.0, "Hello there."), new(2.5, 2.6, "Um."), new(3.0, 3.1, "Tom & <Jerry> -->"), new(65.25, 70, "[Music]"),
            new(3725.5, 3727, "Bye."),
        ]);
        Assert.Equal(
            "WEBVTT\n\n00:00:00.500 --> 00:00:03.000\nHello there.\n\n00:00:03.000 --> 00:00:03.800\nTom &amp; &lt;Jerry&gt; --&gt;\n\n" +
            "01:02:05.500 --> 01:02:07.000\nBye.\n",
            vtt);
    }

    [Theory]
    [InlineData("en", "en-US")]
    [InlineData("pt", "pt-BR")]
    [InlineData("no", "nb-NO")]
    [InlineData(null, "en-US")]
    [InlineData("haw", "haw")]
    [InlineData("es-MX", "es-MX")]
    public void Whisper_languages_become_the_regional_tags_OneDrive_captions_use(string? language, string tag) =>
        Assert.Equal(tag, CaptionFile.LanguageTag(language));

    [Fact]
    public async Task A_videos_transcript_goes_up_as_captions_the_way_OneDrives_player_uploads_them()
    {
        var video = AddVideo("party.mov", "Happy birthday!");
        AddVideo("quiet.mov"); // no speech: nothing to publish
        Add("photo.jpg");

        var result = await Publisher().RunAsync(Everything, Ct);

        Assert.Equal((1, 0, false), (result.Sent, result.Refused, result.MoreToDo));
        var track = Assert.Single(_oneDrive.Tracks[$"D!{video}"]);
        Assert.Equal((CaptionFile.DisplayName, "en-US", "subtitle"), (track.Name, track.Language, track.Type));
        Assert.Contains("00:00:01.000 --> 00:00:03.000\nHappy birthday!", track.Vtt);
        var upload = _oneDrive.Requests.Single(r => r.Method == "POST");
        Assert.Equal($"/_api/v2.1/drives/D/items/D!{video}/media/transcripts", upload.Path);
        Assert.StartsWith("multipart/related; boundary=", upload.ContentType);
        Assert.Equal("ManageTranscripts", upload.Scenario);

        // Nothing changed: the next pass sends nothing.
        _oneDrive.Requests.Clear();
        Assert.Equal(0, (await Publisher().RunAsync(Everything, Ct)).Sent);
        Assert.DoesNotContain(_oneDrive.Requests, r => r.Method != "GET");
        Assert.Equal(1, _published.GetStatus().Captions);
    }

    [Fact]
    public async Task A_new_transcript_replaces_the_captions_and_a_transcript_without_speech_takes_them_back()
    {
        var video = AddVideo("talk.mov", "First try.");
        await Publisher().RunAsync(Everything, Ct);
        var first = Assert.Single(_oneDrive.Tracks[$"D!{video}"]).Id;
        _oneDrive.Tracks[$"D!{video}"].Add(("mine", "Mine.vtt", "en-US", "subtitle", "")); // the user's own, left alone

        await Task.Delay(5, Ct); // a new transcript is told apart by when it was made
        _transcripts.Save(new Transcript(video, TranscriptStatus.Done, [new(1, 3, "Second try.")], "en", "test"));
        await Publisher().RunAsync(Everything, Ct);
        var tracks = _oneDrive.Tracks[$"D!{video}"];
        Assert.Equal(2, tracks.Count);
        var second = Assert.Single(tracks, t => t.Name == CaptionFile.DisplayName);
        Assert.NotEqual(first, second.Id);
        Assert.Contains("Second try.", second.Vtt);

        _transcripts.Save(new Transcript(video, TranscriptStatus.NoSpeech, [], null, "test"));
        await Publisher().RunAsync(Everything, Ct);
        Assert.Equal("mine", Assert.Single(_oneDrive.Tracks[$"D!{video}"]).Id);
        Assert.Equal(0, _published.GetStatus().Captions);
    }

    [Fact]
    public async Task A_compressed_video_keeps_its_captions_if_OneDrive_kept_them_and_gets_them_again_if_not()
    {
        var video = AddVideo("clip.mov", "Look at that.");
        await Publisher().RunAsync(Everything, Ct);
        var track = Assert.Single(_oneDrive.Tracks[$"D!{video}"]).Id;

        // Compressed in place: the file changes, the transcript moves with it.
        using (var db = _database.Open())
            db.Execute("UPDATE Media SET FileSize = 500, FileModified = 2 WHERE Id = @video; UPDATE Transcripts SET FileSize = 500, FileModified = 2 WHERE MediaId = @video", new { video });
        _oneDrive.Requests.Clear();
        await Publisher().RunAsync(Everything, Ct);
        Assert.Equal(track, Assert.Single(_oneDrive.Tracks[$"D!{video}"]).Id);
        Assert.DoesNotContain(_oneDrive.Requests, r => r.Method != "GET");

        using (var db = _database.Open())
            db.Execute("UPDATE Media SET FileSize = 400 WHERE Id = @video; UPDATE Transcripts SET FileSize = 400 WHERE MediaId = @video", new { video });
        _oneDrive.Tracks[$"D!{video}"].Clear(); // OneDrive dropped them with the new version
        await Publisher().RunAsync(Everything, Ct);
        Assert.Single(_oneDrive.Tracks[$"D!{video}"]);
    }

    [Fact]
    public async Task Captions_going_up_dont_make_a_video_start_over_when_OneDrive_gives_it_a_new_time()
    {
        var video = AddVideo("clip.mov", "Look at that.");
        var photo = Add("photo.jpg");
        using (var db = _database.Open())
            db.Execute(
                """
                UPDATE Media SET Quality = 0.5 WHERE Id IN (@video, @photo);
                INSERT INTO Embeddings (MediaId, FileSize, FileModified, Vector) SELECT Id, FileSize, FileModified, x'01' FROM Media WHERE Id IN (@video, @photo);
                INSERT INTO ThumbPacks (MediaId, Computer, Pack, Offset, Length, FileSize, FileModified, Edited)
                SELECT Id, 'Main', 1, 0, 10, FileSize, FileModified, 0 FROM Media WHERE Id IN (@video, @photo);
                """, new { video, photo });
        await Publisher().RunAsync(Everything, Ct);
        var track = Assert.Single(_oneDrive.Tracks[$"D!{video}"]).Id;

        // Captions in OneDrive give the video a new time there, and the file here takes it: indexed again, at the same size.
        Add("clip.mov", MediaKind.Video, modified: 2);
        Add("photo.jpg", modified: 2);

        Assert.NotNull(_transcripts.Get(video)); // not transcribed again...
        Assert.Empty(_transcripts.GetBacklog(10));
        _oneDrive.Requests.Clear();
        Assert.Equal(0, (await Publisher().RunAsync(Everything, Ct)).Sent); // ...so its captions aren't taken back or sent again
        Assert.DoesNotContain(_oneDrive.Requests, r => r.Method != "GET");
        Assert.Equal(track, Assert.Single(_oneDrive.Tracks[$"D!{video}"]).Id);

        // What it looks like stays with it; a photo's is worked out again, as a photo can change and keep its size.
        using var check = _database.Open();
        Assert.Equal((2L, 2L, 0.5), check.QuerySingle<(long, long, double)>(
            "SELECT (SELECT FileModified FROM Embeddings WHERE MediaId = @video), (SELECT FileModified FROM ThumbPacks WHERE MediaId = @video), Quality FROM Media WHERE Id = @video",
            new { video }));
        Assert.Equal(0, check.ExecuteScalar<long>("SELECT count(*) FROM Embeddings WHERE MediaId = @photo", new { photo }));
        Assert.Null(check.ExecuteScalar<double?>("SELECT Quality FROM Media WHERE Id = @photo", new { photo }));

        // A new size is a new video: started over.
        Add("clip.mov", MediaKind.Video, size: 900, modified: 3);
        Assert.Null(_transcripts.Get(video));
    }

    [Fact]
    public async Task What_OneDrive_turns_down_is_set_aside_until_tried_again_and_the_rest_still_goes()
    {
        var refused = AddVideo("a.mov", "One.");
        var fine = AddVideo("b.mov", "Two.");
        _oneDrive.Refuse = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.Contains($"D!{refused}/") ? HttpStatusCode.BadRequest : null;

        var result = await Publisher().RunAsync(Everything, Ct);

        Assert.Equal((1, 1), (result.Sent, result.Refused));
        Assert.Single(_oneDrive.Tracks[$"D!{fine}"]);
        var status = _published.GetStatus();
        Assert.Equal((1, 0, 1), (status.Captions, status.CaptionsToGo, status.Refused));
        Assert.Contains("No thanks", status.LastRefusal);
        Assert.Equal(0, (await Publisher().RunAsync(Everything, Ct)).Refused); // not asked again

        _oneDrive.Refuse = null;
        _published.RetryRefused();
        await Publisher().RunAsync(Everything, Ct);
        Assert.Single(_oneDrive.Tracks[$"D!{refused}"]);
    }

    [Fact]
    public async Task OneDrive_unreachable_stops_the_pass_and_a_change_its_server_keeps_failing_on_is_set_aside_on_the_third()
    {
        var video = AddVideo("a.mov", "One.");
        _oneDrive.Refuse = r => r.Method == HttpMethod.Post ? HttpStatusCode.InternalServerError : null;
        var publisher = Publisher();

        await Assert.ThrowsAsync<HttpRequestException>(() => publisher.RunAsync(Everything, Ct));
        await Assert.ThrowsAsync<HttpRequestException>(() => publisher.RunAsync(Everything, Ct));
        Assert.Equal(1, (await publisher.RunAsync(Everything, Ct)).Refused);
        Assert.Equal(1, _published.GetStatus().Refused);
        Assert.False(_oneDrive.Tracks.ContainsKey($"D!{video}"));
    }

    [Fact]
    public async Task A_pass_sends_its_share_and_says_theres_more()
    {
        for (var i = 0; i < 5; i++) AddVideo($"v{i}.mov", $"Number {i}.");

        Assert.Equal((2, true), await Run(Publisher(perPass: 2)));
        Assert.Equal((2, true), await Run(Publisher(perPass: 2)));
        Assert.Equal((1, false), await Run(Publisher(perPass: 2)));
        Assert.Equal(5, _oneDrive.Tracks.Count);

        async Task<(int, bool)> Run(OneDrivePublisher publisher)
        {
            var result = await publisher.RunAsync(Everything, Ct);
            return (result.Sent, result.MoreToDo);
        }
    }

    [Fact]
    public async Task Parts_turned_off_send_nothing_and_leave_what_is_in_OneDrive()
    {
        var video = AddVideo("a.mov", "One.");
        var photo = Add("p.jpg");
        _collections.AddTag([photo], "beach");
        await Publisher().RunAsync(Everything, Ct);

        _collections.RemoveTag([photo], _collections.GetTags().Single(t => t.Name == "beach").Id);
        _transcripts.Delete(video);
        _oneDrive.Requests.Clear();
        await Publisher().RunAsync(new PublishOptions(false, false, false, 0), Ct);

        Assert.Empty(_oneDrive.Requests);
        Assert.Single(_oneDrive.Tracks[$"D!{video}"]);
        Assert.Equal(["beach"], _oneDrive.Tags[$"D!{photo}"]);
    }

    // ---------- Tags and favorites ----------

    [Fact]
    public async Task Tags_added_here_are_added_and_removed_in_OneDrive_without_touching_its_own()
    {
        var photo = Add("p.jpg");
        _oneDrive.Tags[$"D!{photo}"] = ["Beach"]; // OneDrive's own
        _collections.AddTag([photo], "Grandma");
        _collections.AddTag([photo], "Lake trip");
        _collections.AddTag([photo], new string('x', 51)); // too long for OneDrive

        await Publisher().RunAsync(Everything, Ct);
        Assert.Equal(["Beach", "Grandma", "Lake trip"], _oneDrive.Tags[$"D!{photo}"].Order());
        var body = JsonNode.Parse(_oneDrive.Requests.Single(r => r.Path.EndsWith("/tags")).Body)!;
        Assert.Equal($"D!{photo}", (string?)body["itemIds"]![0]);

        _collections.RemoveTag([photo], _collections.GetTags().Single(t => t.Name == "Lake trip").Id);
        await Publisher().RunAsync(Everything, Ct);
        Assert.Equal(["Beach", "Grandma"], _oneDrive.Tags[$"D!{photo}"].Order());
    }

    [Fact]
    public async Task Starred_photos_become_favorites_in_batches_and_stop_being_when_unstarred()
    {
        var photos = Enumerable.Range(0, 25).Select(i => Add($"p{i}.jpg")).ToList();
        _media.SetRating(photos, 5);
        _media.SetRating([photos[0]], 4);

        await Publisher().RunAsync(Everything, Ct);
        Assert.Equal(24, _oneDrive.Favorites.Count);
        var adds = _oneDrive.Requests.Where(r => r.Path.EndsWith("/addFavorite")).ToList();
        Assert.Equal([20, 4], adds.Select(r => JsonNode.Parse(r.Body)!["value"]!.AsArray().Count));
        Assert.All(adds, r => Assert.Equal("/personal/D/_api/v2.1/favorites/driveItems/addFavorite", r.Path));

        _media.SetRating([photos[1]], 0);
        await Publisher().RunAsync(Everything, Ct);
        Assert.DoesNotContain($"D!{photos[1]}", _oneDrive.Favorites);
        Assert.Equal(23, _oneDrive.Favorites.Count);

        // 4 stars or more: the 4-star photo too.
        await Publisher().RunAsync(Everything with { FavoritesMinStars = 4 }, Ct);
        Assert.Contains($"D!{photos[0]}", _oneDrive.Favorites);
    }

    // ---------- Albums ----------

    [Fact]
    public async Task An_album_made_here_is_made_in_OneDrive_and_follows_its_changes()
    {
        var a = Add("a.jpg");
        var b = Add("b.jpg", size: 2000);
        var c = Add("c.jpg", size: 3000);
        var album = _collections.CreateAlbum("Lake trip");
        _collections.AddToAlbum(album, [a, b]);

        await Publisher().RunAsync(Everything, Ct);
        var (id, made) = Assert.Single(_oneDrive.Albums);
        Assert.Equal("Lake trip", made.Name);
        Assert.Equal(["a.jpg", "b.jpg"], made.Children.Select(k => k.Name));
        Assert.Equal("CreateAlbum", _oneDrive.Requests.Single(r => r.Path.EndsWith("/oneDrive.createAsync")).Scenario);

        _collections.AddToAlbum(album, [c]);
        _collections.RemoveFromAlbum(album, [a]);
        _collections.RenameAlbum(album, "Lake trip 2026");
        using (var db = _database.Open()) db.Execute("UPDATE Albums SET CoverMediaId = @c", new { c });
        await Publisher().RunAsync(Everything, Ct);

        Assert.Equal("Lake trip 2026", made.Name);
        Assert.Equal(["b.jpg", "c.jpg"], made.Children.Select(k => k.Name));
        Assert.Equal(made.Children.Single(k => k.Name == "c.jpg").Id, made.Cover); // by the album's own id for its copy
        var removal = JsonNode.Parse(_oneDrive.Requests.Single(r => r.Body.Contains("@oneDrive.removed")).Body)!["value"]![0]!;
        Assert.Equal("deleted", (string?)removal["@oneDrive.removed"]);

        _oneDrive.Requests.Clear();
        await Publisher().RunAsync(Everything, Ct);
        Assert.DoesNotContain(_oneDrive.Requests, r => r.Method != "GET");

        _collections.DeleteAlbum(album);
        await Publisher().RunAsync(Everything, Ct);
        Assert.False(_oneDrive.Albums.ContainsKey(id));
        Assert.Equal(0, _published.GetStatus().Albums);
    }

    [Fact]
    public async Task A_video_in_an_album_gets_its_captions_before_the_album_copies_it_ahead_of_the_other_videos()
    {
        for (var i = 0; i < 5; i++) AddVideo($"other{i}.mov", "Elsewhere.");
        var video = AddVideo("in-album.mov", "In the album.");
        var photo = Add("p.jpg");
        _collections.AddTag([photo], "Party");
        _collections.AddToAlbum(_collections.CreateAlbum("Party"), [video, photo]);

        var result = await Publisher(perPass: 3).RunAsync(Everything, Ct);

        Assert.True(result.MoreToDo);
        Assert.Equal(
            ["/_api/v2.1/drives/D/tags", $"/_api/v2.1/drives/D/items/D!{video}/media/transcripts", "/personal/D/_api/v2.1/drives/D/albums/oneDrive.createAsync"],
            _oneDrive.Requests.Where(r => r.Method == "POST").Select(r => r.Path));
    }

    [Fact]
    public async Task A_second_photo_with_the_same_name_is_found_in_the_album_by_its_size()
    {
        var first = Add(@"IMG_0001.JPG", size: 1000);
        long second;
        using (var db = _database.Open())
        using (var tx = db.BeginTransaction())
        {
            const string folder = @"D:\OneDrive\Pictures\2019";
            var item = new MediaItem { Path = Path.Combine(folder, "IMG_0001.JPG"), FileName = "IMG_0001.JPG", FileSize = 2000, FileModified = 1, Kind = MediaKind.Photo };
            item.FolderId = _media.EnsureFolder(db, tx, _media.GetFolderIds(), folder, @"D:\OneDrive\Pictures");
            _media.Upsert(db, tx, item, folder);
            second = item.Id;
            db.Execute("UPDATE Media SET OneDriveItemId = 'D!' || Id WHERE Id = @second", new { second }, tx);
            tx.Commit();
        }
        _oneDrive.Items[$"D!{second}"] = ("IMG_0001.JPG", 2000);
        var album = _collections.CreateAlbum("Same names");
        _collections.AddToAlbum(album, [first, second]);
        await Publisher().RunAsync(Everything, Ct);
        var made = _oneDrive.Albums.Values.Single();
        Assert.Equal(["IMG_0001.JPG", "IMG_0001 1.JPG"], made.Children.Select(k => k.Name)); // OneDrive's rename

        _collections.RemoveFromAlbum(album, [second]);
        await Publisher().RunAsync(Everything, Ct);
        Assert.Equal([1000L], made.Children.Select(k => k.Size));
    }

    [Fact]
    public async Task An_album_deleted_in_OneDrive_isnt_made_again_until_tried_again()
    {
        var a = Add("a.jpg");
        var b = Add("b.jpg");
        var album = _collections.CreateAlbum("Trip");
        _collections.AddToAlbum(album, [a]);
        await Publisher().RunAsync(Everything, Ct);
        _oneDrive.Albums.Clear(); // deleted on OneDrive's website

        _collections.AddToAlbum(album, [b]);
        var result = await Publisher().RunAsync(Everything, Ct);
        Assert.Equal(1, result.Refused);
        Assert.Empty(_oneDrive.Albums);
        var status = _published.GetStatus();
        Assert.Equal((0, 1), (status.Albums, status.Refused));
        Assert.Contains("deleted in OneDrive", status.LastRefusal);

        _published.RetryRefused();
        await Publisher().RunAsync(Everything, Ct);
        Assert.Equal(["a.jpg", "b.jpg"], _oneDrive.Albums.Values.Single().Children.Select(k => k.Name));
    }

    // ---------- Sharing one album ----------

    private static readonly PublishOptions Nothing = new(Captions: false, Tags: false, Albums: false, FavoritesMinStars: 0);

    [Fact]
    public async Task An_album_shared_on_its_own_goes_to_OneDrive_with_albums_off_follows_its_changes_and_goes_when_deleted()
    {
        var a = Add("a.jpg");
        var b = Add("b.jpg");
        var shared = _collections.CreateAlbum("Shared");
        _collections.AddToAlbum(shared, [a]);
        _collections.AddToAlbum(_collections.CreateAlbum("Not shared"), [b]);

        await Publisher().RunAsync(Nothing, Ct);
        Assert.Empty(_oneDrive.Albums);

        _published.ChooseAlbum(shared);
        await Publisher().RunAsync(Nothing, Ct);
        var made = Assert.Single(_oneDrive.Albums).Value;
        Assert.Equal("Shared", made.Name);
        Assert.Equal(["a.jpg"], made.Children.Select(k => k.Name));

        _collections.AddToAlbum(shared, [b]);
        await Publisher().RunAsync(Nothing, Ct);
        Assert.Equal(["a.jpg", "b.jpg"], made.Children.Select(k => k.Name));

        _collections.DeleteAlbum(shared);
        await Publisher().RunAsync(Nothing, Ct);
        Assert.Empty(_oneDrive.Albums);
        Assert.False(_published.HasChosenAlbums());
    }

    [Fact]
    public async Task With_albums_off_one_published_before_is_left_alone_even_when_deleted_here()
    {
        var a = Add("a.jpg");
        var before = _collections.CreateAlbum("Before");
        _collections.AddToAlbum(before, [a]);
        await Publisher().RunAsync(Everything, Ct);

        var shared = _collections.CreateAlbum("Shared");
        _collections.AddToAlbum(shared, [a]);
        _published.ChooseAlbum(shared);
        _collections.DeleteAlbum(before);
        await Publisher().RunAsync(Nothing, Ct);

        Assert.Equal(["Before", "Shared"], _oneDrive.Albums.Values.Select(x => x.Name).Order());
    }

    [Fact]
    public async Task A_new_album_never_takes_the_id_of_one_deleted_here_that_OneDrive_still_has()
    {
        var a = Add("a.jpg");
        var b = Add("b.jpg");
        var family = _collections.CreateAlbum("Family");
        _collections.AddToAlbum(family, [a]);
        _published.ChooseAlbum(family);
        await Publisher().RunAsync(Nothing, Ct);
        var familyInOneDrive = Assert.Single(_oneDrive.Albums).Key;

        // Deleted, and a new one made before the next pass: SQLite alone would give it the same id, and it would
        // take over the family's album in OneDrive.
        _collections.DeleteAlbum(family);
        var work = _collections.CreateAlbum("Work");
        Assert.NotEqual(family, work);
        _collections.AddToAlbum(work, [b]);
        _published.ChooseAlbum(work);
        await Publisher().RunAsync(Nothing, Ct);

        var (id, made) = Assert.Single(_oneDrive.Albums);
        Assert.NotEqual(familyInOneDrive, id);
        Assert.Equal("Work", made.Name);
        Assert.Equal(["b.jpg"], made.Children.Select(k => k.Name));
    }

    [Fact]
    public async Task Sharing_an_album_OneDrive_deleted_puts_it_back()
    {
        var a = Add("a.jpg");
        var album = _collections.CreateAlbum("Trip");
        _collections.AddToAlbum(album, [a]);
        _published.ChooseAlbum(album);
        await Publisher().RunAsync(Nothing, Ct);
        _oneDrive.Albums.Clear(); // deleted on OneDrive's website
        _collections.AddToAlbum(album, [Add("b.jpg")]);
        Assert.Equal(1, (await Publisher().RunAsync(Nothing, Ct)).Refused);
        Assert.Contains("deleted in OneDrive", _published.GetAlbumRefusal(album));

        _published.ChooseAlbum(album); // Share again
        Assert.Null(_published.GetAlbumRefusal(album));
        await Publisher().RunAsync(Nothing, Ct);
        Assert.Equal(["a.jpg", "b.jpg"], _oneDrive.Albums.Values.Single().Children.Select(k => k.Name));
    }

    [Fact]
    public async Task A_shared_albums_address_is_only_ever_OneDrives_own()
    {
        var album = _collections.CreateAlbum("Trip");
        _collections.AddToAlbum(album, [Add("a.jpg")]);
        _published.ChooseAlbum(album);
        var publisher = Publisher();
        await publisher.RunAsync(Nothing, Ct);
        var published = _published.GetPublishedAlbum(album)!;
        Assert.Equal((1, 1), _published.GetAlbumCoverage(album));

        Assert.Equal($"https://onedrive.live.com/?id={published.OneDriveAlbumId}", await publisher.GetAlbumWebUrlAsync(published, Ct));
        _oneDrive.WebUrl = _ => "https://example.com/onedrive.live.com";
        Assert.Equal("", await publisher.GetAlbumWebUrlAsync(published, Ct));
        _oneDrive.WebUrl = _ => null;
        Assert.Equal("", await publisher.GetAlbumWebUrlAsync(published, Ct));
        _oneDrive.Albums.Clear();
        Assert.Null(await publisher.GetAlbumWebUrlAsync(published, Ct));
    }

    [Theory]
    [InlineData("https://onedrive.live.com/?id=D!s123&cid=D", true)]
    [InlineData("https://1drv.ms/a/s!AbC", true)]
    [InlineData("https://photos.onedrive.com/album/D!s123", true)]
    [InlineData("https://my.microsoftpersonalcontent.com/personal/d/x", true)]
    [InlineData("http://onedrive.live.com/", false)]
    [InlineData("https://onedrive.live.com.example.com/", false)]
    [InlineData("https://notonedrive.com/", false)]
    [InlineData("https://someone@onedrive.live.com/", false)]
    [InlineData("file:///C:/Windows/notepad.exe", false)]
    [InlineData("ms-settings:privacy", false)]
    public void Only_OneDrives_website_is_opened_from_what_OneDrive_returns(string url, bool opened) =>
        Assert.Equal(opened, OneDrivePublishClient.IsOneDriveWebsite(url));

    // ---------- The client ----------

    [Fact]
    public async Task The_client_only_ever_calls_OneDrives_API_host_and_only_with_OneDrive_ids()
    {
        var client = new OneDrivePublishClient(new Token(), _oneDrive);
        await Assert.ThrowsAsync<ArgumentException>(() => client.ChangeTagsAsync("D!1/../../x", ["a"], [], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => client.AddFavoritesAsync(["D!1", "E!2"], Ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => client.AddFavoritesAsync(Enumerable.Range(0, 21).Select(i => $"D!{i}").ToList(), Ct));
        Assert.Empty(_oneDrive.Requests);
    }

    // ---------- OneDrive, in memory ----------

    private sealed record Request(string Method, string Path, string Body, string? Scenario, string? ContentType);

    private sealed class Album
    {
        public string Name { get; set; } = "";
        public string? Cover { get; set; }
        public List<(string Id, string Name, long Size)> Children { get; } = [];
    }

    /// <summary>OneDrive's web API as far as publishing uses it: tracks, tags, favorites and albums (which hold copies).</summary>
    private sealed partial class FakeOneDrive : HttpMessageHandler
    {
        public Dictionary<string, (string Name, long Size)> Items { get; } = [];
        public Dictionary<string, List<(string Id, string Name, string Language, string Type, string Vtt)>> Tracks { get; } = [];
        public Dictionary<string, List<string>> Tags { get; } = [];
        public HashSet<string> Favorites { get; } = [];
        public Dictionary<string, Album> Albums { get; } = [];
        public List<Request> Requests { get; } = [];
        public Func<HttpRequestMessage, HttpStatusCode?>? Refuse { get; set; }
        /// <summary>The webUrl an album has (null: none given).</summary>
        public Func<string, string?> WebUrl { get; set; } = id => $"https://onedrive.live.com/?id={id}";
        private int _next;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("my.microsoftpersonalcontent.com", request.RequestUri!.Host);
            Assert.Equal(Secret, request.Headers.GetValues("Authorization").Single());
            var path = request.RequestUri.AbsolutePath;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new Request(request.Method.Method, path, body,
                request.Headers.TryGetValues("Scenario", out var s) ? s.Single() : null, request.Content?.Headers.ContentType?.ToString()));
            if (Refuse?.Invoke(request) is { } refusal) return Json(refusal, """{"error":{"message":"No thanks"}}""");
            var json = body.Length > 0 && body[0] == '{' ? JsonNode.Parse(body) : null;
            Match m;
            switch (request.Method.Method)
            {
                case "GET" when path.EndsWith("/drive"):
                    return Json(HttpStatusCode.OK, """{"id":"D"}""");
                case "GET" when (m = TracksPath().Match(path)).Success:
                    var tracks = Tracks.GetValueOrDefault(m.Groups[1].Value) ?? [];
                    return Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { value = tracks.Select(t => new { id = t.Id, displayName = t.Name, languageTag = t.Language }) }));
                case "POST" when (m = TracksPath().Match(path)).Success:
                    var details = JsonNode.Parse(Regex.Match(body, "Content-Type: application/json\r\n\r\n(.*?)\r\n--").Groups[1].Value)!;
                    var vtt = Regex.Match(body, "Content-Type: text/vtt\r\n\r\n(.*)\r\n--", RegexOptions.Singleline).Groups[1].Value;
                    Assert.Equal("cid:content", (string?)details["@microsoft.graph.sourceUrl"]);
                    var trackId = $"t{++_next}";
                    (Tracks.TryGetValue(m.Groups[1].Value, out var list) ? list : Tracks[m.Groups[1].Value] = [])
                        .Add((trackId, (string)details["displayName"]!, (string)details["languageTag"]!, (string)details["transcriptType"]!, vtt));
                    return Json(HttpStatusCode.Created, JsonSerializer.Serialize(new { id = trackId }));
                case "DELETE" when (m = TrackPath().Match(path)).Success:
                    return Tracks.GetValueOrDefault(m.Groups[1].Value)?.RemoveAll(t => t.Id == m.Groups[2].Value) > 0
                        ? new HttpResponseMessage(HttpStatusCode.NoContent)
                        : Json(HttpStatusCode.NotFound, "{}");
                case "POST" when path == "/_api/v2.1/drives/D/tags":
                    foreach (var item in json!["itemIds"]!.AsArray().Select(i => (string)i!))
                    {
                        var tags = Tags.TryGetValue(item, out var t) ? t : Tags[item] = [];
                        tags.AddRange(json["tagsToAdd"]!.AsArray().Select(n => (string)n!["name"]!));
                        foreach (var gone in json["tagsToDelete"]!.AsArray()) tags.Remove((string)gone!["name"]!);
                    }
                    return Json(HttpStatusCode.OK, "{}");
                case "POST" when path.EndsWith("/favorites/driveItems/addFavorite"):
                    foreach (var item in json!["value"]!.AsArray()) Favorites.Add((string)item!["id"]!);
                    return Json(HttpStatusCode.OK, "{}");
                case "POST" when path.EndsWith("/favorites/driveItems/removeFavorite"):
                    foreach (var item in json!["value"]!.AsArray()) Favorites.Remove((string)item!["id"]!);
                    return Json(HttpStatusCode.OK, "{}");
                case "POST" when path == "/personal/D/_api/v2.1/drives/D/albums/oneDrive.createAsync":
                    var albumId = $"D!album{++_next}";
                    Albums[albumId] = new Album { Name = (string)json!["name"]! };
                    foreach (var child in json["children"]!.AsArray()) Copy(Albums[albumId], (string)child!["id"]!);
                    return Json(HttpStatusCode.Accepted, JsonSerializer.Serialize(new { id = albumId, name = Albums[albumId].Name }));
                case "POST" when (m = ManagePath().Match(path)).Success:
                    if (!Albums.TryGetValue(m.Groups[1].Value, out var managed)) return Json(HttpStatusCode.NotFound, "{}");
                    foreach (var entry in json!["value"]!.AsArray())
                        if ((string?)entry!["@oneDrive.removed"] == "deleted") managed.Children.RemoveAll(k => k.Id == (string)entry["id"]!);
                        else Copy(managed, (string)entry["id"]!);
                    return Json(HttpStatusCode.OK, "{}");
                case "PATCH" when (m = AlbumPath().Match(path)).Success:
                    if (!Albums.TryGetValue(m.Groups[1].Value, out var patched)) return Json(HttpStatusCode.NotFound, "{}");
                    if (json!["name"] is { } name) patched.Name = (string)name!;
                    if (json["mediaAlbum"]?["coverImageId"] is { } cover)
                    {
                        if (patched.Children.All(k => k.Id != (string)cover!)) return Json(HttpStatusCode.BadRequest, "{}");
                        patched.Cover = (string)cover!;
                    }
                    return Json(HttpStatusCode.OK, "{}");
                case "GET" when (m = AlbumPath().Match(path)).Success:
                    return Albums.ContainsKey(m.Groups[1].Value)
                        ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { id = m.Groups[1].Value, webUrl = WebUrl(m.Groups[1].Value) }))
                        : Json(HttpStatusCode.NotFound, "{}");
                case "DELETE" when (m = AlbumPath().Match(path)).Success:
                    return Albums.Remove(m.Groups[1].Value) ? new HttpResponseMessage(HttpStatusCode.NoContent) : Json(HttpStatusCode.NotFound, "{}");
                case "GET" when (m = ChildrenPath().Match(path)).Success:
                    return Albums.TryGetValue(m.Groups[1].Value, out var listed)
                        ? Json(HttpStatusCode.OK, JsonSerializer.Serialize(new { value = listed.Children.Select(k => new { id = k.Id, name = k.Name, size = k.Size }) }))
                        : Json(HttpStatusCode.NotFound, "{}");
            }
            return Json(HttpStatusCode.NotFound, """{"error":{"message":"Not a call OneDrive knows"}}""");
        }

        /// <summary>An album holds its own copy of each photo; a name already in it gets " 1" (it's a folder).</summary>
        public void Copy(Album album, string itemId)
        {
            var (name, size) = Items[itemId];
            if (album.Children.Any(k => k.Name == name)) name = $"{Path.GetFileNameWithoutExtension(name)} 1{Path.GetExtension(name)}";
            album.Children.Add(($"D!copy{++_next}", name, size));
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        [GeneratedRegex("/items/([^/]+)/media/transcripts$")]
        private static partial Regex TracksPath();

        [GeneratedRegex("/items/([^/]+)/media/transcripts/([^/]+)$")]
        private static partial Regex TrackPath();

        [GeneratedRegex("^/personal/D/_api/v2.1/drives/D/albums/([^/]+)/oneDrive.manageItems$")]
        private static partial Regex ManagePath();

        [GeneratedRegex("^/_api/v2.1/drives/D/albums/([^/]+)$")]
        private static partial Regex AlbumPath();

        [GeneratedRegex("^/_api/v2.1/drives/D/albums/([^/]+)/children$")]
        private static partial Regex ChildrenPath();
    }
}
