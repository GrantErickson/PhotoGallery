using Dapper;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Sync;

namespace PhotoGallery.Core.Tests;

/// <summary>Copies of a library kept in step through a hub in memory: the main PC (with the photos) and the laptop.</summary>
public sealed class SyncTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly MemorySyncHub _hub = new();
    private readonly List<Copy> _copies = [];

    private sealed class Copy
    {
        public required GalleryDatabase Database { get; init; }
        public required MediaRepository Media { get; init; }
        public required CollectionRepository Collections { get; init; }
        public required SyncReplica Replica { get; init; }
        public required string OneDrive { get; init; }
    }

    private Copy NewCopy(string oneDrive)
    {
        var database = new GalleryDatabase(Path.Combine(Path.GetTempPath(), $"pg-sync-{Guid.NewGuid():N}.db"));
        database.Migrate();
        var copy = new Copy
        {
            Database = database,
            Media = new MediaRepository(database),
            Collections = new CollectionRepository(database),
            Replica = new SyncReplica(database, _hub, new SyncPaths([(oneDrive, "{OneDrive}")])) { BatchSize = 7 }, // small batches: several requests
            OneDrive = oneDrive,
        };
        copy.Replica.Enable();
        _copies.Add(copy);
        return copy;
    }

    public void Dispose()
    {
        foreach (var copy in _copies)
        {
            copy.Database.CloseConnections(); // only this test's databases: other test classes run at the same time
            foreach (var f in new[] { "", "-wal", "-shm" }) File.Delete(copy.Database.Path + f);
        }
    }

    private static MediaItem Add(Copy copy, string relative)
    {
        var root = Path.Combine(copy.OneDrive, "Pictures");
        var item = new MediaItem
        {
            Path = Path.Combine(root, relative),
            FileName = Path.GetFileName(relative),
            FileSize = 100,
            FileModified = 1,
            Kind = MediaKind.Photo,
            DateTaken = MediaRepository.ToUnix(new DateTime(2020, 1, 1)),
            DateSource = DateSource.Exif,
            CameraModel = "Pixel 8",
        };
        using var db = copy.Database.Open();
        using var tx = db.BeginTransaction();
        var folder = Path.GetDirectoryName(item.Path)!;
        item.FolderId = copy.Media.EnsureFolder(db, tx, copy.Media.GetFolderIds(), folder, root);
        copy.Media.Upsert(db, tx, item, folder);
        tx.Commit();
        return item;
    }

    /// <summary>The main PC with two photos, sent to the hub; and the laptop, which starts empty and takes them in.</summary>
    private async Task<(Copy Main, Copy Laptop, MediaItem A, MediaItem B)> TwoCopiesAsync()
    {
        var main = NewCopy(@"D:\OneDrive");
        var a = Add(main, @"2024\a.jpg");
        var b = Add(main, @"2024\b.jpg");
        await main.Replica.SeedAsync(Ct);
        await main.Replica.SyncAsync(Ct); // the seed's changes were noted too: sending them again changes nothing
        var laptop = NewCopy(@"C:\Users\me\OneDrive");
        await laptop.Replica.SyncAsync(Ct);
        return (main, laptop, a, b);
    }

    private static async Task SyncAllAsync(params Copy[] copies)
    {
        foreach (var copy in copies) await copy.Replica.SyncAsync(Ct);
        foreach (var copy in copies) await copy.Replica.SyncAsync(Ct);
    }

    [Fact]
    public async Task A_new_copy_gets_the_library_with_its_own_paths_and_search_index()
    {
        var (_, laptop, a, _) = await TwoCopiesAsync();

        var got = laptop.Media.Get(a.Id)!;
        Assert.Equal(@"C:\Users\me\OneDrive\Pictures\2024\a.jpg", got.Path);
        Assert.Equal([@"C:\Users\me\OneDrive\Pictures", @"C:\Users\me\OneDrive\Pictures\2024"], laptop.Media.GetFolders().Select(f => f.Path));
        Assert.Equal(@"C:\Users\me\OneDrive\Pictures", laptop.Media.GetFolders()[0].Name); // a root's name is its path
        Assert.Equal([a.Id], laptop.Media.SearchWords("a.jpg"));
        Assert.Equal(2, laptop.Media.SearchWords("pixel").Count);
        Assert.Equal(0, laptop.Replica.Pending); // what came from the hub isn't sent back
    }

    [Fact]
    public async Task The_hub_holds_shared_paths()
    {
        var (_, _, a, _) = await TwoCopiesAsync();

        var row = _hub.Find("Media", $"[{a.Id}]")!;
        Assert.Equal(@"{OneDrive}\Pictures\2024\a.jpg", row.Cells["Path"].Value);
    }

    [Fact]
    public async Task Changes_to_different_columns_of_one_photo_both_survive()
    {
        var (main, laptop, a, _) = await TwoCopiesAsync();

        laptop.Media.SetRating([a.Id], 4);
        main.Media.SetUtilityOverride([a.Id], true);
        await SyncAllAsync(laptop, main);

        foreach (var copy in new[] { main, laptop })
        {
            var got = copy.Media.Get(a.Id)!;
            Assert.Equal(4, got.Rating);
            using var db = copy.Database.Open();
            Assert.Equal(1, db.ExecuteScalar<long?>("SELECT UtilityOverride FROM Media WHERE Id = @Id", new { a.Id }));
        }
    }

    [Fact]
    public async Task The_later_change_wins_even_when_it_arrives_first()
    {
        var (main, laptop, a, _) = await TwoCopiesAsync();

        laptop.Media.SetRating([a.Id], 2); // made first, sent last
        await Task.Delay(5, Ct);
        main.Media.SetRating([a.Id], 5);
        await main.Replica.SyncAsync(Ct);
        await laptop.Replica.SyncAsync(Ct);
        await main.Replica.SyncAsync(Ct);

        Assert.Equal(5, main.Media.Get(a.Id)!.Rating);
        Assert.Equal(5, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_change_not_sent_yet_isnt_overwritten_by_an_older_one()
    {
        var (main, laptop, a, _) = await TwoCopiesAsync();

        main.Media.SetRating([a.Id], 1);
        await main.Replica.SyncAsync(Ct);
        await Task.Delay(5, Ct);
        laptop.Media.SetRating([a.Id], 3); // later, and still here when the laptop takes in the main PC's

        await laptop.Replica.SyncAsync(Ct);
        await main.Replica.SyncAsync(Ct);

        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
        Assert.Equal(3, main.Media.Get(a.Id)!.Rating);
    }

    /// <summary>A hub that lets something happen on a copy while it's taking in changes.</summary>
    private sealed class MeanwhileHub(ISyncHub inner) : ISyncHub
    {
        public Action? BeforePull { get; set; }

        public Task PushAsync(string replica, IReadOnlyList<RowChange> changes, CancellationToken ct = default) => inner.PushAsync(replica, changes, ct);

        public Task<PullResult> PullAsync(string replica, long since, int limit, CancellationToken ct = default)
        {
            var action = BeforePull;
            BeforePull = null;
            action?.Invoke();
            return inner.PullAsync(replica, since, limit, ct);
        }
    }

    [Fact]
    public async Task A_change_made_while_taking_in_others_is_kept_and_sent()
    {
        var (main, laptop, a, _) = await TwoCopiesAsync();
        var hub = new MeanwhileHub(_hub);
        var racing = new SyncReplica(laptop.Database, hub, new SyncPaths([(laptop.OneDrive, "{OneDrive}")]));

        main.Media.SetRating([a.Id], 1);
        await main.Replica.SyncAsync(Ct);
        await Task.Delay(5, Ct);
        hub.BeforePull = () => laptop.Media.SetRating([a.Id], 3); // after the laptop sent its changes, before it takes in the main PC's
        await racing.SyncAsync(Ct);

        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
        Assert.Equal(1, laptop.Replica.Pending);
        await SyncAllAsync(laptop, main);
        Assert.Equal(3, main.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task Removed_photos_leave_every_copy_and_its_search_index()
    {
        var (main, laptop, a, b) = await TwoCopiesAsync();
        main.Collections.AddTag([a.Id], "Beach");
        await SyncAllAsync(main, laptop);
        Assert.Equal([a.Id], laptop.Media.SearchWords("beach"));

        main.Media.Remove([a.Id]);
        await SyncAllAsync(main, laptop);

        Assert.Null(laptop.Media.Get(a.Id));
        Assert.NotNull(laptop.Media.Get(b.Id));
        Assert.Empty(laptop.Media.SearchWords("beach"));
        Assert.Empty(laptop.Media.SearchWords("a.jpg"));
        using var db = laptop.Database.Open();
        Assert.Equal(0, db.ExecuteScalar<long>("SELECT count(*) FROM MediaTags WHERE MediaId = @Id", new { a.Id }));
    }

    [Fact]
    public async Task A_tag_made_on_two_computers_at_once_is_one_tag()
    {
        var (main, laptop, a, b) = await TwoCopiesAsync();

        main.Collections.AddTag([a.Id], "Christmas");
        laptop.Collections.AddTag([b.Id], "christmas");
        await SyncAllAsync(main, laptop);

        foreach (var copy in new[] { main, laptop })
        {
            var tag = Assert.Single(copy.Collections.GetUserTags());
            Assert.Equal(2, tag.Count);
            Assert.Equal([a.Id, b.Id], copy.Media.SearchWords("christmas").Order());
        }
    }

    [Fact]
    public async Task Albums_made_on_two_computers_both_arrive_with_their_photos()
    {
        var (main, laptop, a, b) = await TwoCopiesAsync();

        main.Collections.AddToAlbum(main.Collections.CreateAlbum("Summer"), [a.Id]);
        laptop.Collections.AddToAlbum(laptop.Collections.CreateAlbum("Winter"), [b.Id, a.Id]);
        await SyncAllAsync(main, laptop);

        foreach (var copy in new[] { main, laptop })
        {
            var albums = copy.Collections.GetAlbums();
            Assert.Equal(["Summer", "Winter"], albums.Select(x => x.Name));
            Assert.Equal([1L, 2L], albums.Select(x => x.Count));
        }
    }

    [Fact]
    public async Task A_third_copy_joining_later_gets_everything_so_far()
    {
        var (main, laptop, a, _) = await TwoCopiesAsync();
        laptop.Media.SetRating([a.Id], 5);
        laptop.Collections.AddTag([a.Id], "Kitchen");
        main.Media.Remove([main.Media.SearchWords("b.jpg").Single()]);
        await SyncAllAsync(laptop, main);

        var kitchen = NewCopy(@"E:\OneDrive");
        await kitchen.Replica.SyncAsync(Ct);

        var only = Assert.Single(kitchen.Media.Query(new MediaFilter()));
        Assert.Equal(a.Id, only.Id);
        Assert.Equal(5, kitchen.Media.Get(a.Id)!.Rating);
        Assert.Equal(@"E:\OneDrive\Pictures\2024\a.jpg", kitchen.Media.Get(a.Id)!.Path);
        Assert.Equal([a.Id], kitchen.Media.SearchWords("kitchen"));
    }

    [Fact]
    public async Task A_stale_row_with_the_same_path_gives_way_to_the_hubs()
    {
        var (main, laptop, _, _) = await TwoCopiesAsync();
        using (var db = laptop.Database.Open()) // a folder the laptop has under another id (what removed it hasn't come yet)
            db.Execute(@"INSERT INTO _SyncQuiet VALUES (1); INSERT INTO Folders (Id, Path, Name) VALUES (999, 'C:\Users\me\OneDrive\Pictures\2025', '2025'); DELETE FROM _SyncQuiet;");

        var c = Add(main, @"2025\c.jpg");
        await SyncAllAsync(main, laptop);

        var folder = laptop.Media.GetFolders().Single(f => f.Name == "2025");
        Assert.Equal(c.FolderId, folder.Id);
        Assert.Equal([c.Id], laptop.Media.SearchWords("2025"));
    }

    [Fact]
    public async Task What_a_computer_is_doing_right_now_stays_on_it()
    {
        var (main, laptop, _, _) = await TwoCopiesAsync();

        main.Media.SetSyncValue("TranscribingNow", "42");
        main.Media.SetSyncValue("MomentsVersion", "3");
        await SyncAllAsync(main, laptop);

        Assert.Null(laptop.Media.GetSyncValue("TranscribingNow"));
        Assert.Equal("3", laptop.Media.GetSyncValue("MomentsVersion"));
    }

    [Fact]
    public async Task Migrating_again_keeps_the_copy_noting_its_changes()
    {
        var (main, laptop, a, _) = await TwoCopiesAsync();

        main.Database.Migrate(); // the triggers are made again
        main.Media.SetRating([a.Id], 3);
        await SyncAllAsync(main, laptop);

        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public void Paths_translate_both_ways_and_leave_others_alone()
    {
        var paths = new SyncPaths([(@"D:\OneDrive\", "{OneDrive}"), (@"D:\OneDrive\Pictures\Camera", "{Camera}")]);

        Assert.Equal(@"{OneDrive}\Pictures\a.jpg", paths.ToShared(@"d:\onedrive\Pictures\a.jpg"));
        Assert.Equal(@"{Camera}\b.jpg", paths.ToShared(@"D:\OneDrive\Pictures\Camera\b.jpg"));
        Assert.Equal("{OneDrive}", paths.ToShared(@"D:\OneDrive"));
        Assert.Equal(@"D:\OneDriveOld\a.jpg", paths.ToShared(@"D:\OneDriveOld\a.jpg"));
        Assert.Equal(@"D:\OneDrive\Pictures\a.jpg", paths.ToLocal(@"{OneDrive}\Pictures\a.jpg"));
        Assert.Equal(@"D:\OneDrive\Pictures\Camera\b.jpg", paths.ToLocal(@"{Camera}\b.jpg"));
        Assert.Equal("2024", paths.ToLocal("2024"));
    }

    [Fact]
    public void New_ids_go_up_and_tags_ids_follow_their_names()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => SyncIds.New()).ToList();
        Assert.Equal(ids.Order(), ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, id => Assert.InRange(id, 1L << 40, 1L << 53));

        Assert.Equal(SyncIds.TagHash("Christmas", 0), SyncIds.TagHash("christmas", 0));
        Assert.NotEqual(SyncIds.TagHash("Christmas", 0), SyncIds.TagHash("Christmas", 1));
        Assert.NotEqual(SyncIds.TagHash("Élan", 0), SyncIds.TagHash("élan", 0)); // NOCASE folds A–Z only
    }
}
