using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Cloud;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Tests;

public sealed class OneDrivePeopleTests : IDisposable
{
    private const string Api = "https://my.microsoftpersonalcontent.com/_api/v2.1";
    private const string Secret = "bearer EwAY-secret";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"pg-people-{Guid.NewGuid():N}");
    private readonly GalleryDatabase _database;
    private readonly MediaRepository _media;
    private readonly PeopleRepository _people;

    public OneDrivePeopleTests()
    {
        Directory.CreateDirectory(_dir);
        Log.Initialize(_dir);
        _database = new GalleryDatabase(Path.Combine(_dir, "gallery.db"));
        _database.Migrate();
        _media = new MediaRepository(_database);
        _people = new PeopleRepository(_database);
    }

    public void Dispose()
    {
        _database.CloseConnections(); // only this test's database: other test classes run at the same time
        Directory.Delete(_dir, recursive: true);
    }

    private sealed class Token : IOneDriveWebToken
    {
        public bool IsConnected => true;
        public Task<string?> GetAsync(bool forceRefresh, CancellationToken ct) => Task.FromResult<string?>(Secret);
    }

    /// <summary>Answers by URL: the first route whose key the URL contains.</summary>
    private sealed class Server(Func<string, string?> route) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            var body = route(Uri.UnescapeDataString(request.RequestUri!.ToString()));
            return Task.FromResult(body is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private static string Person(string id, string? name, int count = 1, bool hidden = false) => JsonSerializer.Serialize(new
    {
        id, photoCount = count, isHidden = hidden, representativeItemId = "D!rep-" + id,
        identity = new { user = new { displayName = name, id } },
    });

    private static string Face(string faceId, string personId, int left, int top, int width, int height) =>
        JsonSerializer.Serialize(new
        {
            id = faceId, boundingBoxLeft = left, boundingBoxTop = top, boundingBoxWidth = width, boundingBoxHeight = height,
            recognizedEntity = new { id = personId },
        });

    private static string Photo(string itemId, string folder, string name, string etag, params string[] faces) =>
        $$"""
        {"@odata.etag":"{{etag}}","id":"{{itemId}}","name":"{{name}}",
         "parentReference":{"driveId":"D","path":"/drives/D/root:/{{folder}}"},
         "image":{"width":4000,"height":3000},"photo":{"orientation":"1"},
         "detectedEntities":[{{string.Join(",", faces)}}]}
        """;

    private static string Page(string? next, params string[] values) =>
        "{\"value\":[" + string.Join(",", values) + "]" + (next is null ? "" : ",\"@odata.nextLink\":" + JsonSerializer.Serialize(next)) + "}";

    private long AddPhoto(string path, string? contentId = null)
    {
        using var db = _database.Open();
        using var tx = db.BeginTransaction();
        var folder = Path.GetDirectoryName(path)!;
        var item = new MediaItem { Path = path, FileName = Path.GetFileName(path), FileSize = 1, FileModified = 1, Kind = MediaKind.Photo, ContentId = contentId };
        item.FolderId = _media.EnsureFolder(db, tx, _media.GetFolderIds(), folder, @"D:\OneDrive\Pictures");
        _media.Upsert(db, tx, item, folder);
        tx.Commit();
        return item.Id;
    }

    private OneDriveFaceSync Sync(Server server, int newestRetaken = 2000) =>
        new(new OneDrivePeopleClient(new Token(), server) { PageDelay = TimeSpan.Zero }, _database, _media,
            new AppSettings { OneDriveRoot = @"D:\OneDrive" }) { NewestRetaken = newestRetaken };

    [Fact]
    public void Photos_parse_into_long_side_fractions_and_a_relative_folder()
    {
        using var json = JsonDocument.Parse(Photo("D!1", "Pictures/Camera%20Roll/2026", "a.jpg", "e1",
            Face("f0", "p1", 1000, 750, 400, 300), """{"id":"f1","boundingBoxLeft":1,"boundingBoxTop":1,"boundingBoxWidth":1,"boundingBoxHeight":1}"""));

        var photo = OneDrivePeopleClient.ParsePhoto(json.RootElement)!;

        Assert.Equal("Pictures/Camera Roll/2026", photo.FolderPath);
        Assert.False(photo.IsLive);
        var face = Assert.Single(photo.Faces); // a face without a person is skipped
        Assert.Equal(["no person"], photo.LeftOut); // and said to be
        Assert.Equal("p1", face.PersonId);
        Assert.Equal(new FaceBox(0.25, 0.1875, 0.1, 0.075), face.Box); // 4000 × 3000: all over 4000
        Assert.Equal((1000.0, 750.0, 400.0, 300.0), face.Box.In(4000, 3000));
        // An iPhone HEIC OneDrive calls 4032 × 3024 that displays cropped to 4032 × 2268: same long side, same pixels.
        Assert.Equal(1000 * 4032 / 4000.0, face.Box.In(4032, 2268).X, 6);

        // A listing without the photo's size: its faces can't be placed, and are said to be left out.
        using var sizeless = JsonDocument.Parse(Photo("D!2", "Pictures", "b.heic", "e2", Face("f2", "p1", 10, 10, 50, 50))
            .Replace("\"image\":{\"width\":4000,\"height\":3000},", ""));
        var noSize = OneDrivePeopleClient.ParsePhoto(sizeless.RootElement)!;
        Assert.Empty(noSize.Faces);
        Assert.Empty(noSize.LeftOut);
        Assert.Single(noSize.Unplaced); // kept, for the library's own size to place

        // The library's size places it: fractions of the long side, whichever way round the sides are given.
        Assert.Equal(new FaceBox(0.0025, 0.0025, 0.0125, 0.0125), Assert.Single(noSize.PlacedIn(3000, 4000).Faces).Box);
        Assert.Equal(noSize.PlacedIn(3000, 4000).Faces, noSize.PlacedIn(4000, 3000).Faces);
        Assert.Empty(noSize.PlacedIn(4000, 3000).LeftOut);
        // A box that doesn't fit a picture that size was measured in another one: left out, as when the size isn't known.
        foreach (var (width, height) in new[] { (40, 30), (4000, 55), (0, 0) })
        {
            var not = noSize.PlacedIn(width, height);
            Assert.Empty(not.Faces);
            Assert.Equal(["no photo size"], not.LeftOut);
        }
    }

    [Fact]
    public void A_read_says_which_step_it_is_on_and_how_far_through()
    {
        var was = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");
        try
        {
            // The first step says another follows, so a count starting again isn't taken for starting over.
            Assert.Equal("OneDrive, step 1 of 2: reading tags… (one more step follows)", ReadProgress.Text(1, 2, "reading tags", null, 318420, "files in OneDrive"));
            Assert.Equal("OneDrive, step 1 of 2: reading tags… 120,000 of about 318,420 files in OneDrive (37%)",
                ReadProgress.Text(1, 2, "reading tags", 120000, 318420, "files in OneDrive"));
            Assert.Equal("OneDrive, step 2 of 2: reading people and faces…", ReadProgress.Text(2, 2, "reading people and faces", null, null, "photos in OneDrive"));
            // Never read to the end before: only the count. More than last time: not yet done.
            Assert.Equal("OneDrive, step 2 of 2: reading people and faces… 5,000 photos in OneDrive",
                ReadProgress.Text(2, 2, "reading people and faces", 5000, null, "photos in OneDrive"));
            Assert.EndsWith("(99%)", ReadProgress.Text(2, 2, "reading people and faces", 270000, 268534, "photos in OneDrive"));
            // One step alone isn't numbered.
            Assert.Equal("OneDrive: checking for new faces… 2,000 photos in OneDrive", ReadProgress.Text(1, 1, "checking for new faces", 2000, null, "photos in OneDrive"));
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = was; }
    }

    [Fact]
    public async Task A_run_says_whose_faces_changed_so_only_their_pictures_are_made_again()
    {
        AddPhoto(@"D:\OneDrive\Pictures\2024\a.jpg");
        AddPhoto(@"D:\OneDrive\Pictures\2024\b.jpg");
        var ct = TestContext.Current.CancellationToken;
        var moved = false;
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities") => Page(null, Person("emily", "Emily", 1), Person("sam", "Sam", 1)),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!a", "Pictures/2024", "a.jpg", "e1", Face("f-a", "emily", 1000, 1000, 500, 500)),
                Photo("D!b", "Pictures/2024", "b.jpg", moved ? "e3" : "e2", Face("f-b", "sam", moved ? 2000 : 1000, 1000, 500, 500))),
            _ => null,
        });
        long Id(string name)
        {
            using var db = _database.Open();
            return db.QuerySingle<long>("SELECT Id FROM People WHERE Name = @name", new { name });
        }

        var first = Sync(server);
        await first.RunAsync(fullScan: true, ct: ct);
        Assert.Equal([Id("Emily"), Id("Sam")], first.PeopleChanged.Order());

        var same = Sync(server); // nothing new: everyone's picture stays
        await same.RunAsync(fullScan: true, ct: ct);
        Assert.Empty(same.PeopleChanged);
        Assert.False(same.EveryoneChanged);

        moved = true; // Sam's face is somewhere else in the photo now
        var after = Sync(server);
        await after.RunAsync(fullScan: true, ct: ct);
        Assert.Equal([Id("Sam")], after.PeopleChanged);
        Assert.False(after.EveryoneChanged);
    }

    [Fact]
    public async Task Faces_OneDrive_lists_without_the_photos_size_are_placed_by_the_librarys()
    {
        var known = AddPhoto(@"D:\OneDrive\Pictures\2024\known.heic");
        var small = AddPhoto(@"D:\OneDrive\Pictures\2024\small.heic");
        AddPhoto(@"D:\OneDrive\Pictures\2024\unread.heic"); // the library hasn't read its size
        using (var db = _database.Open())
        {
            db.Execute("UPDATE Media SET Width = 3024, Height = 4032 WHERE Id = @known", new { known });
            db.Execute("UPDATE Media SET Width = 320, Height = 240 WHERE Id = @small", new { small });
        }
        string Sizeless(string name) =>
            Photo("D!" + name, "Pictures/2024", name + ".heic", "e", Face("f-" + name, "emily", 1008, 2016, 504, 504))
                .Replace("\"image\":{\"width\":4000,\"height\":3000},", "");
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities") => Page(null, Person("emily", "Emily", 3)),
            _ when url.Contains("items/root/items") => Page(null, Sizeless("known"), Sizeless("small"), Sizeless("unread")),
            _ => null,
        });

        var sync = Sync(server);
        var result = await sync.RunAsync(fullScan: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Faces);
        using var read = _database.Open();
        var face = read.QuerySingle<(long MediaId, double X, double Y, double W, double H)>("SELECT MediaId, BoxX, BoxY, BoxW, BoxH FROM MediaFaces");
        Assert.Equal((known, 0.25, 0.5, 0.125, 0.125), face);
        // The two that couldn't be placed are still said to be left out.
        var leftOut = File.ReadAllLines(sync.LeftOutFile);
        Assert.Equal(2, leftOut.Length);
        Assert.All(leftOut, line => Assert.EndsWith("1 no photo size", line));
        Assert.Contains(leftOut, line => line.Contains("small.heic"));
        Assert.Contains(leftOut, line => line.Contains("unread.heic"));

        // An edited copy still noted as the camera's 3024 × 4032 but cropped to 2016 × 2520: measured as it's shown,
        // the same pixels are further across it. A photo that's only in OneDrive can't be opened, so isn't.
        var measured = new List<string>();
        read.Execute("UPDATE Media SET OnlineOnly = 1 WHERE Id = @small", new { small });
        var opening = new OneDriveFaceSync(new OneDrivePeopleClient(new Token(), server) { PageDelay = TimeSpan.Zero }, _database, _media,
            new AppSettings { OneDriveRoot = @"D:\OneDrive" })
        {
            MeasureShown = (path, _) => { measured.Add(Path.GetFileName(path)); return Task.FromResult<(int, int)?>(path.EndsWith("known.heic") ? (2016, 2520) : null); },
        };
        await opening.RunAsync(fullScan: true, ct: TestContext.Current.CancellationToken);
        Assert.Equal(["known.heic", "unread.heic"], measured.Order());
        Assert.Equal((0.4, 0.8, 0.2, 0.2), read.QuerySingle<(double, double, double, double)>("SELECT BoxX, BoxY, BoxW, BoxH FROM MediaFaces"));
    }

    [Fact]
    public async Task People_are_paged_and_the_token_never_leaves_the_api_host()
    {
        var server = new Server(url => url switch
        {
            _ when url.Contains("skiptoken=2") => Page(null, Person("b", null, 3)),
            _ when url.Contains("recognizedEntities") => Page($"{Api}/drives/D/recognizedEntities?$skiptoken=2", Person("a", "Emily", 9)),
            _ => null,
        });
        var client = new OneDrivePeopleClient(new Token(), server);

        var people = new List<OneDrivePerson>();
        await foreach (var p in client.GetPeopleAsync("D", TestContext.Current.CancellationToken)) people.Add(p);

        Assert.Equal([("a", "Emily", 9), ("b", (string?)null, 3)], people.Select(p => (p.Id, p.Name, p.PhotoCount)));
        Assert.All(server.Requests, r => Assert.Equal("my.microsoftpersonalcontent.com", r.RequestUri!.Host));

        var evil = new Server(url => Page("https://evil.example/steal", Person("a", "Emily")));
        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in new OneDrivePeopleClient(new Token(), evil).GetPeopleAsync("D", TestContext.Current.CancellationToken)) { }
        });
        Assert.Single(evil.Requests);
    }

    [Fact]
    public async Task Full_scan_stores_names_boxes_and_item_ids_and_combines_same_names()
    {
        var solo = AddPhoto(@"D:\OneDrive\Pictures\2026\solo.jpg");
        var group = AddPhoto(@"D:\OneDrive\Pictures\2026\group.jpg");
        var stale = AddPhoto(@"D:\OneDrive\Pictures\old\stale.jpg");
        var young = AddPhoto(@"D:\OneDrive\Pictures\2026\young.jpg");
        using (var db = _database.Open())
        {
            // Left by the SharePoint-list import: a pre-merge cluster id, no box.
            var old = db.ExecuteScalar<long>("INSERT INTO People (OneDrivePersonId) VALUES ('cluster') RETURNING Id");
            db.Execute("INSERT INTO MediaFaces (MediaId, PersonId) VALUES (@stale, @old), (@solo, @old)", new { stale, solo, old });
        }
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities/oldemily") => Person("oldemily", "Emily", 5),
            _ when url.Contains("recognizedEntities") => Page(null, Person("emily", "Emily", 2), Person("emily2", "emily "), Person("kid", null), Person("shy", null, hidden: true)),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!solo", "Pictures/2026", "solo.jpg", "e1", Face("s0", "emily", 2000, 300, 800, 1000)),
                Photo("D!young", "Pictures/2026", "young.jpg", "e4", Face("y0", "oldemily", 100, 100, 500, 500)),
                Photo("D!group", "Pictures/2026", "group.jpg", "e2", Face("g0", "kid", 0, 0, 100, 100), Face("g1", "emily2", 400, 300, 200, 200), Face("g2", "shy", 3000, 0, 100, 100)),
                Photo("D!elsewhere", "Pictures/2020", "notlocal.jpg", "e3", Face("x0", "emily", 0, 0, 10, 10))),
            _ => null,
        });

        var result = await Sync(server).RunAsync(fullScan: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal((4, 3, 2), (result.PhotosRead, result.PhotosMatched, result.Combined));
        var everyone = _people.GetPeople(includeHidden: true);
        var emily = everyone.Single(p => p.Name == "Emily");
        Assert.Equal(3, emily.Count); // "emily " and the unlisted group still named Emily are the same person
        Assert.DoesNotContain(everyone, p => p.Name == "emily ");
        Assert.True(everyone.Single(p => p.Id != emily.Id && p.Hidden).Hidden);
        var groupFaces = _people.GetFacesIn(group);
        Assert.Equal(3, groupFaces.Count);
        Assert.Equal(["Emily"], groupFaces.Select(f => f.Name).OfType<string>());

        var soloFace = _people.GetFacesIn(solo).Single();
        Assert.Equal(new FaceBox(0.5, 0.075, 0.2, 0.25), soloFace.Box);
        using (var db = _database.Open())
        {
            Assert.Equal("D!solo", db.ExecuteScalar<string>("SELECT OneDriveItemId FROM Media WHERE Id = @solo", new { solo }));
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM MediaFaces WHERE MediaId = @stale", new { stale })); // unconfirmed link dropped
            Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM People WHERE OneDrivePersonId = 'cluster'"));
        }
        Assert.Equal([solo, group, young], _media.Query(new MediaFilter { Text = "emily" }).Select(m => m.Id).Order());
        using (var db = _database.Open())
            Assert.Equal(emily.Id, db.ExecuteScalar<long>("SELECT PersonId FROM PersonAliases WHERE OneDrivePersonId = 'oldemily'"));
    }

    /// <summary>What's noted to go to the other computers sharing the library, by table, since the last look (which clears it).</summary>
    private Dictionary<string, int> TakeLogged()
    {
        using var db = _database.Open();
        var logged = db.Query<(string Tbl, int Count)>("SELECT Tbl, count(*) FROM _SyncLog GROUP BY Tbl").ToDictionary(r => r.Tbl, r => r.Count);
        db.Execute("DELETE FROM _SyncLog");
        return logged;
    }

    [Fact]
    public async Task Scanning_again_writes_only_the_faces_OneDrive_changed()
    {
        var solo = AddPhoto(@"D:\OneDrive\Pictures\2026\solo.jpg");
        var group = AddPhoto(@"D:\OneDrive\Pictures\2026\group.jpg");
        new Sync.SyncReplica(_database, new Sync.LibraryFolder(Path.Combine(_dir, "shared"))).Enable("Main"); // changes are noted for other computers
        var width = 800;
        string? soloETag = "e1";
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities") => Page(null, Person("emily", "Emily", 2), Person("kid", null)),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!solo", "Pictures/2026", "solo.jpg", soloETag, Face("s0", "emily", 2000, 300, width, 1000)),
                Photo("D!group", "Pictures/2026", "group.jpg", "e2", Face("g0", "kid", 0, 0, 100, 100), Face("g1", "emily", 400, 300, 200, 200))),
            _ => null,
        });
        var ct = TestContext.Current.CancellationToken;
        await Sync(server).RunAsync(fullScan: true, ct: ct);
        Assert.Equal(3, TakeLogged()["MediaFaces"]);

        var again = await Sync(server).RunAsync(fullScan: true, ct: ct);
        Assert.Equal(["SyncState"], TakeLogged().Keys); // the same faces: nothing to send but when this ran
        Assert.Equal((3, 0), (again.Faces, again.PhotosUpdated));

        // OneDrive moves one face (and, as it may, keeps the ETag): a daily run takes it, as one change.
        width = 900;
        var daily = await Sync(server).RunAsync(fullScan: false, ct: ct);
        var logged = TakeLogged();
        logged.Remove("SyncState");
        Assert.Equal(new Dictionary<string, int> { ["MediaFaces"] = 1 }, logged);
        Assert.Equal(1, daily.PhotosUpdated);
        Assert.Equal(new FaceBox(0.5, 0.075, 0.225, 0.25), _people.GetFacesIn(solo).Single().Box);
        Assert.Equal(2, _people.GetFacesIn(group).Count);
        Assert.Equal([solo, group], _media.Query(new MediaFilter { Text = "emily" }).Select(m => m.Id).Order());
    }

    [Fact]
    public void Storing_OneDrives_tags_again_changes_only_the_ones_that_differ()
    {
        var a = AddPhoto(@"D:\OneDrive\Pictures\a.jpg");
        var b = AddPhoto(@"D:\OneDrive\Pictures\b.jpg");
        new Sync.SyncReplica(_database, new Sync.LibraryFolder(Path.Combine(_dir, "shared"))).Enable("Main");
        var sync = new OneDriveMetadataSync(null!, _database, _media, new AppSettings());
        Dictionary<long, List<CloudTag>> Tags(params (long Id, string[] Names)[] photos) =>
            photos.ToDictionary(p => p.Id, p => p.Names.Select(n => new CloudTag(n, TagType.Keyword)).ToList());

        sync.Store(Tags((a, ["beach", "dog"]), (b, ["beach"])), null);
        Assert.Equal(new Dictionary<string, int> { ["MediaTags"] = 3, ["Tags"] = 2 }, TakeLogged());
        sync.Store(Tags((a, ["beach", "dog"]), (b, ["beach"])), null);
        Assert.Empty(TakeLogged()); // the same tags: nothing to send

        sync.Store(Tags((a, ["beach"]), (b, ["beach", "snow"])), null);
        Assert.Equal(new Dictionary<string, int> { ["MediaTags"] = 2, ["Tags"] = 2 }, TakeLogged()); // dog off a, snow on b; the tags themselves
        Assert.Equal([b], _media.Query(new MediaFilter { Text = "snow" }).Select(m => m.Id));
        Assert.Empty(_media.Query(new MediaFilter { Text = "dog" }));
        Assert.Equal([a, b], _media.Query(new MediaFilter { Text = "beach" }).Select(m => m.Id).Order());
    }

    [Fact]
    public async Task Cloud_Live_Photos_are_the_ones_OneDrive_says_once_it_has()
    {
        var live = AddPhoto(@"D:\OneDrive\Pictures\2026\live.heic", "A");
        var plain = AddPhoto(@"D:\OneDrive\Pictures\2026\plain.heic", "B");   // content id, but no video in OneDrive
        var unlisted = AddPhoto(@"D:\OneDrive\Pictures\2026\new.heic", "C"); // OneDrive hasn't said yet
        _media.RecomputeMotion();
        Assert.All([live, plain, unlisted], id => Assert.Equal(MotionSource.Cloud, _media.Get(id)!.Motion));

        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities") => Page(null),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!live", "Pictures/2026", "live.heic", "e1").Replace("\"photo\":{", "\"photo\":{\"livePhoto\":{},"),
                Photo("D!plain", "Pictures/2026", "plain.heic", "e2")),
            _ => null,
        });
        await Sync(server).RunAsync(fullScan: true, ct: TestContext.Current.CancellationToken);

        Assert.Equal(MotionSource.Cloud, _media.Get(live)!.Motion);
        Assert.Equal(MotionSource.None, _media.Get(plain)!.Motion);
        Assert.Equal(MotionSource.Cloud, _media.Get(unlisted)!.Motion);
    }

    [Fact]
    public async Task Names_given_here_win_and_people_merged_in_OneDrive_are_followed()
    {
        var a = AddPhoto(@"D:\OneDrive\Pictures\a.jpg");
        var b = AddPhoto(@"D:\OneDrive\Pictures\b.jpg");
        var merged = false;
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities/small") => null,
            _ when url.Contains("recognizedEntities") => merged
                ? Page(null, Person("big", "Megan", 2))
                : Page(null, Person("big", "Megan"), Person("small", null)),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!a", "Pictures", "a.jpg", "ea", Face("fa", "big", 0, 0, 100, 100)),
                Photo("D!b", "Pictures", "b.jpg", "eb", Face("fb", merged ? "big" : "small", 0, 0, 100, 100))),
            // After the merge, only the single-item lookup says where face fb went (the eTag didn't change).
            _ when url.Contains("items/D!b") => Photo("D!b", "Pictures", "b.jpg", "eb", Face("fb", "big", 0, 0, 100, 100)),
            _ => null,
        });

        await Sync(server).RunAsync(fullScan: true, ct: TestContext.Current.CancellationToken);
        var megan = _people.GetPeople().Single(p => p.Name == "Megan");
        _people.Rename(megan.Id, "Meg");
        Assert.Equal(2, _people.GetPeople().Count);

        merged = true;
        // Photos older than the newest ones a daily run takes again: it doesn't look at them (their eTags didn't change).
        var result = await Sync(server, newestRetaken: 0).RunAsync(fullScan: false, ct: TestContext.Current.CancellationToken);

        Assert.Equal(1, result.Remapped);
        var only = Assert.Single(_people.GetPeople());
        Assert.Equal(("Meg", 2L), (only.Name, only.Count)); // local name kept, both photos
        Assert.Equal([a, b], _media.Query(new MediaFilter { PersonId = only.Id }).Select(m => m.Id).Order());
    }

    /// <summary>Records each request with its body, and answers with <paramref name="answer"/> (status, JSON).</summary>
    private sealed class Writes(Func<HttpRequestMessage, string, (HttpStatusCode Status, string Body)> answer) : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Url, string Body, string? Authorization)> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.Method, Uri.UnescapeDataString(request.RequestUri!.ToString()), body,
                request.Headers.TryGetValues("Authorization", out var auth) ? auth.Single() : null));
            if (request.RequestUri!.AbsolutePath.EndsWith("/drive")) return Json(HttpStatusCode.OK, """{"id":"D"}""");
            var (status, json) = answer(request, body);
            var response = Json(status, json);
            if (status == HttpStatusCode.ServiceUnavailable) response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.Zero);
            return response;
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    /// <summary>Three OneDrive people ("big" named Megan, "small" and "other" unnamed), each in one photo.</summary>
    private async Task<(PersonRow Megan, PersonRow Small, PersonRow Other)> ThreePeopleAsync()
    {
        AddPhoto(@"D:\OneDrive\Pictures\a.jpg");
        AddPhoto(@"D:\OneDrive\Pictures\b.jpg");
        AddPhoto(@"D:\OneDrive\Pictures\c.jpg");
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities") => Page(null, Person("big", "Megan"), Person("small", null), Person("other", null)),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!a", "Pictures", "a.jpg", "ea", Face("fa", "big", 0, 0, 100, 100)),
                Photo("D!b", "Pictures", "b.jpg", "eb", Face("fb", "small", 0, 0, 100, 100)),
                Photo("D!c", "Pictures", "c.jpg", "ec", Face("fc", "other", 0, 0, 100, 100))),
            _ => null,
        });
        await Sync(server).RunAsync(fullScan: true, ct: TestContext.Current.CancellationToken);
        var people = _people.GetPeople();
        using var db = _database.Open();
        PersonRow ByGuid(string guid) => people.Single(p => p.Id == db.ExecuteScalar<long>("SELECT Id FROM People WHERE OneDrivePersonId = @guid", new { guid }));
        return (ByGuid("big"), ByGuid("small"), ByGuid("other"));
    }

    private OneDrivePeopleWriter Writer(HttpMessageHandler handler) => new(new OneDrivePeopleClient(new Token(), handler), _people);

    [Fact]
    public async Task Names_and_merges_made_here_go_to_OneDrive_in_order_as_its_People_page_sends_them()
    {
        var (megan, small, other) = await ThreePeopleAsync();
        var queued = 0;
        _people.ChangesQueued += () => queued++;

        _people.Rename(other.Id, "Alex Rivera");
        _people.Merge(small.Id, megan.Id);
        _people.Rename(megan.Id, "Megan"); // the same name again: nothing to send
        Assert.Equal(2, queued);
        Assert.Equal((2L, 0L, (string?)null), _people.GetChangeStatus());

        var server = new Writes((request, _) => (HttpStatusCode.OK, Person(request.RequestUri!.Segments[^1], "whoever")));
        var result = await Writer(server).SendAsync(TestContext.Current.CancellationToken);

        Assert.Equal(new PeopleSendResult(2, 0, 0), result);
        var patches = server.Requests.Where(r => r.Method == HttpMethod.Patch).ToList();
        Assert.Equal(2, patches.Count);
        Assert.Equal($"{Api}/drives/D/recognizedEntities/other?expand=identity/user/thumbnails", patches[0].Url);
        Assert.Equal("""{"identity":{"user":{"displayName":"Alex Rivera"}}}""", patches[0].Body);
        Assert.Equal($"{Api}/drives/D/recognizedEntities/small?expand=identity/user/thumbnails", patches[1].Url);
        Assert.Equal("""{"id":"big","identity":{"user":{"displayName":"Megan"}}}""", patches[1].Body);
        Assert.All(server.Requests, r => Assert.Equal(Secret, r.Authorization));
        Assert.Equal((0L, 0L, (string?)null), _people.GetChangeStatus());

        // OneDrive has the name now, so a later rename there comes back here.
        using var db = _database.Open();
        Assert.True(db.ExecuteScalar<bool>("SELECT NameFromOneDrive FROM People WHERE Id = @Id", other));
    }

    [Fact]
    public async Task A_photo_chosen_for_someones_picture_comes_first_and_goes_to_OneDrive()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = AddPhoto(@"D:\OneDrive\Pictures\a.jpg");
        var b = AddPhoto(@"D:\OneDrive\Pictures\b.jpg");
        var c = AddPhoto(@"D:\OneDrive\Pictures\c.jpg");
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities") => Page(null, Person("big", "Megan")),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!a", "Pictures", "a.jpg", "ea", Face("fa", "big", 0, 0, 900, 900)),   // the biggest face: the picture by itself
                Photo("D!b", "Pictures", "b.jpg", "eb", Face("fb", "big", 0, 0, 100, 100))),
            _ => null,
        });
        await Sync(server).RunAsync(fullScan: true, ct: ct);
        var megan = _people.GetPeople().Single().Id;
        Assert.Equal(a, _people.GetCoverCandidates(megan, 8)[0].MediaId);

        Assert.False(_people.SetCover(megan, c)); // she isn't in it
        Assert.True(_people.SetCover(megan, a));
        Assert.True(_people.SetCover(megan, b)); // changed her mind before it was sent: only this goes
        Assert.Equal(b, _people.GetCoverCandidates(megan, 8)[0].MediaId);
        Assert.Equal(b, _people.GetPeople().Single().CoverMediaId);

        var writes = new Writes((_, _) => (HttpStatusCode.OK, Person("big", "Megan")));
        Assert.Equal(new PeopleSendResult(1, 0, 0), await Writer(writes).SendAsync(ct));
        Assert.Equal((HttpMethod.Patch, $"{Api}/drives/D/recognizedEntities/big?expand=identity/user/thumbnails", """{"representativeItemId":"D!b"}"""),
            (writes.Requests[^1].Method, writes.Requests[^1].Url, writes.Requests[^1].Body));

        // Reading OneDrive again (which names no cover here) leaves the choice.
        await Sync(server).RunAsync(fullScan: true, ct: ct);
        Assert.Equal(b, _people.GetCoverCandidates(megan, 8)[0].MediaId);
    }

    [Fact]
    public async Task A_photo_said_not_to_be_of_someone_stays_off_them_and_OneDrive_is_told()
    {
        var ct = TestContext.Current.CancellationToken;
        var a = AddPhoto(@"D:\OneDrive\Pictures\a.jpg");
        var b = AddPhoto(@"D:\OneDrive\Pictures\b.jpg");
        var server = new Server(url => url switch
        {
            _ when url.EndsWith("/drive?select=id") => """{"id":"D"}""",
            _ when url.Contains("recognizedEntities") => Page(null, Person("big", "Megan"), Person("small", null)),
            _ when url.Contains("items/root/items") => Page(null,
                Photo("D!a", "Pictures", "a.jpg", "ea", Face("fa", "big", 0, 0, 100, 100)),
                Photo("D!b", "Pictures", "b.jpg", "eb", Face("fb", "small", 0, 0, 100, 100))),
            _ => null,
        });
        await Sync(server).RunAsync(fullScan: true, ct: ct);
        long Id(string guid) { using var db = _database.Open(); return db.ExecuteScalar<long>("SELECT Id FROM People WHERE OneDrivePersonId = @guid", new { guid }); }
        List<(long MediaId, long PersonId)> Faces() { using var db = _database.Open(); return db.Query<(long, long)>("SELECT MediaId, PersonId FROM MediaFaces ORDER BY MediaId").AsList(); }
        var (megan, small) = (Id("big"), Id("small"));
        var queued = 0;
        _people.ChangesQueued += () => queued++;

        // a.jpg isn't Megan; b.jpg isn't that unnamed person: it's Megan.
        Assert.Equal(1, _people.NotThisPerson(megan, [a]));
        Assert.Equal(1, _people.NotThisPerson(small, [b], megan));
        Assert.Equal(0, _people.NotThisPerson(megan, [a])); // already said
        Assert.Equal([(b, megan)], Faces());
        Assert.Equal(2, queued);
        var not = Assert.Single(_people.GetRejectedIn(b));
        Assert.Equal((small, megan, "Megan"), (not.PersonId, not.ActualPersonId, not.ActualName));

        // OneDrive lists both faces as before: neither comes back, and Megan keeps the one said to be hers.
        await Sync(server).RunAsync(fullScan: true, ct: ct);
        Assert.Equal([(b, megan)], Faces());

        // Sent as OneDrive's own People page sends them.
        var writes = new Writes((_, _) => (HttpStatusCode.NoContent, ""));
        Assert.Equal(new PeopleSendResult(2, 0, 0), await Writer(writes).SendAsync(ct));
        Assert.Equal((HttpMethod.Delete, $"{Api}/drives/D/recognizedEntities/big/detectedEntities/fa/$ref"), (writes.Requests[^2].Method, writes.Requests[^2].Url));
        Assert.Equal((HttpMethod.Patch, $"{Api}/drives/D/items/D!a/detectedEntities/fb".Replace("D!a", "D!b")), (writes.Requests[^1].Method, writes.Requests[^1].Url));
        Assert.Equal("""{"recognizedEntity@odata.bind":"/drives/D/recognizedEntities/big"}""", writes.Requests[^1].Body);

        // Taken back: each face is where it was, and OneDrive is told whose they are again.
        Assert.True(_people.ItIsThem(a, megan));
        Assert.True(_people.ItIsThem(b, small));
        Assert.False(_people.ItIsThem(b, small));
        Assert.Equal([(a, megan), (b, small)], Faces());
        Assert.Empty(_people.GetRejectedIn(b));
        var back = new Writes((_, _) => (HttpStatusCode.OK, "{}"));
        Assert.Equal(new PeopleSendResult(2, 0, 0), await Writer(back).SendAsync(ct));
        Assert.Equal("""{"recognizedEntity@odata.bind":"/drives/D/recognizedEntities/small"}""", back.Requests[^1].Body);
        await Sync(server).RunAsync(fullScan: true, ct: ct);
        Assert.Equal([(a, megan), (b, small)], Faces());

        // Someone joined to Megan doesn't bring back a face said not to be hers.
        Assert.Equal(1, _people.NotThisPerson(megan, [a]));
        using (var db = _database.Open())
            db.Execute("INSERT INTO MediaFaces (MediaId, PersonId, OneDriveFaceId) VALUES (@a, @small, 'fa')", new { a, small });
        _people.Merge(small, megan);
        Assert.Equal([(b, megan)], Faces());
    }

    [Fact]
    public async Task Changes_wait_while_OneDrive_is_busy_and_ones_it_refuses_are_set_aside()
    {
        var (megan, small, other) = await ThreePeopleAsync();
        _people.Rename(other.Id, "Sam");
        _people.Rename(other.Id, "Sam Lee"); // replaces the unsent "Sam"
        _people.Rename(small.Id, "Jordan");
        _people.Merge(small.Id, megan.Id);
        Assert.Equal(3, _people.GetChanges().Count);

        var busy = true;
        var server = new Writes((request, body) =>
            body.Contains("Sam Lee") ? (HttpStatusCode.BadRequest, """{"error":{"code":"invalidRequest","message":"Name not allowed"}}""")
            : busy ? (HttpStatusCode.ServiceUnavailable, "{}")
            : (HttpStatusCode.OK, Person("x", "x")));
        var writer = Writer(server);

        var first = await writer.SendAsync(TestContext.Current.CancellationToken);
        Assert.Equal(new PeopleSendResult(0, 1, 2), first); // refused, then stopped at the busy one to keep the order
        var (waiting, refused, error) = _people.GetChangeStatus();
        Assert.Equal((2L, 1L), (waiting, refused));
        Assert.Contains("Name not allowed", error);

        busy = false;
        Assert.Equal(new PeopleSendResult(2, 0, 0), await writer.SendAsync(TestContext.Current.CancellationToken));
        Assert.Equal((0L, 1L), (_people.GetChangeStatus().Waiting, _people.GetChangeStatus().Refused));

        _people.RetryRefusedChanges();
        Assert.Equal(new PeopleSendResult(0, 1, 0), await writer.SendAsync(TestContext.Current.CancellationToken));
        _people.DiscardRefusedChanges();
        Assert.Equal((0L, 0L, (string?)null), _people.GetChangeStatus());
    }

    [Fact]
    public async Task A_merge_OneDrive_already_did_counts_as_sent_and_nothing_goes_without_a_connection()
    {
        var (megan, small, _) = await ThreePeopleAsync();
        _people.Merge(small.Id, megan.Id);

        var offline = new OneDrivePeopleWriter(new OneDrivePeopleClient(new NoToken(), new Writes((_, _) => (HttpStatusCode.OK, "{}"))), _people);
        await Assert.ThrowsAsync<OneDriveWebUnavailableException>(() => offline.SendAsync(TestContext.Current.CancellationToken));
        Assert.Single(_people.GetChanges());

        var gone = new Writes((_, _) => (HttpStatusCode.NotFound, """{"error":{"code":"itemNotFound","message":"gone"}}"""));
        Assert.Equal(new PeopleSendResult(1, 0, 0), await Writer(gone).SendAsync(TestContext.Current.CancellationToken));
        Assert.Empty(_people.GetChanges());
    }

    private sealed class NoToken : IOneDriveWebToken
    {
        public bool IsConnected => false;
        public Task<string?> GetAsync(bool forceRefresh, CancellationToken ct) => Task.FromResult<string?>(null);
    }

    [Fact]
    public async Task Reviewing_leaves_out_named_hidden_and_not_tagged_people_and_naming_brings_them_back()
    {
        var (_, small, other) = await ThreePeopleAsync();
        Assert.Equal([small.Id, other.Id], _people.GetToReview().Select(p => p.Id).Order());

        _people.SetNotTagged(small.Id, true);
        _people.SetHidden(other.Id, true);
        Assert.Empty(_people.GetToReview());
        Assert.True(_people.Get(small.Id)!.NotTagged);
        Assert.Empty(_people.GetChanges()); // both stay on this PC

        _people.Rename(small.Id, "Jordan");
        var named = _people.Get(small.Id)!;
        Assert.False(named.NotTagged);
        _people.Rename(other.Id, null); // clearing a name doesn't go to OneDrive
        Assert.True(_people.Get(other.Id)!.Hidden);
        _people.SetHidden(other.Id, false);
        Assert.Equal([other.Id], _people.GetToReview().Select(p => p.Id));
        Assert.Single(_people.GetChanges());
    }

    private int _photoNumber;

    /// <summary>A photo taken then.</summary>
    private long PhotoTaken(DateTime taken)
    {
        var id = AddPhoto($@"D:\OneDrive\Pictures\taken\{++_photoNumber}.jpg");
        using var db = _database.Open();
        db.Execute("UPDATE Media SET DateTaken = @taken WHERE Id = @id", new { id, taken = PeopleRepository.LocalSeconds(taken) });
        return id;
    }

    /// <summary>An unnamed person OneDrive found in photos taken then.</summary>
    private long PersonIn(params DateTime[] taken)
    {
        long id;
        using (var db = _database.Open())
            id = db.ExecuteScalar<long>("INSERT INTO People (OneDrivePersonId) VALUES (@guid) RETURNING Id", new { guid = Guid.NewGuid().ToString() });
        foreach (var date in taken) SeenIn(id, date);
        return id;
    }

    private void SeenIn(long personId, DateTime taken)
    {
        var photo = PhotoTaken(taken);
        using var db = _database.Open();
        db.Execute("INSERT INTO MediaFaces (MediaId, PersonId) VALUES (@photo, @personId)", new { photo, personId });
    }

    [Fact]
    public void Someone_set_aside_for_later_is_left_out_until_theyre_in_a_newer_photo()
    {
        var friend = PersonIn(new DateTime(2026, 6, 1, 15, 0, 0), new DateTime(2026, 6, 1, 18, 0, 0));
        var other = PersonIn(new DateTime(2026, 5, 1));
        var today = new DateTime(2026, 6, 10, 9, 0, 0);

        _people.SetLater(friend, true, today);
        Assert.Equal([other], _people.GetToReview().Select(p => p.Id));
        Assert.True(_people.Get(friend)!.Later);
        Assert.True(_people.GetPeople().Single(p => p.Id == friend).Later);
        Assert.Empty(_people.GetChanges()); // nothing about it goes to OneDrive, and no name is kept

        SeenIn(friend, new DateTime(2026, 7, 4)); // in a newer photo: still set aside, until looked at again
        Assert.Equal((true, PeopleRepository.LocalSeconds(today)), (_people.Get(friend)!.Later, _people.Get(friend)!.LaterSince));
        Assert.Equal([other], _people.GetToReview().Select(p => p.Id));
        _people.SetLater(friend, false); // looked at again, from People
        Assert.False(_people.Get(friend)!.Later);
        Assert.Contains(friend, _people.GetToReview().Select(p => p.Id));

        _people.SetLater(friend, true, new DateTime(2026, 7, 10)); // not now, again
        Assert.Equal([other], _people.GetToReview().Select(p => p.Id));
        _people.Rename(friend, "Sam"); // named after all
        Assert.Equal((false, null), (_people.Get(friend)!.Later, _people.Get(friend)!.LaterSince));

        // Set aside one way at a time, and back to be looked at when asked.
        _people.SetLater(other, true, today);
        _people.SetHidden(other, true);
        Assert.Equal((true, false), (_people.Get(other)!.Hidden, _people.Get(other)!.Later));
        _people.SetLater(other, true, today);
        Assert.Equal((false, true), (_people.Get(other)!.Hidden, _people.Get(other)!.Later));
        _people.SetNotTagged(other, true);
        Assert.Equal((true, false), (_people.Get(other)!.NotTagged, _people.Get(other)!.Later));
        _people.SetLater(other, true, today);
        _people.SetLater(other, false);
        Assert.Equal([other], _people.GetToReview().Select(p => p.Id));
    }

    [Fact]
    public void Reviewing_can_go_by_the_photos_taken_recently()
    {
        DateTime[] In(int year, int count) => Enumerable.Range(1, count).Select(day => new DateTime(year, 11, day)).ToArray();
        var longAgo = PersonIn(In(2015, 5));                    // the most photos, none recent
        var friend = PersonIn([.. In(2015, 2), .. In(2026, 2)]);
        var kid = PersonIn(In(2026, 3));                        // the most recent ones

        Assert.Equal([longAgo, friend, kid], _people.GetToReview().Select(p => p.Id));
        var recent = _people.GetToReview(PeopleRepository.LocalSeconds(new DateTime(2026, 1, 1)));
        Assert.Equal([(kid, 3L, 3L), (friend, 2L, 4L), (longAgo, 0L, 5L)], recent.Select(p => (p.Id, p.Recent, p.Count)));

        // People goes the same way, the named still first.
        _people.Rename(longAgo, "Grandpa");
        Assert.Equal([longAgo, friend, kid], _people.GetPeople().Select(p => p.Id));
        var people = _people.GetPeople(recentSince: PeopleRepository.LocalSeconds(new DateTime(2026, 1, 1)));
        Assert.Equal([(longAgo, 0L, 5L), (kid, 3L, 3L), (friend, 2L, 4L)], people.Select(p => (p.Id, p.Recent, p.Count)));
    }

    [Fact]
    public void Face_samples_are_the_larger_faces_spread_over_the_years()
    {
        long personId;
        using (var db = _database.Open())
            personId = db.ExecuteScalar<long>("INSERT INTO People (OneDrivePersonId) VALUES ('p') RETURNING Id");
        const long Year = 31_536_000L;
        for (var i = 0; i < 40; i++)
        {
            var id = AddPhoto($@"D:\OneDrive\Pictures\{i}.jpg");
            using var db = _database.Open();
            db.Execute("UPDATE Media SET DateTaken = @taken WHERE Id = @id", new { id, taken = 1_000_000_000L + i * Year });
            // Every fourth photo has a big face, the first one filling the frame (a poor sample); the rest are tiny.
            var size = i == 0 ? 0.9 : i % 4 == 0 ? 0.2 : 0.02;
            db.Execute("INSERT INTO MediaFaces (MediaId, PersonId, BoxX, BoxY, BoxW, BoxH) VALUES (@id, @personId, 0.1, 0.1, @size, @size)", new { id, personId, size });
        }

        var samples = _people.GetFaceSamples(personId, 2);

        Assert.Equal(2, samples.Count);
        Assert.All(samples, s => Assert.Equal(0.2, s.Box.Width));
        Assert.True(samples[1].DateTaken - samples[0].DateTaken >= 12 * Year); // spread out, oldest first
        Assert.Equal((1_000_000_000L, 1_000_000_000L + 39 * Year), _people.GetSpan(personId));
    }
}
