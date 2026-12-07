using System.Net;
using System.Text.Json;
using Dapper;
using PhotoGallery.Core.Cloud;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;

namespace PhotoGallery.Core.Tests;

/// <summary>Albums linked with OneDrive both ways (<see cref="OneDriveAlbumSync"/>), against the same in-memory OneDrive as publishing.</summary>
public sealed partial class PublishTests
{
    private DateTime _now = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);
    private FakeAlbumReader? _reader;
    private OneDriveAlbumSync? _albumSync;
    private int _madeThere;

    private FakeAlbumReader Reader => _reader ??= new FakeAlbumReader(_oneDrive);

    private OneDriveAlbumSync AlbumSync => _albumSync ??=
        new OneDriveAlbumSync(Reader, _published, new AppSettings { OneDriveRoot = @"D:\OneDrive" }) { Clock = () => _now };

    private Task<AlbumSyncResult> SyncAsync() => AlbumSync.RunAsync(allAlbums: false, Ct);

    /// <summary>A pass of publishing as the app runs it: then the sync hears what it changed.</summary>
    private async Task PublishAsync()
    {
        await Publisher().RunAsync(Nothing, Ct);
        AlbumSync.NotePublished();
    }

    /// <summary>An album made on OneDrive's website, with copies of these photos.</summary>
    private Album MadeInOneDrive(string name, params long[] photos)
    {
        var album = new Album { Name = name };
        foreach (var id in photos) _oneDrive.Copy(album, $"D!{id}");
        _oneDrive.Albums[$"D!web{++_madeThere}"] = album;
        return album;
    }

    private List<string> AlbumHere(long albumId)
    {
        using var db = _database.Open();
        return db.Query<string>("SELECT m.FileName FROM AlbumMedia am JOIN Media m ON m.Id = am.MediaId WHERE am.AlbumId = @albumId ORDER BY am.SortOrder",
            new { albumId }).AsList();
    }

    private List<Request> Writes => _oneDrive.Requests.Where(r => r.Method != "GET").ToList();

    [Fact]
    public async Task An_album_made_in_OneDrive_comes_here_linked_and_OneDrives_own_automatic_ones_stay_there()
    {
        var a = Add("a.jpg", size: 1000);
        var b = Add("b.jpg", size: 2000);
        var c = Add("c.jpg", size: 3000);
        var lake = MadeInOneDrive("Lake", a, b);
        lake.Children.Add(("D!elsewhere", "on-another-pc.jpg", 999));
        MadeInOneDrive("Sunday, June 4, 2017", c);
        MadeInOneDrive("Your weekend recap (Jun 7 - Jun 10 2019)", c);

        var result = await SyncAsync();

        var album = Assert.Single(_collections.GetAlbums());
        Assert.Equal("Lake", album.Name);
        Assert.Equal([new LinkedAlbum(album.Id, "Lake")], result.Added);
        Assert.Equal(["a.jpg", "b.jpg"], AlbumHere(album.Id));
        Assert.Equal(1, AlbumSync.NotHere(album.Id));
        Assert.True(_published.IsChosen(album.Id)); // kept in step from now on, like one shared from here
        Assert.Equal("D!web1", _published.GetPublishedAlbum(album.Id)!.OneDriveAlbumId);

        // Nothing goes back, and nothing more comes.
        await PublishAsync();
        Assert.Empty(Writes);
        Assert.False((await SyncAsync()).Any);
        Assert.Single(_collections.GetAlbums());
        Assert.Equal(3, lake.Children.Count);
    }

    [Fact]
    public async Task Whats_changed_in_OneDrive_comes_here_and_whats_changed_here_goes_there()
    {
        var a = Add("a.jpg", size: 1000);
        var b = Add("b.jpg", size: 2000);
        var c = Add("c.jpg", size: 3000);
        var lake = MadeInOneDrive("Lake", a, b);
        await SyncAsync();
        var album = _collections.GetAlbums().Single().Id;

        // On OneDrive's website: b out, c in, renamed.
        lake.Children.RemoveAll(k => k.Name == "b.jpg");
        _oneDrive.Copy(lake, $"D!{c}");
        lake.Name = "Lake 2026";
        var result = await SyncAsync();
        Assert.Equal([album], result.Changed);
        Assert.Equal(["a.jpg", "c.jpg"], AlbumHere(album));
        Assert.Equal("Lake 2026", _collections.GetAlbums().Single().Name);
        await PublishAsync();
        Assert.Empty(Writes);

        // Here: b back in, a out, renamed.
        _collections.AddToAlbum(album, [b]);
        _collections.RemoveFromAlbum(album, [a]);
        _collections.RenameAlbum(album, "Lake trip");
        await PublishAsync();
        Assert.Equal(["c.jpg", "b.jpg"], lake.Children.Select(k => k.Name));
        Assert.Equal("Lake trip", lake.Name);
        _now += TimeSpan.FromMinutes(5);
        Assert.False((await SyncAsync()).Any);
        Assert.Equal(["c.jpg", "b.jpg"], AlbumHere(album));

        // Renamed on both sides: OneDrive's name wins.
        _collections.RenameAlbum(album, "Here");
        lake.Name = "There";
        await SyncAsync();
        _oneDrive.Requests.Clear();
        await PublishAsync();
        Assert.Equal("There", _collections.GetAlbums().Single().Name);
        Assert.Equal("There", lake.Name);
        Assert.Empty(Writes);
    }

    [Fact]
    public async Task A_photo_taken_out_and_put_back_in_OneDrive_stays_and_a_second_copy_of_one_is_left_alone()
    {
        var a = Add("a.jpg", size: 1000);
        var lake = MadeInOneDrive("Lake", a);
        await SyncAsync();
        var album = _collections.GetAlbums().Single().Id;

        lake.Children.Clear();
        _oneDrive.Copy(lake, $"D!{a}");
        _oneDrive.Copy(lake, $"D!{a}"); // "a 1.jpg"
        await SyncAsync();

        Assert.Equal(["a.jpg"], AlbumHere(album));
        Assert.Equal(0, AlbumSync.NotHere(album));
        await PublishAsync();
        Assert.Empty(Writes);
    }

    [Fact]
    public async Task Photos_with_the_same_name_are_told_apart_by_size_and_one_without_OneDrives_id_is_looked_up()
    {
        var first = Add("IMG_0001.JPG", size: 1000);
        var second = Add(@"2019\IMG_0001.JPG", size: 2000);
        using (var db = _database.Open())
            db.Execute("UPDATE Media SET FileName = 'IMG_0001.JPG', OneDriveItemId = NULL WHERE Id = @second", new { second });
        _oneDrive.Items[$"D!{second}"] = ("IMG_0001.JPG", 2000);
        Reader.ItemIds["Pictures/2019/IMG_0001.JPG"] = $"D!{second}";
        MadeInOneDrive("Same names", second, first); // "IMG_0001.JPG" (2000), "IMG_0001 1.JPG" (1000)

        await SyncAsync();

        var album = _collections.GetAlbums().Single().Id;
        Assert.Equal([second, first], AlbumIds(album));
        Assert.Equal($"D!{second}", _media.Get(second)!.OneDriveItemId);
        await PublishAsync();
        Assert.Empty(Writes);
    }

    private List<long> AlbumIds(long albumId)
    {
        using var db = _database.Open();
        return db.Query<long>("SELECT MediaId FROM AlbumMedia WHERE AlbumId = @albumId ORDER BY SortOrder", new { albumId }).AsList();
    }

    [Fact]
    public async Task A_linked_album_deleted_in_OneDrive_is_deleted_here_only_once_its_really_gone()
    {
        var a = Add("a.jpg");
        var trip = _collections.CreateAlbum("Trip");
        _collections.AddToAlbum(trip, [a]);
        _published.ChooseAlbum(trip); // shared from here
        await SyncAsync();
        await PublishAsync();
        var id = Assert.Single(_oneDrive.Albums).Key;
        Reader.ChildReads = 0;
        Assert.False((await SyncAsync()).Any); // left a few minutes after publishing changed it
        Assert.Equal(0, Reader.ChildReads);
        _now += TimeSpan.FromMinutes(5);
        Assert.False((await SyncAsync()).Any); // its own album, not one to bring here
        Assert.Equal(1, Reader.ChildReads);

        Reader.Unlisted.Add(id); // left out of the list, but there when asked for
        Assert.False((await SyncAsync()).Any);
        Assert.Single(_collections.GetAlbums());

        _oneDrive.Albums.Clear(); // deleted on OneDrive's website
        var result = await SyncAsync();
        Assert.Equal([new LinkedAlbum(trip, "Trip")], result.Deleted);
        Assert.Empty(_collections.GetAlbums());
        Assert.NotNull(_media.Get(a)); // the photo stays
        Assert.Empty(_published.GetAlbumLinks());
        Assert.False(_published.HasChosenAlbums());
    }

    [Fact]
    public async Task What_OneDrive_still_shows_from_before_publishing_doesnt_undo_it()
    {
        var a = Add("a.jpg", size: 1000);
        var b = Add("b.jpg", size: 2000);
        MadeInOneDrive("Lake", a, b);
        MadeInOneDrive("Party", a);
        await SyncAsync();
        var lake = _collections.GetAlbums().Single(x => x.Name == "Lake").Id;
        var party = _collections.GetAlbums().Single(x => x.Name == "Party").Id;

        Reader.Freeze(); // OneDrive answers with how things were for a while
        _collections.RemoveFromAlbum(lake, [b]);
        _collections.DeleteAlbum(party);
        await PublishAsync();
        Assert.Equal(["a.jpg"], _oneDrive.Albums["D!web1"].Children.Select(k => k.Name));
        Assert.False(_oneDrive.Albums.ContainsKey("D!web2"));

        Assert.False((await SyncAsync()).Any);
        Assert.Equal(["a.jpg"], AlbumHere(lake));
        Assert.Equal(["Lake"], _collections.GetAlbums().Select(x => x.Name));

        Reader.Thaw();
        _now += TimeSpan.FromMinutes(5);
        Assert.False((await SyncAsync()).Any);
        Assert.Equal(["a.jpg"], AlbumHere(lake));
    }

    [Fact]
    public async Task An_album_isnt_read_again_while_OneDrive_lists_it_unchanged_but_is_each_hour()
    {
        var a = Add("a.jpg");
        var lake = MadeInOneDrive("Lake", a);
        await SyncAsync();
        Reader.ChildReads = 0;

        await SyncAsync();
        Assert.Equal(0, Reader.ChildReads);
        _now += TimeSpan.FromHours(2);
        await SyncAsync();
        Assert.Equal(1, Reader.ChildReads);
        lake.Name = "Lake 2026";
        await SyncAsync();
        Assert.Equal(2, Reader.ChildReads);
    }

    [Theory]
    [InlineData("Your weekend recap (Jun 7 - Jun 10 2019)", true)]
    [InlineData("Sunday, June 4, 2017", true)]
    [InlineData("Wednesday, December 25, 2019", true)]
    [InlineData("Pop 2026", false)]
    [InlineData("ryan and emily engagement", false)]
    [InlineData("Sunday, June 4", false)]
    [InlineData("Weekend recap", false)]
    public void OneDrives_own_albums_are_known_by_their_names(string name, bool automatic) =>
        Assert.Equal(automatic, OneDriveAlbumSync.IsAutomatic(name));

    [Fact]
    public async Task Graph_is_asked_only_for_the_fields_needed_and_albums_are_told_from_other_bundles()
    {
        const string first = "https://graph.microsoft.com/v1.0/me/drive/bundles?$select=id,name,eTag,bundle,mediaAlbum&$top=200";
        var asked = new List<string>();
        var pages = new Dictionary<string, string>
        {
            [first] = """
                {"value":[{"id":"D!s1","name":"Lake","eTag":"\"{1},2\"","bundle":{"childCount":2,"album":{}}},
                          {"id":"D!s2","name":"Shared items 9-26-2020","eTag":"x","bundle":{"childCount":5}},
                          {"id":"D!s4","name":"No facet"}],
                 "@odata.nextLink":"https://graph.microsoft.com/v1.0/me/drive/bundles?$select=id,name,eTag,bundle,mediaAlbum&$skiptoken=2"}
                """,
            ["https://graph.microsoft.com/v1.0/me/drive/bundles?$select=id,name,eTag,bundle,mediaAlbum&$skiptoken=2"] =
                """{"value":[{"id":"D!s3","name":"Pop","bundle":{"album":{"coverImageItemId":"D!c"}}}]}""",
            ["https://graph.microsoft.com/v1.0/me/drive/items/D!s1/children?$select=id,name,size&$top=200"] =
                """{"value":[{"id":"D!k1","name":"a.jpg","size":1000},{"id":"D!k2","name":"b.jpg"}]}""",
        };
        var reader = new GraphAlbumReader((url, _) =>
        {
            asked.Add(url);
            return pages.TryGetValue(url, out var json)
                ? Task.FromResult(JsonDocument.Parse(json))
                : throw new HttpRequestException("Graph", null, url.Contains("/bundles/") ? HttpStatusCode.BadRequest : HttpStatusCode.NotFound);
        }, (_, _) => Task.FromResult<string?>(null));

        Assert.Equal([("D!s1", "Lake", "\"{1},2\"", 2), ("D!s3", "Pop", (string?)null, -1)],
            (await reader.GetAlbumsAsync(Ct)).Select(x => (x.Id, x.Name, x.ETag, x.ChildCount)));
        Assert.Equal([("D!k1", "a.jpg", 1000L), ("D!k2", "b.jpg", -1L)], (await reader.GetChildrenAsync("D!s1", Ct))!.Select(k => (k.Id, k.Name, k.Size)));
        Assert.Null(await reader.GetChildrenAsync("D!gone", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => reader.GetChildrenAsync("D!1/../x", Ct));

        // Its address: the album view; an album that's gone is a bad request as a bundle, and not found as an item.
        pages["https://graph.microsoft.com/v1.0/me/drive/bundles/D!s1?$select=id,webUrl"] = """{"id":"D!s1","webUrl":"https://photos.onedrive.com/album/D!s1"}""";
        pages["https://graph.microsoft.com/v1.0/me/drive/bundles/D!s3?$select=id,webUrl"] = """{"id":"D!s3","webUrl":"https://example.com/"}""";
        Assert.Equal("https://photos.onedrive.com/album/D!s1", await reader.GetWebUrlAsync("D!s1", Ct));
        Assert.Equal("", await reader.GetWebUrlAsync("D!s3", Ct));
        Assert.Null(await reader.GetWebUrlAsync("D!gone", Ct));
        Assert.All(asked, url => Assert.Contains("$select=", url));

        pages[first] = """{"value":[],"@odata.nextLink":"https://example.com/next"}""";
        await Assert.ThrowsAsync<InvalidDataException>(() => reader.GetAlbumsAsync(Ct));
    }

    /// <summary>Graph's view of the in-memory OneDrive's albums; it can be frozen, to answer with how things were.</summary>
    private sealed class FakeAlbumReader(FakeOneDrive oneDrive) : IOneDriveAlbumReader
    {
        public HashSet<string> Unlisted { get; } = [];
        public Dictionary<string, string> ItemIds { get; } = [];
        public int ChildReads { get; set; }
        private Dictionary<string, (string Name, List<(string Id, string Name, long Size)> Children)>? _frozen;

        public void Freeze() => _frozen = Albums.ToDictionary(a => a.Key, a => (a.Value.Name, a.Value.Children.ToList()));

        public void Thaw() => _frozen = null;

        private Dictionary<string, (string Name, List<(string Id, string Name, long Size)> Children)> Albums =>
            _frozen ?? oneDrive.Albums.ToDictionary(a => a.Key, a => (a.Value.Name, a.Value.Children));

        public Task<IReadOnlyList<OneDriveAlbumInfo>> GetAlbumsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<OneDriveAlbumInfo>>(Albums.Where(a => !Unlisted.Contains(a.Key))
                .Select(a => new OneDriveAlbumInfo(a.Key, a.Value.Name, $"{a.Value.Name}|{string.Join(',', a.Value.Children.Select(k => k.Id))}",
                    a.Value.Children.Count))
                .ToList());

        public Task<IReadOnlyList<OneDriveAlbumChild>?> GetChildrenAsync(string albumId, CancellationToken ct = default)
        {
            ChildReads++;
            return Task.FromResult<IReadOnlyList<OneDriveAlbumChild>?>(Albums.TryGetValue(albumId, out var album)
                ? album.Children.Select(k => new OneDriveAlbumChild(k.Id, k.Name, k.Size)).ToList()
                : null);
        }

        public Task<string?> FindItemIdAsync(string oneDrivePath, CancellationToken ct = default) =>
            Task.FromResult(ItemIds.GetValueOrDefault(oneDrivePath));
    }
}
