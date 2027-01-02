using System.Text.Json;
using Dapper;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Sync;

namespace PhotoGallery.Core.Tests;

/// <summary>
/// Computers sharing a library through a folder: the main PC (which shared it), the laptop and others, each with its own
/// database. Most tests share one folder, as if OneDrive delivered every file at once; one gives each computer its own
/// folder and delivers files between them in chosen orders, as OneDrive might.
/// </summary>
public sealed class SyncTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly string _temp = Path.Combine(Path.GetTempPath(), $"pg-sync-{Guid.NewGuid():N}");
    private readonly List<Computer> _computers = [];
    private LibraryFolder Folder => new(Path.Combine(_temp, "library"));

    public SyncTests() => Directory.CreateDirectory(_temp);

    private sealed class Computer
    {
        public required GalleryDatabase Database { get; init; }
        public required MediaRepository Media { get; init; }
        public required CollectionRepository Collections { get; init; }
        public required SyncReplica Replica { get; init; }
        public required string OneDrive { get; init; }
        public string Root => Path.Combine(OneDrive, "Pictures");
        public List<string> Roots { get; set; } = [];
        public Task<SyncResult> SyncAsync() => Replica.SyncAsync(Ct);
        public string Id => Replica.Id;
        public LibraryFolder Folder => Replica.Folder;
    }

    /// <summary>A computer with an empty library (or the database at <paramref name="database"/>), its OneDrive at <paramref name="oneDrive"/>.</summary>
    private Computer NewComputer(string oneDrive, LibraryFolder? folder = null, string? database = null)
    {
        var gallery = new GalleryDatabase(database ?? Path.Combine(_temp, $"{Guid.NewGuid():N}.db")) { Paths = new SyncPaths([(oneDrive, "{OneDrive}")]) };
        gallery.Migrate();
        var computer = new Computer
        {
            Database = gallery,
            Media = new MediaRepository(gallery),
            Collections = new CollectionRepository(gallery),
            Replica = new SyncReplica(gallery, folder ?? Folder) { BatchSize = 7 }, // small batches: several of them
            OneDrive = oneDrive,
        };
        _computers.Add(computer);
        return computer;
    }

    public void Dispose()
    {
        foreach (var computer in _computers) computer.Database.CloseConnections(); // only this test's: other classes run meanwhile
        try { Directory.Delete(_temp, recursive: true); } catch (IOException) { }
    }

    private static MediaItem Add(Computer computer, string relative, bool weakly = false, Action<MediaItem>? change = null)
    {
        var item = new MediaItem
        {
            Path = Path.Combine(computer.Root, relative),
            FileName = Path.GetFileName(relative),
            FileSize = 100,
            FileModified = 1,
            Kind = MediaKind.Photo,
            DateTaken = MediaRepository.ToUnix(new DateTime(2020, 1, 1)),
            DateSource = DateSource.Exif,
            CameraModel = "Pixel 8",
        };
        change?.Invoke(item);
        using var db = computer.Database.Open();
        using var tx = db.BeginTransaction();
        var folder = Path.GetDirectoryName(item.Path)!;
        void Write()
        {
            item.FolderId = computer.Media.EnsureFolder(db, tx, computer.Media.GetFolderIds(), folder, computer.Root);
            computer.Media.Upsert(db, tx, item, folder);
        }
        if (weakly) SyncSchema.Weakly(db, tx, Write); else Write();
        tx.Commit();
        return item;
    }

    /// <summary>The main PC shares its library of two photos and writes the first full copy; the laptop joins from it.</summary>
    private async Task<(Computer Main, Computer Laptop, MediaItem A, MediaItem B)> TwoComputersAsync()
    {
        var main = NewComputer(@"Q:\OneDrive");
        var a = Add(main, @"2024\a.jpg");
        var b = Add(main, @"2024\b.jpg");
        main.Replica.StartSharing("Main");
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        var laptop = await JoinAsync(@"C:\Users\me\OneDrive", "Laptop");
        return (main, laptop, a, b);
    }

    private async Task<Computer> JoinAsync(string oneDrive, string name, LibraryFolder? folder = null)
    {
        var computer = NewComputer(oneDrive, folder);
        computer.Roots = SyncReplica.Join(SyncReplica.LatestCopy(computer.Folder)!, computer.Folder, computer.Database, name);
        await computer.SyncAsync();
        return computer;
    }

    private static async Task SyncAllAsync(params Computer[] computers)
    {
        foreach (var computer in computers) await computer.SyncAsync();
        foreach (var computer in computers) await computer.SyncAsync();
    }

    private static long Scalar(Computer computer, string sql, object? args = null)
    {
        using var db = computer.Database.Open();
        return db.ExecuteScalar<long>(sql, args);
    }

    /// <summary>The batches of a computer's changes in the folder, from all its change files, in order.</summary>
    private static List<long> Batches(LibraryFolder folder, string computer)
    {
        var batches = new List<long>();
        foreach (var (_, path) in folder.ChangeFiles(computer))
            ChangeLogReader.Read(path, 0, 0, b => { batches.Add(b.Number); return true; });
        return batches;
    }

    /// <summary>A computer's change file that it's adding to now.</summary>
    private static string NewestChangeFile(LibraryFolder folder, string computer) => folder.ChangeFiles(computer)[^1].Path;

    // ---------- Joining ----------

    [Fact]
    public async Task A_computer_joins_with_its_own_paths_and_search_index()
    {
        var (_, laptop, a, _) = await TwoComputersAsync();

        var got = laptop.Media.Get(a.Id)!;
        Assert.Equal(@"C:\Users\me\OneDrive\Pictures\2024\a.jpg", got.Path);
        Assert.Equal([@"C:\Users\me\OneDrive\Pictures", @"C:\Users\me\OneDrive\Pictures\2024"], laptop.Media.GetFolders().Select(f => f.Path));
        Assert.Equal(@"C:\Users\me\OneDrive\Pictures", laptop.Media.GetFolders()[0].Name); // a root's name is its path
        Assert.Equal([@"C:\Users\me\OneDrive\Pictures"], laptop.Roots);
        Assert.Equal([a.Id], laptop.Media.SearchWords("a.jpg"));
        Assert.Equal(2, laptop.Media.SearchWords("pixel").Count);
        Assert.Equal(0, laptop.Replica.Pending); // what came in isn't written back out
        Assert.Equal("Laptop", laptop.Replica.Name);
        Assert.StartsWith("Laptop-", laptop.Id);
    }

    [Fact]
    public async Task Change_files_are_plain_text_with_shared_paths()
    {
        var (main, laptop, _, _) = await TwoComputersAsync();

        var c = Add(main, @"2025\c.jpg");
        Assert.Equal(2, (await main.SyncAsync()).Written); // the folder and the photo
        var file = NewestChangeFile(Folder, main.Id);
        Assert.Equal(Path.Combine(Folder.ComputerFolder(main.Id), "changes-000000001.jsonl"), file);
        var lines = File.ReadAllLines(file);
        Assert.Contains(lines, l => l.Contains(@"""Path"":""{OneDrive}\\Pictures\\2025\\c.jpg"""));
        Assert.DoesNotContain(lines, l => l.Contains(@"Q:\\OneDrive"));
        Assert.Equal(main.Id, JsonDocument.Parse(lines[0]).RootElement.GetProperty("computer").GetString());
        Assert.Equal(2, JsonDocument.Parse(lines[^1]).RootElement.GetProperty("changes").GetInt32());
        Assert.Equal(1, JsonDocument.Parse(lines[^1]).RootElement.GetProperty("batch").GetInt32());
        Assert.True(File.Exists(Folder.Readme));
        Assert.Equal(main.Replica.Base.ToString(), Folder.ReadLibrary()!.Library);
        var info = Folder.ReadComputer(main.Id)!;
        Assert.Equal(("Main", 1L), (info.Name, info.LastFile));

        await laptop.SyncAsync();
        Assert.Equal(@"C:\Users\me\OneDrive\Pictures\2025\c.jpg", laptop.Media.Get(c.Id)!.Path);
        Assert.Equal(1L, Folder.ReadComputer(laptop.Id)!.Read[main.Id]);

        // More changes go into the same file, after the first batch.
        main.Media.SetRating([c.Id], 3);
        await main.SyncAsync();
        Assert.Equal([file], Folder.ChangeFiles(main.Id).Select(f => f.Path));
        Assert.Equal([1L, 2L], Batches(Folder, main.Id));
        await laptop.SyncAsync();
        Assert.Equal(3, laptop.Media.Get(c.Id)!.Rating);
    }

    [Fact]
    public async Task After_a_copy_includes_some_of_a_change_file_the_next_batch_starts_a_new_one_and_the_old_goes()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        main.Media.SetRating([a.Id], 1);
        await main.SyncAsync();
        await laptop.SyncAsync();
        await main.Replica.WriteCopyAsync([main.Root], Ct); // includes batch 1
        main.Media.SetRating([a.Id], 2);
        await main.SyncAsync();

        Assert.Equal([1L, 2L], Folder.ChangeFiles(main.Id).Select(f => f.First));
        var pruned = main.Replica.PruneOwnChanges();
        Assert.Equal((1, 0), (pruned.Removed, pruned.Waiting)); // the laptop has read batch 1
        Assert.Equal([2L], Batches(Folder, main.Id));
        await laptop.SyncAsync();
        Assert.Equal(2, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_change_file_that_has_grown_big_gets_no_more_batches()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        var before = SyncReplica.ChangeFileMax;
        SyncReplica.ChangeFileMax = 100;
        try
        {
            for (var i = 1; i <= 3; i++) { main.Media.SetRating([a.Id], i); await main.SyncAsync(); }
        }
        finally { SyncReplica.ChangeFileMax = before; }

        Assert.Equal([1L, 2L, 3L], Folder.ChangeFiles(main.Id).Select(f => f.First));
        var result = await laptop.SyncAsync();
        Assert.Equal(3, result.BatchesRead);
        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_computer_joining_later_gets_everything_from_an_old_copy_or_a_new_one()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        laptop.Media.SetRating([a.Id], 5);
        laptop.Collections.AddTag([a.Id], "Kitchen");
        main.Media.Remove([b.Id]);
        await SyncAllAsync(laptop, main);

        var kitchen = await JoinAsync(@"E:\OneDrive", "Kitchen"); // from the first copy, then the change files since
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        var den = await JoinAsync(@"F:\OneDrive", "Den"); // from a copy that has it all

        foreach (var computer in new[] { kitchen, den })
        {
            var only = Assert.Single(computer.Media.Query(new MediaFilter()));
            Assert.Equal(a.Id, only.Id);
            Assert.Equal(5, computer.Media.Get(a.Id)!.Rating);
            Assert.Equal(Path.Combine(computer.Root, @"2024\a.jpg"), computer.Media.Get(a.Id)!.Path);
            Assert.Equal([a.Id], computer.Media.SearchWords("kitchen"));
        }
        Assert.Equal(main.Replica.ReadPositions[laptop.Id], den.Replica.ReadPositions[laptop.Id]);
    }

    [Fact]
    public async Task A_rebuilt_computer_keeps_its_id_and_reads_its_own_files_the_copy_lacks()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        laptop.Media.SetRating([a.Id], 4);
        await laptop.SyncAsync(); // its file 1, in no copy

        var rebuilt = NewComputer(laptop.OneDrive);
        SyncReplica.Join(SyncReplica.LatestCopy(Folder)!, Folder, rebuilt.Database, "Laptop", computer: laptop.Id);
        await rebuilt.SyncAsync();
        Assert.Equal(laptop.Id, rebuilt.Id);
        Assert.Equal(4, rebuilt.Media.Get(a.Id)!.Rating);

        rebuilt.Media.SetRating([a.Id], 5);
        await rebuilt.SyncAsync();
        Assert.Equal([1L, 2L], Batches(Folder, laptop.Id));
        Assert.Equal([1L, 2L], Folder.ChangeFiles(laptop.Id).Select(f => f.First)); // a file of its own for the rebuilt one
        await main.SyncAsync();
        Assert.Equal(5, main.Media.Get(a.Id)!.Rating);
    }

    // ---------- Merging ----------

    [Fact]
    public async Task A_picture_chosen_for_someone_arrives_and_says_whose_picture_to_make_again()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        long person;
        using (var db = main.Database.Open())
        {
            person = db.ExecuteScalar<long>("INSERT INTO People (OneDrivePersonId, Name) VALUES ('p1', 'Megan') RETURNING Id");
            db.Execute("INSERT INTO MediaFaces (MediaId, PersonId) VALUES (@a, @person), (@b, @person)", new { a = a.Id, b = b.Id, person });
        }
        await SyncAllAsync(main, laptop);

        using (var db = main.Database.Open())
            db.Execute("UPDATE People SET CoverMediaId = @b WHERE Id = @person", new { b = b.Id, person });
        await main.SyncAsync();
        var arrived = await laptop.SyncAsync();

        Assert.Equal(b.Id, Scalar(laptop, "SELECT CoverMediaId FROM People WHERE Id = @person", new { person }));
        Assert.Equal([person], arrived.People);

        // Taking a photo off them changes whose picture it may be, too.
        using (var db = main.Database.Open())
            db.Execute("DELETE FROM MediaFaces WHERE MediaId = @a AND PersonId = @person", new { a = a.Id, person });
        await main.SyncAsync();
        Assert.Equal([person], (await laptop.SyncAsync()).People);
    }

    [Fact]
    public async Task Changes_to_different_fields_of_one_photo_both_survive()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        laptop.Media.SetRating([a.Id], 4);
        main.Media.SetUtilityOverride([a.Id], true);
        await SyncAllAsync(laptop, main);

        foreach (var computer in new[] { main, laptop })
        {
            Assert.Equal(4, computer.Media.Get(a.Id)!.Rating);
            Assert.Equal(1, Scalar(computer, "SELECT UtilityOverride FROM Media WHERE Id = @Id", new { a.Id }));
        }
    }

    [Fact]
    public async Task The_later_change_wins_even_when_it_arrives_first()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        laptop.Media.SetRating([a.Id], 2); // made first, written last
        await Task.Delay(5, Ct);
        main.Media.SetRating([a.Id], 5);
        await main.SyncAsync();
        await laptop.SyncAsync();
        await main.SyncAsync();

        Assert.Equal(5, main.Media.Get(a.Id)!.Rating);
        Assert.Equal(5, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_change_not_written_yet_isnt_overwritten_by_an_older_one()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        main.Media.SetRating([a.Id], 1);
        await main.SyncAsync();
        await Task.Delay(5, Ct);
        laptop.Media.SetRating([a.Id], 3); // later, and still waiting here when the laptop reads the main PC's

        await laptop.SyncAsync();
        await main.SyncAsync();

        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
        Assert.Equal(3, main.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_change_made_while_reading_is_kept_and_written()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        main.Media.SetRating([a.Id], 1);
        await main.SyncAsync();
        await Task.Delay(5, Ct);
        laptop.Replica.BeforeReading = () => // after the laptop wrote its changes, before it reads the main PC's
        {
            laptop.Replica.BeforeReading = null;
            laptop.Media.SetRating([a.Id], 3);
        };
        await laptop.SyncAsync();

        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
        Assert.Equal(1, laptop.Replica.Pending);
        await SyncAllAsync(laptop, main);
        Assert.Equal(3, main.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task Removed_photos_leave_every_computer_and_its_search_index()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        main.Collections.AddTag([a.Id], "Beach");
        await SyncAllAsync(main, laptop);
        Assert.Equal([a.Id], laptop.Media.SearchWords("beach"));

        main.Media.Remove([a.Id]);
        await main.SyncAsync();
        var result = await laptop.SyncAsync();

        Assert.Equal([a.Id], result.Removed);
        Assert.Null(laptop.Media.Get(a.Id));
        Assert.NotNull(laptop.Media.Get(b.Id));
        Assert.Empty(laptop.Media.SearchWords("beach"));
        Assert.Empty(laptop.Media.SearchWords("a.jpg"));
        Assert.Equal(0, Scalar(laptop, "SELECT count(*) FROM MediaTags WHERE MediaId = @Id", new { a.Id }));
    }

    [Fact]
    public async Task A_tag_added_to_a_photo_removed_elsewhere_goes_with_it()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        laptop.Collections.AddTag([a.Id], "Beach");
        main.Media.Remove([a.Id]);
        await SyncAllAsync(main, laptop);

        foreach (var computer in new[] { main, laptop })
        {
            Assert.Null(computer.Media.Get(a.Id));
            Assert.Equal(0, Scalar(computer, "SELECT count(*) FROM MediaTags"));
        }
    }

    [Fact]
    public async Task A_removed_photo_isnt_brought_back_by_an_older_change_but_comes_back_when_added_again()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        laptop.Media.SetRating([a.Id], 5); // before it hears the photo was removed
        await Task.Delay(5, Ct);
        main.Media.Remove([a.Id]);
        await main.SyncAsync();
        await laptop.SyncAsync();
        await main.SyncAsync();
        Assert.Null(main.Media.Get(a.Id));
        Assert.Null(laptop.Media.Get(a.Id));

        await Task.Delay(5, Ct);
        var again = Add(main, @"2024\a.jpg"); // the file is put back
        await SyncAllAsync(main, laptop);
        Assert.Equal(0, laptop.Media.Get(again.Id)!.Rating);
        Assert.Equal([again.Id], laptop.Media.SearchWords("a.jpg"));

        // One made since sharing (its id from its path) comes back under the same id.
        var c = Add(main, @"2025\c.jpg");
        await SyncAllAsync(main, laptop);
        main.Media.Remove([c.Id]);
        await SyncAllAsync(main, laptop);
        Assert.Null(laptop.Media.Get(c.Id));
        await Task.Delay(5, Ct);
        Assert.Equal(c.Id, Add(main, @"2025\c.jpg").Id);
        await SyncAllAsync(main, laptop);
        Assert.Equal([c.Id], laptop.Media.SearchWords("c.jpg"));
    }

    [Fact]
    public async Task A_tag_made_on_two_computers_at_once_is_one_tag()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();

        main.Collections.AddTag([a.Id], "Christmas");
        laptop.Collections.AddTag([b.Id], "christmas");
        await SyncAllAsync(main, laptop);

        foreach (var computer in new[] { main, laptop })
        {
            var tag = Assert.Single(computer.Collections.GetUserTags());
            Assert.Equal(2, tag.Count);
            Assert.Equal([a.Id, b.Id], computer.Media.SearchWords("christmas").Order());
        }
    }

    [Fact]
    public async Task Albums_made_on_two_computers_both_arrive_with_their_photos()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();

        main.Collections.AddToAlbum(main.Collections.CreateAlbum("Summer"), [a.Id]);
        laptop.Collections.AddToAlbum(laptop.Collections.CreateAlbum("Winter"), [b.Id, a.Id]);
        await SyncAllAsync(main, laptop);

        foreach (var computer in new[] { main, laptop })
        {
            var albums = computer.Collections.GetAlbums();
            Assert.Equal(["Summer", "Winter"], albums.Select(x => x.Name));
            Assert.Equal([1L, 2L], albums.Select(x => x.Count));
        }
    }

    [Fact]
    public async Task The_same_new_photo_on_two_computers_is_one_row()
    {
        var (main, laptop, _, _) = await TwoComputersAsync();

        var onLaptop = Add(laptop, @"2025\c.jpg", change: i => i.CameraModel = "Pixel 9");
        await Task.Delay(5, Ct);
        var onMain = Add(main, @"2025\c.jpg");
        Assert.Equal(onMain.Id, onLaptop.Id);
        Assert.Equal(onMain.FolderId, onLaptop.FolderId);
        await laptop.SyncAsync();
        var result = await main.SyncAsync();
        await laptop.SyncAsync();

        Assert.Equal(0, result.Skipped);
        foreach (var computer in new[] { main, laptop })
        {
            Assert.Equal(3, computer.Media.Query(new MediaFilter()).Count);
            Assert.Equal("Pixel 8", computer.Media.Get(onMain.Id)!.CameraModel); // the main PC's, written later
            Assert.Equal(3, computer.Media.GetFolders().Count);
        }
    }

    [Fact]
    public async Task Details_from_a_files_name_alone_give_way_to_its_own()
    {
        var (main, laptop, _, _) = await TwoComputersAsync();

        // The laptop has the new file online-only: it knows only its name, and the date in it.
        var guess = Add(laptop, @"2025\20250704_101500.jpg", weakly: true, change: i =>
        {
            i.DateTaken = MediaRepository.ToUnix(new DateTime(2025, 7, 4, 10, 15, 0));
            i.DateSource = DateSource.FileName;
            i.CameraModel = null;
        });
        await laptop.SyncAsync();
        await Task.Delay(5, Ct);
        var real = Add(main, @"2025\20250704_101500.jpg", change: i => i.DateTaken = MediaRepository.ToUnix(new DateTime(2025, 7, 4, 10, 15, 3)));
        Assert.Equal(guess.Id, real.Id);
        await SyncAllAsync(main, laptop);

        foreach (var computer in new[] { main, laptop })
        {
            var got = computer.Media.Get(real.Id)!;
            Assert.Equal(("Pixel 8", DateSource.Exif), (got.CameraModel, got.DateSource));
            Assert.Equal(real.DateTaken, got.DateTaken);
        }

        // And the other way round: a guess made after the real details came isn't written out.
        var d = Add(main, @"2025\d.jpg");
        await SyncAllAsync(main, laptop);
        Add(laptop, @"2025\d.jpg", weakly: true, change: i => i.CameraModel = null);
        Assert.Equal(0, (await laptop.SyncAsync()).Written);
        await main.SyncAsync();
        Assert.Equal("Pixel 8", main.Media.Get(d.Id)!.CameraModel);
    }

    [Fact]
    public async Task A_date_set_on_one_computer_is_everyones_and_is_written_where_it_was_waiting()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        var set = MediaRepository.ToUnix(new DateTime(2011, 9, 24, 15, 30, 0));

        new DateRepository(laptop.Database).SetDates([new DateChange(a.Id, set)]);
        await SyncAllAsync(laptop, main);
        var got = main.Media.Get(a.Id)!;
        Assert.Equal((set, DateSource.Set, DateWrite.Waiting, a.DateTaken), (got.DateTaken, got.DateSource, got.DateWrite, got.DateBefore));

        // The computer in charge writes it into the file; reading the file's name alone elsewhere doesn't undo it.
        Assert.True(new DateRepository(main.Database).Finish(a.Id, set, DateWrite.None));
        Add(laptop, @"2024\a.jpg", weakly: true, change: i => (i.DateTaken, i.DateSource) = (MediaRepository.ToUnix(new DateTime(2024, 1, 1)), DateSource.FileName));
        await SyncAllAsync(main, laptop);
        foreach (var computer in new[] { main, laptop })
        {
            got = computer.Media.Get(a.Id)!;
            Assert.Equal((set, DateSource.Set, DateWrite.None), (got.DateTaken, got.DateSource, got.DateWrite));
        }
    }

    [Fact]
    public async Task Whether_a_file_is_on_the_disk_is_each_computers_own()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        var kitchen = await JoinAsync(Path.Combine(_temp, "kitchen-onedrive"), "Kitchen");
        Directory.CreateDirectory(Path.Combine(kitchen.Root, "2025"));
        File.WriteAllText(Path.Combine(kitchen.Root, @"2025\c.jpg"), "a photo"); // OneDrive brought it to the kitchen PC

        Assert.True(laptop.Media.Get(a.Id)!.OnlineOnly); // not on the laptop's disk
        var c = Add(main, @"2025\c.jpg");
        await SyncAllAsync(main, kitchen, laptop);
        Assert.False(kitchen.Media.Get(c.Id)!.OnlineOnly);
        Assert.True(laptop.Media.Get(c.Id)!.OnlineOnly);

        using (var db = laptop.Database.Open()) db.Execute("UPDATE Media SET OnlineOnly = 0 WHERE Id = @Id", new { a.Id });
        Assert.Equal(0, laptop.Replica.Pending); // nothing for the others
    }

    [Fact]
    public async Task What_a_computer_is_doing_right_now_stays_on_it()
    {
        var (main, laptop, _, _) = await TwoComputersAsync();

        main.Media.SetSyncValue("TranscribingNow", "42");
        main.Media.SetSyncValue("MomentsVersion", "3");
        await SyncAllAsync(main, laptop);

        Assert.Null(laptop.Media.GetSyncValue("TranscribingNow"));
        Assert.Equal("3", laptop.Media.GetSyncValue("MomentsVersion"));

        await main.Replica.WriteCopyAsync([main.Root], Ct); // nor in a full copy
        var kitchen = await JoinAsync(@"E:\OneDrive", "Kitchen");
        Assert.Null(kitchen.Media.GetSyncValue("TranscribingNow"));
        Assert.Equal("3", kitchen.Media.GetSyncValue("MomentsVersion"));
        using var db = kitchen.Database.Open();
        Assert.Equal(main.Id, ComputerInCharge.Id(db));
    }

    [Fact]
    public async Task Migrating_again_keeps_the_computer_noting_its_changes()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        main.Database.Migrate(); // the triggers are made again
        main.Media.SetRating([a.Id], 3);
        await SyncAllAsync(main, laptop);

        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task When_two_rows_claim_one_unique_value_the_one_made_first_stays_everywhere()
    {
        var (main, laptop, _, _) = await TwoComputersAsync();

        // Two tags with one name under different ids (as a tag renamed on one computer and made on another could be).
        using (var db = main.Database.Open()) db.Execute("INSERT INTO Tags (Id, Name, Source, TagType) VALUES (1001, 'Beach', 0, 0)");
        await Task.Delay(5, Ct);
        using (var db = laptop.Database.Open()) db.Execute("INSERT INTO Tags (Id, Name, Source, TagType) VALUES (2002, 'Beach', 0, 0)");
        await SyncAllAsync(laptop, main);

        foreach (var computer in new[] { main, laptop })
        {
            using var db = computer.Database.Open();
            Assert.Equal([1001L], db.Query<long>("SELECT Id FROM Tags WHERE Name = 'Beach'"));
        }
    }

    [Fact]
    public async Task Files_arriving_in_any_order_leave_every_computer_the_same()
    {
        // Each computer has its own view of the folder; OneDrive delivers files between them when told.
        LibraryFolder View(string name) => new(Path.Combine(_temp, "views", name));

        var main = NewComputer(@"Q:\OneDrive", View("main"));
        var a = Add(main, @"2024\a.jpg");
        var b = Add(main, @"2024\b.jpg");
        main.Replica.StartSharing("Main");
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        foreach (var name in new[] { "laptop", "kitchen", "first", "second" }) Deliver(View("main"), View(name));
        var laptop = await JoinAsync(@"C:\OneDrive", "Laptop", View("laptop"));
        var kitchen = await JoinAsync(@"D:\OneDrive", "Kitchen", View("kitchen"));
        var first = await JoinAsync(@"E:\OneDrive", "First", View("first"));
        var second = await JoinAsync(@"F:\OneDrive", "Second", View("second"));

        main.Media.SetRating([a.Id], 1);
        await main.SyncAsync();
        await Task.Delay(5, Ct);
        laptop.Media.SetRating([a.Id], 2);
        laptop.Collections.AddTag([b.Id], "Snow");
        await laptop.SyncAsync();
        await Task.Delay(5, Ct);
        kitchen.Media.SetRating([a.Id], 3);
        kitchen.Media.SetUtilityOverride([b.Id], true);
        kitchen.Collections.AddToAlbum(kitchen.Collections.CreateAlbum("Trip"), [a.Id, b.Id]);
        await kitchen.SyncAsync();
        await Task.Delay(5, Ct);
        main.Media.Remove([b.Id]);
        await main.SyncAsync();

        Computer[] writers = [main, laptop, kitchen];
        foreach (var writer in Enumerable.Reverse(writers)) { Deliver(writer.Folder, first.Folder); await first.SyncAsync(); }
        foreach (var writer in writers) { Deliver(writer.Folder, second.Folder); await second.SyncAsync(); }
        for (var round = 0; round < 2; round++)
            foreach (var computer in writers)
            {
                foreach (var other in writers) Deliver(other.Folder, computer.Folder);
                await computer.SyncAsync();
            }

        var expected = State(first);
        Assert.Equal("a:3:0 | Trip:a | ", expected);
        foreach (var computer in new[] { second, main, laptop, kitchen }) Assert.Equal(expected, State(computer));
    }

    /// <summary>Copies every finished file one view of the library folder has and another lacks (as OneDrive would).</summary>
    private static void Deliver(LibraryFolder from, LibraryFolder to)
    {
        if (!Directory.Exists(from.Root)) return;
        foreach (var path in Directory.EnumerateFiles(from.Root, "*", SearchOption.AllDirectories))
        {
            if (LibraryFolder.IsPartial(path)) continue;
            var target = Path.Combine(to.Root, Path.GetRelativePath(from.Root, path));
            if (File.Exists(target) && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(path)) continue;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(path, target, overwrite: true);
        }
    }

    /// <summary>A computer's photos (name:rating:utility), albums and tags, to compare computers.</summary>
    private static string State(Computer computer)
    {
        using var db = computer.Database.Open();
        var photos = db.Query<string>("SELECT replace(FileName, '.jpg', '') || ':' || Rating || ':' || coalesce(UtilityOverride, 0) FROM Media ORDER BY FileName");
        var albums = db.Query<string>("SELECT a.Name || ':' || group_concat(replace(m.FileName, '.jpg', ''), ',') FROM Albums a JOIN AlbumMedia am ON am.AlbumId = a.Id JOIN Media m ON m.Id = am.MediaId GROUP BY a.Id ORDER BY a.Name");
        var tags = db.Query<string>("SELECT t.Name || ':' || replace(m.FileName, '.jpg', '') FROM MediaTags mt JOIN Tags t ON t.Id = mt.TagId JOIN Media m ON m.Id = mt.MediaId ORDER BY 1");
        return $"{string.Join(",", photos)} | {string.Join(",", albums)} | {string.Join(",", tags)}";
    }

    // ---------- Clocks, formats and files ----------

    [Fact]
    public async Task A_clock_behind_another_computers_cant_make_a_later_change_lose()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();

        // A computer whose clock is an hour fast rates the photo.
        const string fast = "Fast-0000";
        var ahead = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds();
        using (var writer = new ChangeLogWriter(Folder.ChangeFile(fast, 1), 1, fast, create: true))
        {
            writer.Write(new ChangeLine("Media", $"[{a.Id}]", ahead, ChangeKind.Set, new() { ["Rating"] = 2L }, Born: main.Replica.Base, Rest: []));
            writer.Commit(1, "fast");
        }
        await laptop.SyncAsync();
        Assert.Equal(2, laptop.Media.Get(a.Id)!.Rating);

        laptop.Media.SetRating([a.Id], 4); // later, though the laptop's clock says it's earlier than the fast one's
        await SyncAllAsync(laptop, main);
        Assert.Equal(4, laptop.Media.Get(a.Id)!.Rating);
        Assert.Equal(4, main.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_computer_writing_a_newer_format_isnt_read()
    {
        var (_, laptop, a, _) = await TwoComputersAsync();

        const string newer = "Newer-0000";
        Directory.CreateDirectory(Folder.ComputerFolder(newer));
        File.WriteAllLines(Folder.ChangeFile(newer, 1),
        [
            $$"""{"segment":1,"computer":"{{newer}}","format":{{LibraryFolder.Format + 1}},"made":"2026-12-29T10:00:00.000Z"}""",
            $$$"""{"table":"Media","key":[{{{a.Id}}}],"at":"2026-12-29T10:00:00.000Z","set":{"Rating":5},"born":"1970-01-01T00:00:00.000Z x","rest":{}}""",
            """{"batch":1,"changes":1,"written":"2026-12-29T10:00:00.000Z","writer":"x"}""",
        ]);
        var result = await laptop.SyncAsync();

        Assert.Equal([newer], result.NewerFormat);
        Assert.Equal(0, laptop.Media.Get(a.Id)!.Rating);
        Assert.False(laptop.Replica.ReadPositions.ContainsKey(newer));
    }

    [Fact]
    public async Task A_batch_only_partly_here_waits_and_one_read_twice_changes_nothing()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        main.Media.SetRating([a.Id], 3);
        await main.SyncAsync();
        var path = NewestChangeFile(Folder, main.Id);
        var whole = File.ReadAllText(path);

        File.WriteAllText(path, whole[..whole.LastIndexOf("{\"batch\"", StringComparison.Ordinal)]); // OneDrive has brought part of it
        Assert.Equal(0, (await laptop.SyncAsync()).BatchesRead);
        Assert.Equal(0, laptop.Media.Get(a.Id)!.Rating);
        File.WriteAllText(path, whole[..^5]); // all but the end of its last line
        Assert.Equal(0, (await laptop.SyncAsync()).BatchesRead);

        File.WriteAllText(path, whole);
        Assert.Equal(1, (await laptop.SyncAsync()).BatchesRead);
        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
        Assert.Equal(0, (await laptop.SyncAsync()).BatchesRead);

        // The next batch is added to the file, and read from where the last ended.
        main.Media.SetRating([b.Id], 2);
        await main.SyncAsync();
        Assert.Equal([path], Folder.ChangeFiles(main.Id).Select(f => f.Path));
        Assert.Equal(1, (await laptop.SyncAsync()).BatchesRead);
        Assert.Equal(2, laptop.Media.Get(b.Id)!.Rating);
    }

    [Fact]
    public async Task A_batch_cut_short_by_a_crash_is_cut_off_before_the_next_is_added()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        main.Media.SetRating([a.Id], 3);
        await main.SyncAsync();
        var path = NewestChangeFile(Folder, main.Id);
        var length = new FileInfo(path).Length;
        File.AppendAllText(path, $$"""{"table":"Media","key":[{{a.Id}}],"at":"2026-12-29T10:00:00.000Z","set":{"Rating":1},"born":""" + "\n{\"table\":\"Me");

        main.Media.SetRating([a.Id], 4);
        await main.SyncAsync();
        Assert.Equal([1L, 2L], Batches(Folder, main.Id));
        Assert.DoesNotContain("\"Rating\":1", File.ReadAllText(path)[(int)length..]);
        await laptop.SyncAsync();
        Assert.Equal(4, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_batch_that_has_lost_a_line_is_not_taken_in_until_it_comes_whole()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        main.Media.SetRating([a.Id, b.Id], 3); // one batch, two changes
        await main.SyncAsync();
        var path = NewestChangeFile(Folder, main.Id);
        var whole = File.ReadAllText(path);
        var lines = whole.Split('\n').ToList();
        lines.RemoveAt(lines.FindLastIndex(l => l.StartsWith("{\"batch\"", StringComparison.Ordinal)) - 1); // one change gone
        File.WriteAllText(path, string.Join('\n', lines));

        Assert.Equal(0, (await laptop.SyncAsync()).BatchesRead);
        Assert.Equal(0, laptop.Media.Get(a.Id)!.Rating); // nothing of it, not half
        Assert.Equal(0, laptop.Media.Get(b.Id)!.Rating);

        File.WriteAllText(path, whole);
        Assert.Equal(1, (await laptop.SyncAsync()).BatchesRead);
        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
        Assert.Equal(3, laptop.Media.Get(b.Id)!.Rating);
    }

    [Fact]
    public async Task A_read_position_that_isnt_where_the_next_batch_starts_reads_the_file_from_its_start()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        main.Media.SetRating([a.Id], 3);
        await main.SyncAsync();
        await laptop.SyncAsync();
        main.Media.SetRating([b.Id], 2);
        await main.SyncAsync();
        main.Media.SetRating([a.Id], 5);
        await main.SyncAsync();
        var (first, path) = Folder.ChangeFiles(main.Id)[^1];
        var ends = new List<long>();
        ChangeLogReader.Read(path, 0, 0, batch => { ends.Add(batch.End); return true; });

        // The laptop has where the last batch but one ends, not the one it took in last (however that came about).
        using (var db = laptop.Database.Open())
            Assert.Equal(1, db.Execute("UPDATE _SyncMeta SET Value = @value WHERE Key = @key",
                new { key = $"At:{main.Id}", value = $"{first}:{ends[^2]}" }));
        await laptop.SyncAsync();
        Assert.Equal(2, laptop.Media.Get(b.Id)!.Rating);
        Assert.Equal(5, laptop.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public void A_folder_with_another_librarys_data_isnt_this_ones()
    {
        var main = NewComputer(@"Q:\OneDrive");
        Add(main, @"2024\a.jpg");
        var alone = NewComputer(@"Q:\OneDrive", new LibraryFolder(Path.Combine(_temp, "alone")));
        main.Replica.StartSharing("Main");
        Assert.True(main.Replica.Belongs(Folder));
        Assert.False(alone.Replica.Belongs(Folder)); // not shared: no shared library is its

        var other = NewComputer(@"Q:\OneDrive", new LibraryFolder(Path.Combine(_temp, "other")));
        Add(other, @"2024\b.jpg");
        other.Replica.StartSharing("Other");
        Assert.False(other.Replica.Belongs(Folder)); // a library of its own
        Assert.False(main.Replica.Belongs(other.Folder));

        File.Delete(Folder.LibraryFile); // a folder from before library.json: its own computer's folder tells
        Assert.True(main.Replica.Belongs(Folder));
        Assert.False(other.Replica.Belongs(Folder));
    }

    [Fact]
    public async Task A_batch_written_just_before_a_crash_but_not_noted_counts_as_written()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        main.Media.SetRating([a.Id], 3);
        var before = Path.Combine(_temp, "before.db");
        using (var db = main.Database.Open()) db.Execute("VACUUM INTO @before", new { before });
        await main.SyncAsync(); // batch 1 written; then the database is as it was before (the crash)
        main.Database.CloseConnections();
        File.Copy(before, main.Database.Path, overwrite: true);
        foreach (var suffix in new[] { "-wal", "-shm" }) File.Delete(main.Database.Path + suffix);
        Assert.True(main.Replica.Pending > 0);

        main.Media.SetRating([b.Id], 2);
        var id = main.Id;
        await main.SyncAsync();
        Assert.Equal(id, main.Id); // not taken for another computer writing as it
        Assert.Equal([1L, 2L], Batches(Folder, main.Id));
        await laptop.SyncAsync();
        Assert.Equal((3, 2), (laptop.Media.Get(a.Id)!.Rating, laptop.Media.Get(b.Id)!.Rating));
    }

    /// <summary>
    /// As the first format had them: <paramref name="computer"/>'s files 1 and 2, one per batch (rating
    /// <paramref name="a"/> 1, then <paramref name="b"/> 2), in its <c>changes\</c> folder.
    /// </summary>
    private string WriteOldChangeFiles(string computer, Stamp born, MediaItem a, MediaItem b)
    {
        var old = Folder.OldChanges(computer);
        Directory.CreateDirectory(old);
        for (var n = 1; n <= 2; n++)
        {
            var at = Stamp.Time(DateTimeOffset.UtcNow.AddMilliseconds(n).ToUnixTimeMilliseconds());
            File.WriteAllLines(Path.Combine(old, $"{n:D9}.jsonl"),
            [
                $$"""{"file":{{n}},"computer":"{{computer}}","format":1,"written":"{{at}}"}""",
                $$$"""{"table":"Media","key":[{{{(n == 1 ? a.Id : b.Id)}}}],"at":"{{{at}}}","set":{"Rating":{{{n}}}},"born":"{{{born}}}","rest":{}}""",
                """{"end":1}""",
            ]);
        }
        return old;
    }

    [Fact]
    public async Task The_first_formats_change_files_move_into_the_new_kind_with_their_numbers()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        // The computer's next file is 3.
        var old = WriteOldChangeFiles(main.Id, main.Replica.Base, a, b);
        File.WriteAllText(Path.Combine(old, "~000000003.jsonl.partial"), "{"); // from a crash while writing
        File.SetAttributes(Path.Combine(old, "000000001.jsonl"), FileAttributes.ReadOnly);
        new DirectoryInfo(old).Attributes |= FileAttributes.ReadOnly; // as OneDrive can leave them
        using (var db = main.Database.Open()) db.Execute("INSERT OR REPLACE INTO _SyncMeta (Key, Value) VALUES ('NextFile', 3)");

        main.Media.SetUtilityOverride([a.Id], true);
        await main.SyncAsync();
        Assert.False(Directory.Exists(old));
        Assert.Equal([1L, 3L], Folder.ChangeFiles(main.Id).Select(f => f.First));
        Assert.EndsWith(".jsonl.gz", Folder.ChangeFiles(main.Id)[0].Path);
        Assert.Equal([1L, 2L, 3L], Batches(Folder, main.Id));

        Assert.Equal(3, (await laptop.SyncAsync()).BatchesRead);
        Assert.Equal((1, 2), (laptop.Media.Get(a.Id)!.Rating, laptop.Media.Get(b.Id)!.Rating));
        Assert.True(laptop.Media.Get(a.Id)!.UtilityOverride);
    }

    [Fact]
    public async Task First_format_change_files_OneDrive_wont_let_go_of_yet_dont_stop_the_sync_and_arent_moved_twice()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        var old = WriteOldChangeFiles(main.Id, main.Replica.Base, a, b);
        using (var db = main.Database.Open()) db.Execute("INSERT OR REPLACE INTO _SyncMeta (Key, Value) VALUES ('NextFile', 3)");

        main.Media.SetUtilityOverride([a.Id], true);
        using (new FileStream(Path.Combine(old, "000000002.jsonl"), FileMode.Open, FileAccess.Read, FileShare.Read)) // OneDrive has it
            await main.SyncAsync();
        Assert.Equal([Path.Combine(old, "000000002.jsonl")], Directory.GetFiles(old));
        Assert.Equal([1L, 3L], Folder.ChangeFiles(main.Id).Select(f => f.First));

        await Task.Delay(20, Ct); // later than the first format's batches
        main.Media.SetRating([a.Id], 5);
        await main.SyncAsync(); // file 2 is in the moved file already: it just goes
        Assert.False(Directory.Exists(old));
        Assert.Equal([1L, 3L], Folder.ChangeFiles(main.Id).Select(f => f.First));
        Assert.Equal([1L, 2L, 3L, 4L], Batches(Folder, main.Id));

        Assert.Equal(4, (await laptop.SyncAsync()).BatchesRead);
        Assert.Equal((5, 2), (laptop.Media.Get(a.Id)!.Rating, laptop.Media.Get(b.Id)!.Rating));
    }

    [Fact]
    public async Task A_computer_joining_again_as_itself_with_first_format_files_the_copy_lacks_takes_them_in()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        // The kitchen PC wrote two batches in the first format; the copy has the first. Then it was wiped, before it ran
        // a version with the new kind of change file, and joins again as itself.
        var kitchen = SyncReplica.NewComputerId("Kitchen");
        Directory.CreateDirectory(Folder.ComputerFolder(kitchen));
        WriteOldChangeFiles(kitchen, main.Replica.Base, a, b);
        using (var db = main.Database.Open()) db.Execute("INSERT OR REPLACE INTO _SyncMeta (Key, Value) VALUES (@key, 1)", new { key = $"Read:{kitchen}" });
        await main.Replica.WriteCopyAsync([main.Root], Ct);

        var again = NewComputer(@"D:\OneDrive");
        SyncReplica.Join(SyncReplica.LatestCopy(Folder)!, Folder, again.Database, "Kitchen", kitchen);
        await again.SyncAsync();
        Assert.Equal(kitchen, again.Id);
        Assert.Equal(2, again.Media.Get(b.Id)!.Rating); // its own second batch, which the copy didn't have
        again.Media.SetRating([a.Id], 4);
        await again.SyncAsync();
        Assert.Equal([1L, 2L, 3L], Batches(Folder, kitchen));
    }

    [Fact]
    public async Task A_computer_copied_from_another_takes_a_new_id()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        laptop.Media.SetRating([a.Id], 1);
        await laptop.SyncAsync();

        // The laptop's disk is copied to a new computer, and both go on.
        var copied = Path.Combine(_temp, "copied.db");
        using (var db = laptop.Database.Open()) db.Execute("VACUUM INTO @copied", new { copied });
        var clone = NewComputer(laptop.OneDrive, database: copied);
        laptop.Media.SetRating([b.Id], 2);
        await laptop.SyncAsync();
        await Task.Delay(5, Ct);
        clone.Media.SetRating([a.Id], 5);
        await clone.SyncAsync();

        Assert.NotEqual(laptop.Id, clone.Id);
        await SyncAllAsync(main, laptop, clone);
        foreach (var computer in new[] { main, laptop, clone })
        {
            Assert.Equal(5, computer.Media.Get(a.Id)!.Rating);
            Assert.Equal(2, computer.Media.Get(b.Id)!.Rating);
        }
    }

    // ---------- Full copies ----------

    [Fact]
    public async Task A_new_copy_reuses_the_pieces_that_didnt_change_and_old_ones_go()
    {
        var (main, _, a, _) = await TwoComputersAsync();
        var first = SyncReplica.ReadManifest(SyncReplica.LatestCopy(Folder)!);
        var written = first.Pieces.ToDictionary(p => p.File, p => File.GetLastWriteTimeUtc(Path.Combine(Folder.Copies, p.File)));
        await Task.Delay(20, Ct);
        var second = SyncReplica.ReadManifest(await main.Replica.WriteCopyAsync([main.Root], Ct));
        Assert.Equal(first.Pieces.Select(p => p.File), second.Pieces.Select(p => p.File)); // nothing changed
        foreach (var (file, time) in written) // and nothing touched: OneDrive would upload it all again
            Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Combine(Folder.Copies, file)));

        // A few pieces, each of several tables: the small ones together, the photos with what's about each.
        Assert.Equal(["Library", "Media"], first.Pieces.Select(p => p.Table));

        main.Collections.AddTag([a.Id], "Beach"); // a tag (small) and a photo's tag (with the photo)
        await Task.Delay(5, Ct);
        var third = SyncReplica.ReadManifest(await main.Replica.WriteCopyAsync([main.Root], Ct));
        var fresh = third.Pieces.Select(p => p.File).Except(second.Pieces.Select(p => p.File)).ToList();
        Assert.Equal(2, fresh.Count);
        Assert.Contains(fresh, f => f.StartsWith("Library-"));
        Assert.Contains(fresh, f => f.StartsWith("Media-"));

        main.Media.SetRating([a.Id], 5); // only the photos' piece changes
        await Task.Delay(5, Ct);
        var fourth = SyncReplica.ReadManifest(await main.Replica.WriteCopyAsync([main.Root], Ct));
        Assert.Contains(third.Pieces.Single(p => p.Table == "Library").File, fourth.Pieces.Select(p => p.File));
        Assert.DoesNotContain(third.Pieces.Single(p => p.Table == "Media").File, fourth.Pieces.Select(p => p.File));
        var joined = await JoinAsync(@"E:\OneDrive", "Kitchen");
        Assert.Equal(5, joined.Media.Get(a.Id)!.Rating);
        Assert.Equal([a.Id], joined.Media.SearchWords("beach"));

        for (var i = 0; i < SyncReplica.CopiesKept; i++) { await Task.Delay(5, Ct); await main.Replica.WriteCopyAsync([main.Root], Ct); }
        Assert.Equal(SyncReplica.CopiesKept, Directory.GetFiles(Folder.Copies, "*.json").Length);

        var oldMedia = Path.Combine(Folder.Copies, first.Pieces.Single(p => p.Table == "Media").File);
        Assert.True(File.Exists(oldMedia)); // no kept copy lists it, but it's new: a copy being written might
        File.SetLastWriteTimeUtc(oldMedia, DateTime.UtcNow.AddDays(-2));
        SyncReplica.PruneCopies(Folder);
        Assert.False(File.Exists(oldMedia));
    }

    /// <summary>The main PC changes a photo twice, writes a copy that has both, and changes it once more (batch 3, in a new file).</summary>
    private async Task ChangesAroundACopyAsync(Computer main, MediaItem a)
    {
        for (var i = 1; i <= 2; i++) { main.Media.SetRating([a.Id], i); await main.SyncAsync(); }
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        main.Media.SetRating([a.Id], 3);
        await main.SyncAsync();
    }

    [Fact]
    public async Task Change_files_go_once_a_copy_has_them_and_every_computer_has_read_them()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        await ChangesAroundACopyAsync(main, a);

        var waiting = main.Replica.PruneOwnChanges();
        Assert.Equal((0, 1), (waiting.Removed, waiting.Waiting)); // the laptop hasn't read batches 1 and 2 (in one file)
        Assert.Equal(["Laptop"], waiting.WaitingFor);

        await laptop.SyncAsync();
        var pruned = main.Replica.PruneOwnChanges();
        Assert.Equal((1, 0), (pruned.Removed, pruned.Waiting));
        Assert.True(pruned.Bytes > 0);
        Assert.Equal([3L], Batches(Folder, main.Id)); // the copy doesn't have it
        Assert.Equal(3, laptop.Media.Get(a.Id)!.Rating);
        var joined = await JoinAsync(@"E:\OneDrive", "Kitchen"); // from the copy, and file 3
        Assert.Equal(3, joined.Media.Get(a.Id)!.Rating);
    }

    [Fact]
    public async Task A_computer_away_too_long_doesnt_hold_change_files_back_and_is_told()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        var away = await JoinAsync(@"E:\OneDrive", "Away");
        await ChangesAroundACopyAsync(main, a);
        await laptop.SyncAsync();
        var info = Folder.ReadComputer(away.Id)!;
        Folder.WriteComputer(new ComputerInfo { Id = info.Id, Name = info.Name, LastFile = info.LastFile, Read = info.Read, Written = DateTimeOffset.UtcNow.AddDays(-40) });

        Assert.Equal(1, main.Replica.PruneOwnChanges().Removed);
        Assert.Equal([3L], Batches(Folder, main.Id));
        var result = await away.SyncAsync();
        Assert.Equal([main.Id], result.Behind);
    }

    [Fact]
    public async Task A_computer_joining_while_a_new_copy_lets_change_files_go_starts_again_from_it()
    {
        var main = NewComputer(@"Q:\OneDrive");
        var a = Add(main, @"2024\a.jpg");
        main.Replica.StartSharing("Main");
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        main.Media.SetRating([a.Id], 4); // after the copy: it comes in a change file
        await main.SyncAsync();

        // Just as the kitchen PC comes to that file, the main PC writes a new copy and lets the file go (nothing knows of
        // a computer still joining).
        var paths = new AppPaths(Path.Combine(_temp, "kitchen"));
        paths.EnsureCreated();
        var said = new Said
        {
            Heard = line =>
            {
                if (line != "Taking in the changes made since the copy (about 1 MB)…") return; // before the first is taken in
                main.Replica.WriteCopyAsync([main.Root], Ct).GetAwaiter().GetResult();
                Assert.Equal(1, main.Replica.PruneOwnChanges().Removed);
            },
        };
        var oneDrive = @"C:\Users\me\OneDrive";
        await JoinedLibrary.PrepareAsync(paths, Folder, new SyncPaths([(oneDrive, "{OneDrive}")]), "Kitchen", progress: said, ct: Ct);
        JoinedLibrary.ApplyPending(paths);

        var kitchen = NewComputer(oneDrive, database: paths.Database);
        Assert.Equal(4, kitchen.Media.Get(a.Id)!.Rating);
        Assert.Contains("A newer full copy of the library came meanwhile: starting again from it…", said.Lines);
        Assert.Equal(new[] { kitchen.Id, main.Id }.Order(StringComparer.Ordinal), Folder.ComputerIds().Order(StringComparer.Ordinal)); // one kitchen PC
    }

    // ---------- Indexing ----------

    /// <summary>A photo file with its date in it, written the same on every computer (OneDrive keeps the time it was written).</summary>
    private static string PutFile(Computer computer, string relative, DateTime? taken = null, bool onlineOnly = false)
    {
        var path = Path.Combine(computer.Root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Jpeg(taken ?? new DateTime(2024, 5, 1, 9, 0, 0)));
        File.SetLastWriteTimeUtc(path, new DateTime(2024, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        if (onlineOnly) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline); // as a placeholder
        return path;
    }

    /// <summary>The smallest JPEG with a date taken: an Exif segment with DateTimeOriginal, and no picture.</summary>
    private static byte[] Jpeg(DateTime taken)
    {
        var date = System.Text.Encoding.ASCII.GetBytes(taken.ToString("yyyy:MM:dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + "\0");
        var tiff = new List<byte>();
        void U16(int v) { tiff.Add((byte)v); tiff.Add((byte)(v >> 8)); }
        void U32(int v) { U16(v & 0xFFFF); U16(v >> 16); }
        tiff.AddRange("II"u8.ToArray()); U16(42); U32(8);
        U16(1); U16(0x8769); U16(4); U32(1); U32(26); U32(0);           // IFD0: where the Exif IFD is
        U16(1); U16(0x9003); U16(2); U32(date.Length); U32(44); U32(0); // the Exif IFD: DateTimeOriginal
        tiff.AddRange(date);
        byte[] app1 = [.. "Exif\0\0"u8.ToArray(), .. tiff];
        var length = app1.Length + 2;
        return [0xFF, 0xD8, 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. app1, 0xFF, 0xD9];
    }

    private static Task<Indexing.IndexResult> IndexAsync(Computer computer) =>
        new Indexing.LibraryIndexer(computer.Database, computer.Media).RunAsync([computer.Root], ct: Ct);

    private static long IdOf(Computer computer, string name) => computer.Media.SearchWords(name).Single();

    [Fact]
    public async Task A_library_kept_in_the_photo_folder_is_found_there_and_its_files_are_not_indexed()
    {
        var main = NewComputer(Path.Combine(_temp, "main-onedrive"), new LibraryFolder(Path.Combine(_temp, "main-onedrive", "Pictures", LibraryFolder.FolderName)));
        var other = Path.Combine(_temp, "main-onedrive", "Documents");
        Directory.CreateDirectory(other);
        Assert.Null(LibraryFolder.Find([other, main.Root])); // nothing shared yet

        PutFile(main, @"2024\a.jpg");
        await IndexAsync(main);
        main.Replica.StartSharing("Main");
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        // A picture in the library's folder (a thumbnail, say, or something put there by hand) isn't a photo of the library.
        PutFile(main, Path.Combine(LibraryFolder.FolderName, "computers", "stray.jpg"));
        var result = await IndexAsync(main);

        using (var db = main.Database.Open())
            Assert.Equal([@"2024\a.jpg"], db.Query<string>("SELECT Path FROM Media").Select(p => Path.GetRelativePath(main.Root, p)));
        Assert.Equal(0, result.Added);
        Assert.Equal(main.Folder.Root, LibraryFolder.Find([other, main.Root])?.Root); // found in the photo folder
        Assert.True(LibraryFolder.IsInside(Path.Combine(main.Folder.Root, "computers", "x", "changes-000000001.jsonl")));
        Assert.True(LibraryFolder.IsInside(main.Folder.Root));
        Assert.False(LibraryFolder.IsInside(Path.Combine(main.Root, "Photo Gallery Database trip", "a.jpg"))); // only that folder
        Assert.False(LibraryFolder.IsInside(Path.Combine(main.Root, "2024", "a.jpg")));
        Assert.True(main.Replica.Belongs(LibraryFolder.Find([main.Root])!));
    }

    /// <summary>The main PC indexes a.jpg and b.jpg from its disk, shares the library and writes a copy; the laptop joins.</summary>
    private async Task<(Computer Main, Computer Laptop)> IndexedComputersAsync()
    {
        var main = NewComputer(Path.Combine(_temp, "main-onedrive"));
        PutFile(main, @"2024\a.jpg");
        PutFile(main, @"2024\b.jpg");
        await IndexAsync(main);
        main.Replica.StartSharing("Main");
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        var laptop = await JoinAsync(Path.Combine(_temp, "laptop-onedrive"), "Laptop");
        return (main, laptop);
    }

    [Fact]
    public async Task Any_computer_adds_new_photos_and_only_the_one_in_charge_removes_them()
    {
        var (main, laptop) = await IndexedComputersAsync();
        Assert.True(ComputerInCharge.IsThisComputer(main.Database));
        Assert.False(ComputerInCharge.IsThisComputer(laptop.Database));
        var b = IdOf(main, "b.jpg");

        PutFile(laptop, @"2024\a.jpg"); // OneDrive brought a.jpg to the laptop, not b.jpg
        PutFile(laptop, @"2025\c.jpg", new DateTime(2025, 1, 2, 3, 4, 5)); // put in on the laptop
        await IndexAsync(laptop);
        Assert.NotNull(laptop.Media.Get(b)); // not on its disk, but the laptop isn't in charge
        Assert.False(laptop.Media.Get(IdOf(laptop, "a.jpg"))!.OnlineOnly);
        Assert.Equal(2, (await laptop.SyncAsync()).Written); // c.jpg and its folder: reading a.jpg there changed nothing

        await main.SyncAsync();
        var c = IdOf(main, "c.jpg");
        Assert.Equal(MediaRepository.ToUnix(new DateTime(2025, 1, 2, 3, 4, 5)), main.Media.Get(c)!.DateTaken);
        await IndexAsync(main); // its change came before OneDrive brought the file: it may be on its way
        Assert.NotNull(main.Media.Get(c));

        File.Delete(Path.Combine(main.Root, @"2024\b.jpg"));
        await IndexAsync(main);
        await SyncAllAsync(main, laptop);
        Assert.Null(main.Media.Get(b));
        Assert.Null(laptop.Media.Get(b));

        // One that never reached the main PC's disk goes once it has been missing there a week (deleted before it got there).
        using (var db = main.Database.Open()) db.Execute("UPDATE _SyncMissing SET Since = Since - @week", new { week = (long)TimeSpan.FromDays(8).TotalMilliseconds });
        await IndexAsync(main);
        await SyncAllAsync(main, laptop);
        Assert.Null(laptop.Media.Get(c));

        // Handing over: now the laptop removes, and the main PC doesn't.
        ComputerInCharge.Take(laptop.Database);
        await SyncAllAsync(laptop, main);
        Assert.False(ComputerInCharge.IsThisComputer(main.Database));
        var a = IdOf(main, "a.jpg");
        File.Delete(Path.Combine(main.Root, @"2024\a.jpg"));
        await IndexAsync(main);
        Assert.NotNull(main.Media.Get(a));
        File.Delete(Path.Combine(laptop.Root, @"2024\a.jpg"));
        await IndexAsync(laptop);
        await SyncAllAsync(laptop, main);
        Assert.Null(main.Media.Get(a));
    }

    [Fact]
    public async Task A_file_only_in_OneDrive_here_is_known_by_its_name_until_a_computer_that_has_it_reads_it()
    {
        var (main, laptop) = await IndexedComputersAsync();
        var a = IdOf(main, "a.jpg");

        PutFile(laptop, @"2024\a.jpg", onlineOnly: true); // known, with what the main PC read from it
        PutFile(laptop, @"2025\20250704_101500.jpg", new DateTime(2025, 7, 4, 10, 15, 3), onlineOnly: true); // new
        laptop.Media.SetSyncValue("MetadataVersion", null); // as after an update that reads files by new rules
        await IndexAsync(laptop);
        Assert.NotNull(laptop.Media.GetSyncValue("MetadataVersion"));
        var got = laptop.Media.Get(a)!;
        Assert.True(got.OnlineOnly);
        Assert.Equal(DateSource.Exif, got.DateSource); // left alone
        var guess = laptop.Media.Get(IdOf(laptop, "20250704_101500.jpg"))!;
        Assert.Equal((DateSource.FileName, MediaRepository.ToUnix(new DateTime(2025, 7, 4, 10, 15, 0))), (guess.DateSource, guess.DateTaken));
        await laptop.SyncAsync();

        // The main PC hears of the new photo before OneDrive brings it, then reads it from its disk.
        await main.SyncAsync();
        Assert.True(main.Media.Get(guess.Id)!.OnlineOnly);
        PutFile(main, @"2025\20250704_101500.jpg", new DateTime(2025, 7, 4, 10, 15, 3));
        await IndexAsync(main);
        await SyncAllAsync(main, laptop);
        foreach (var computer in new[] { main, laptop })
        {
            var real = computer.Media.Get(guess.Id)!;
            Assert.Equal((DateSource.Exif, MediaRepository.ToUnix(new DateTime(2025, 7, 4, 10, 15, 3))), (real.DateSource, real.DateTaken));
        }

        // Space freed up on the laptop: the file is only in OneDrive there now, which is the laptop's own business.
        var path = PutFile(laptop, @"2024\b.jpg");
        await IndexAsync(laptop);
        Assert.False(laptop.Media.Get(IdOf(laptop, "b.jpg"))!.OnlineOnly);
        File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.Offline);
        await IndexAsync(laptop);
        Assert.True(laptop.Media.Get(IdOf(laptop, "b.jpg"))!.OnlineOnly);
        Assert.Equal(0, (await laptop.SyncAsync()).Written);
    }

    [Fact]
    public async Task A_photo_removed_elsewhere_isnt_added_back_from_a_file_OneDrive_hasnt_removed_yet()
    {
        var (main, laptop) = await IndexedComputersAsync();
        var a = PutFile(laptop, @"2024\a.jpg");
        var b = PutFile(laptop, @"2024\b.jpg");
        await IndexAsync(laptop);

        File.Delete(Path.Combine(main.Root, @"2024\a.jpg"));
        File.Delete(Path.Combine(main.Root, @"2024\b.jpg"));
        await IndexAsync(main);
        await SyncAllAsync(main, laptop);
        await IndexAsync(laptop); // the laptop's OneDrive hasn't removed them yet
        Assert.Empty(laptop.Media.SearchWords("a.jpg"));
        Assert.Empty(laptop.Media.SearchWords("b.jpg"));

        File.SetLastWriteTimeUtc(a, DateTime.UtcNow.AddMinutes(1)); // changed since: a new photo
        using (var db = laptop.Database.Open()) // and b is still there days later (put back from the recycle bin, say)
            db.Execute("UPDATE _SyncGone SET At = At - @days WHERE Path = @b", new { days = (long)TimeSpan.FromDays(3).TotalMilliseconds, b });
        await IndexAsync(laptop);
        await SyncAllAsync(laptop, main);
        Assert.Single(main.Media.SearchWords("a.jpg"));
        Assert.Single(main.Media.SearchWords("b.jpg"));
    }

    [Fact]
    public async Task A_computer_can_be_in_charge_only_with_every_photo_on_its_disk()
    {
        var (main, laptop) = await IndexedComputersAsync();
        static void KeepOnDevice(string folder) => File.SetAttributes(folder, File.GetAttributes(folder) | (FileAttributes)0x80000); // attrib +p

        Assert.Contains("Always keep on this device", ComputerInCharge.WhyNot(main.Database, [main.Root]));
        KeepOnDevice(main.Root);
        Assert.Null(ComputerInCharge.WhyNot(main.Database, [main.Root]));

        Assert.Contains("isn't on this computer", ComputerInCharge.WhyNot(laptop.Database, [laptop.Root]));
        Directory.CreateDirectory(laptop.Root);
        KeepOnDevice(laptop.Root);
        Assert.Contains("2 of the library's photos", ComputerInCharge.WhyNot(laptop.Database, [laptop.Root])); // not on its disk yet
    }

    [Fact]
    public void The_copy_kept_from_before_sharing_opens_as_the_library_it_was()
    {
        var main = NewComputer(@"Q:\OneDrive");
        Add(main, @"2024\a.jpg");
        var copy = Path.Combine(_temp, "gallery.before-sharing.db");
        main.Database.SaveCopy(copy);
        main.Replica.StartSharing("Main");
        Add(main, @"2024\b.jpg");

        var before = new GalleryDatabase(copy);
        try
        {
            before.Migrate();
            using var db = before.Open();
            Assert.False(SyncSchema.IsEnabled(db));
            Assert.Equal(1, db.ExecuteScalar<long>("SELECT count(*) FROM Media"));
        }
        finally { before.CloseConnections(); }
        Assert.Equal(2, Scalar(main, "SELECT count(*) FROM Media"));
    }

    /// <summary>Hears progress at once (Progress&lt;T&gt; would post it to the thread pool).</summary>
    private sealed class Said : IProgress<string>
    {
        public List<string> Lines { get; } = [];
        /// <summary>Runs as each line is said, before the work goes on.</summary>
        public Action<string>? Heard { get; init; }
        public void Report(string value)
        {
            lock (Lines) Lines.Add(value);
            Heard?.Invoke(value);
        }
    }

    [Fact]
    public async Task What_a_computer_joining_would_read_on_top_of_the_copy_is_measured()
    {
        var (main, laptop, _, _) = await TwoComputersAsync();
        Assert.Equal(0, SyncReplica.ChangeBytesSinceLatestCopy(Folder));
        Add(main, @"2024\c.jpg");
        await main.SyncAsync();
        Add(laptop, @"2024\d.jpg");
        await laptop.SyncAsync();
        var both = SyncReplica.ChangeBytesSinceLatestCopy(Folder);
        Assert.True(both > 0);
        Assert.Equal(both, new[] { main, laptop }.Sum(c => Folder.ChangeFiles(c.Id).Sum(f => new FileInfo(f.Path).Length)));

        await main.SyncAsync(); // the laptop's file taken in, so the next copy has it
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        Assert.Equal(0, SyncReplica.ChangeBytesSinceLatestCopy(Folder));
    }

    [Fact]
    public async Task Working_out_Live_Photos_again_sends_only_what_changed()
    {
        // It runs after every indexing pass: rewriting each row (to 0, then back) sent 74,000 changes a time.
        var main = NewComputer(@"Q:\OneDrive");
        var still = Add(main, @"2024\IMG_0840.JPG", change: m => m.ContentId = "ABC");
        var mov = Add(main, @"2024\IMG_0840.MOV", change: m => { m.Kind = MediaKind.Video; m.ContentId = "ABC"; m.DurationMs = 2800; });
        var cloud = Add(main, @"2024\20260924_031147076_iOS.heic", change: m => m.ContentId = "XYZ");
        var pixel = Add(main, @"2024\PXL_1.MP.jpg", change: m => { m.MotionLength = 5000; m.MotionOffset = 10; });
        main.Media.RecomputeMotion();
        main.Replica.StartSharing("Main");
        await main.SyncAsync();

        main.Media.RecomputeMotion();
        Assert.Equal(0, (await main.SyncAsync()).Written);

        var later = Add(main, @"2024\IMG_0841.MOV", change: m => { m.Kind = MediaKind.Video; m.ContentId = "XYZ"; m.DurationMs = 2500; });
        await main.SyncAsync();
        main.Media.RecomputeMotion();
        Assert.Equal(2, (await main.SyncAsync()).Written); // the still that has its video now, and the video
        Assert.Equal(MotionSource.LocalPair, main.Media.Get(cloud.Id)!.Motion);
        Assert.Equal(later.Id, main.Media.Get(cloud.Id)!.PairedId);
        Assert.True(main.Media.Get(later.Id)!.IsHidden);
        Assert.Equal(mov.Id, main.Media.Get(still.Id)!.PairedId);
        Assert.Equal(MotionSource.Embedded, main.Media.Get(pixel.Id)!.Motion);
    }

    [Fact]
    public async Task A_library_joined_in_the_app_takes_the_old_ones_place_at_the_next_start()
    {
        var main = NewComputer(@"Q:\OneDrive");
        Add(main, @"2024\a.jpg");
        main.Replica.StartSharing("Main");
        await main.Replica.WriteCopyAsync([main.Root], Ct);
        Add(main, @"2024\b.jpg"); // after the copy: it comes in a change file
        await main.SyncAsync();

        // The kitchen PC's own library, and a thumbnail it made under one of its ids.
        var paths = new AppPaths(Path.Combine(_temp, "kitchen"));
        paths.EnsureCreated();
        var before = NewComputer(@"C:\Users\me\OneDrive", database: paths.Database);
        Add(before, @"old\x.jpg");
        before.Database.CloseConnections();
        Directory.CreateDirectory(Path.Combine(paths.Thumbnails, "01"));
        File.WriteAllText(Path.Combine(paths.Thumbnails, "01", "1.jpg"), "made under the old ids");

        var oneDrive = @"C:\Users\me\OneDrive";
        var said = new Said();
        var roots = await JoinedLibrary.PrepareAsync(paths, Folder, new SyncPaths([(oneDrive, "{OneDrive}")]), "Kitchen", progress: said, ct: Ct);
        Assert.Equal([Path.Combine(oneDrive, "Pictures")], roots);
        Assert.Contains(said.Lines, l => l.StartsWith("Reading the full copy of the library, 0%", StringComparison.Ordinal));
        Assert.Equal("Taking in the changes made since the copy (about 1 MB): 1 done so far…", said.Lines[^1]); // how far it is, to the end
        Assert.True(JoinedLibrary.IsPending(paths));
        Assert.Equal(1, Scalar(before, "SELECT count(*) FROM Media")); // the app goes on with the old one until it starts again
        before.Database.CloseConnections();

        var pending = JoinedLibrary.ApplyPending(paths);
        Assert.Equal(Folder.Root, pending!.Folder);
        Assert.Equal(roots, pending.Roots);
        Assert.False(JoinedLibrary.IsPending(paths));
        Assert.Single(Directory.GetFiles(paths.Root, "gallery.before-joining-*.db")); // kept, in case
        Assert.Empty(Directory.GetFiles(paths.Thumbnails, "*", SearchOption.AllDirectories));
        Assert.Null(JoinedLibrary.ApplyPending(paths)); // once only

        var kitchen = NewComputer(oneDrive, database: paths.Database);
        Assert.Equal("Kitchen", kitchen.Replica.Name);
        Assert.NotEqual(main.Id, kitchen.Id);
        Assert.Equal(
            [Path.Combine(oneDrive, @"Pictures\2024\a.jpg"), Path.Combine(oneDrive, @"Pictures\2024\b.jpg")],
            kitchen.Media.Query(new MediaFilter()).Select(m => kitchen.Media.GetPath(m.Id)).Order());
    }

    // ---------- Thumbnails ----------

    private static byte[] Thumb(string what) => [0xFF, 0xD8, .. System.Text.Encoding.ASCII.GetBytes(what), 0xFF, 0xD9];

    /// <summary>A thumbnail in a computer's cache, as if made there from the photo.</summary>
    private static void PutThumb(string cache, long id, string what)
    {
        var path = Imaging.ThumbnailCache.PathIn(cache, id);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Thumb(what));
    }

    private static void Edit(Computer computer, long id, long modified)
    {
        using var db = computer.Database.Open();
        db.Execute("INSERT INTO Edits (MediaId, OperationsJson, Modified) VALUES (@id, '[]', @modified) ON CONFLICT (MediaId) DO UPDATE SET Modified = excluded.Modified",
            new { id, modified });
    }

    [Fact]
    public async Task A_picture_made_of_someone_is_shared_until_another_photo_is_chosen_or_it_isnt_them()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        long person;
        using (var db = main.Database.Open())
        {
            person = db.ExecuteScalar<long>("INSERT INTO People (OneDrivePersonId, Name) VALUES ('p1', 'Megan') RETURNING Id");
            db.Execute("INSERT INTO MediaFaces (MediaId, PersonId) VALUES (@a, @person), (@b, @person)", new { a = a.Id, b = b.Id, person });
        }
        var onMain = new FacePacks(main.Database, Folder);
        var onLaptop = new FacePacks(laptop.Database, Folder);
        Assert.Null(await onMain.ReadAsync(person, Ct));

        Assert.True(onMain.Add(person, a.Id, Thumb("from a")));
        await SyncAllAsync(main, laptop);
        Assert.Equal(Thumb("from a"), await onLaptop.ReadAsync(person, Ct));

        // Another photo chosen on the laptop: the picture is out of date on both, until one of them makes it again.
        using (var db = laptop.Database.Open())
            db.Execute("UPDATE People SET CoverMediaId = @b WHERE Id = @person", new { b = b.Id, person });
        var arrived = await SyncBothAsync(laptop, main);
        Assert.Contains(person, arrived.People);
        Assert.Null(await onLaptop.ReadAsync(person, Ct));
        Assert.Null(await onMain.ReadAsync(person, Ct));
        Assert.True(onLaptop.Add(person, b.Id, Thumb("from b")));
        arrived = await SyncBothAsync(laptop, main);
        Assert.Contains(person, arrived.People); // the main PC forgets the one it kept
        Assert.Equal(Thumb("from b"), await onMain.ReadAsync(person, Ct));
        Assert.Equal(Thumb("from b"), await onLaptop.ReadAsync(person, Ct));
        // Both pictures are in packs, each in its maker's, added to at the end.
        Assert.True(onMain.Add(person, b.Id, Thumb("from b again")));
        Assert.Equal(Thumb("from a").Length + Thumb("from b again").Length, new FileInfo(onMain.PackPath(main.Id, 1)).Length);
        Assert.Equal(Thumb("from b again"), await onMain.ReadAsync(person, Ct));

        // The photo it shows turns out not to be them.
        using (var db = main.Database.Open())
            db.Execute("DELETE FROM MediaFaces WHERE MediaId = @b AND PersonId = @person", new { b = b.Id, person });
        Assert.Null(await onMain.ReadAsync(person, Ct));

        // Nobody to show: nothing shared.
        Assert.False(onMain.Add(person + 1, a.Id, Thumb("nobody")));
    }

    /// <summary>The first writes, the second reads: what arrived at the second.</summary>
    private static async Task<SyncResult> SyncBothAsync(Computer from, Computer to)
    {
        await from.SyncAsync();
        return await to.SyncAsync();
    }

    [Fact]
    public async Task Thumbnails_go_into_packs_and_a_computer_without_the_photo_shows_them()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        var mainCache = Path.Combine(_temp, "main-thumbs");
        var laptopCache = Path.Combine(_temp, "laptop-thumbs");
        PutThumb(mainCache, a.Id, "a");
        PutThumb(mainCache, b.Id, "b");
        var onMain = new ThumbPacks(main.Database, Folder, mainCache);
        var onLaptop = new ThumbPacks(laptop.Database, Folder, laptopCache);

        Assert.Equal(2, onMain.Write());
        Assert.Equal(0, onMain.Write()); // nothing waiting now
        Assert.True(File.Exists(onMain.PackPath(main.Id, 1)));
        await SyncAllAsync(main, laptop);
        var got = await onLaptop.ReadAsync(a.Id, Ct);
        Assert.Equal(Thumb("a"), got!.Value.Jpeg);
        Assert.True(got.Value.Current);

        using var cache = new Imaging.ThumbnailCache(laptopCache) { Shared = onLaptop.ReadAsync };
        var path = await cache.GetOrCreateAsync(b.Id, laptop.Media.Get(b.Id)!.Path, Ct); // b isn't on the laptop's disk
        Assert.Equal(Thumb("b"), File.ReadAllBytes(path!));
        Assert.True(cache.TryGetCached(b.Id, out _));
        Assert.Equal(0, onLaptop.Write()); // taken from a pack, of a photo not on its disk: nothing to pack

        // Edited on the laptop: the packed one is out of date until a computer that has the photo makes it again.
        Edit(laptop, a.Id, 1000);
        await SyncAllAsync(laptop, main);
        Assert.False((await onLaptop.ReadAsync(a.Id, Ct))!.Value.Current);
        File.Delete(Imaging.ThumbnailCache.PathIn(mainCache, a.Id)); // the main PC forgets its own when the edit comes
        Assert.Equal(0, onMain.Write());
        PutThumb(mainCache, a.Id, "a edited"); // and makes it again when it's next shown
        Assert.Equal(1, onMain.Write());
        Assert.True(File.Exists(onMain.PackPath(main.Id, 2)));
        await SyncAllAsync(main, laptop);
        got = await onLaptop.ReadAsync(a.Id, Ct);
        Assert.Equal(Thumb("a edited"), got!.Value.Jpeg);
        Assert.True(got.Value.Current);
    }

    [Fact]
    public async Task A_pack_no_thumbnail_is_in_any_more_goes_once_every_computer_knows()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        var mainCache = Path.Combine(_temp, "main-thumbs");
        var onMain = new ThumbPacks(main.Database, Folder, mainCache);
        var onLaptop = new ThumbPacks(laptop.Database, Folder, Path.Combine(_temp, "laptop-thumbs"));
        PutThumb(mainCache, a.Id, "a");
        onMain.Write(); // pack 1: a
        PutThumb(mainCache, b.Id, "b");
        onMain.Write(); // pack 2: b
        await SyncAllAsync(main, laptop);
        var inUse = onMain.Prune();
        Assert.Equal((0, 0), (inUse.Removed, inUse.Waiting)); // both in use

        // Edited and packed again: nothing is in pack 1 now.
        Edit(main, a.Id, 1000);
        PutThumb(mainCache, a.Id, "a edited");
        onMain.Write(); // pack 3
        var held = onMain.Prune();
        Assert.Equal((0, 1), (held.Removed, held.Waiting)); // the move isn't written out yet
        await main.SyncAsync();
        held = onMain.Prune();
        Assert.Equal((0, 1), (held.Removed, held.Waiting));
        Assert.Equal(["Laptop"], held.WaitingFor); // which still shows a from pack 1
        Assert.Equal(Thumb("a"), (await onLaptop.ReadAsync(a.Id, Ct))!.Value.Jpeg);

        await SyncAllAsync(laptop, main);
        var pruned = onMain.Prune();
        Assert.Equal((1, 0), (pruned.Removed, pruned.Waiting));
        Assert.True(pruned.Bytes > 0);
        Assert.False(File.Exists(onMain.PackPath(main.Id, 1)));
        Assert.True(File.Exists(onMain.PackPath(main.Id, 2)));
        Assert.Equal(Thumb("a edited"), (await onLaptop.ReadAsync(a.Id, Ct))!.Value.Jpeg);

        // The newest stays with nothing in it, or its number would be used again.
        main.Media.Remove([a.Id]);
        await SyncAllAsync(main, laptop);
        Assert.Equal(0, onMain.Prune().Removed);
        Assert.True(File.Exists(onMain.PackPath(main.Id, 3)));

        // A pack gone that still had thumbnails in it (lost, or a restored copy that knew older ones): they're packed again.
        File.Delete(onMain.PackPath(main.Id, 2));
        Assert.Equal(1, onMain.Write());
        await SyncAllAsync(main, laptop);
        Assert.Equal(Thumb("b"), (await onLaptop.ReadAsync(b.Id, Ct))!.Value.Jpeg);
    }

    [Fact]
    public async Task A_pack_another_computer_moved_a_thumbnail_out_of_waits_for_every_computer_to_hear_of_it()
    {
        var (main, laptop, a, b) = await TwoComputersAsync();
        var kitchen = await JoinAsync(@"E:\OneDrive", "Kitchen");
        var mainCache = Path.Combine(_temp, "main-thumbs");
        var laptopCache = Path.Combine(_temp, "laptop-thumbs");
        var onMain = new ThumbPacks(main.Database, Folder, mainCache);
        PutThumb(mainCache, a.Id, "a");
        onMain.Write(); // pack 1: a
        PutThumb(mainCache, b.Id, "b");
        onMain.Write(); // pack 2: b
        await SyncAllAsync(main, laptop, kitchen);

        // Edited and packed again on the laptop: the main PC hears of it, the kitchen PC not yet.
        using (var db = laptop.Database.Open()) db.Execute("UPDATE Media SET OnlineOnly = 0 WHERE Id = @Id", a);
        Edit(laptop, a.Id, 1000);
        PutThumb(laptopCache, a.Id, "a edited");
        new ThumbPacks(laptop.Database, Folder, laptopCache).Write();
        await laptop.SyncAsync();
        await main.SyncAsync();

        var held = onMain.Prune();
        Assert.Equal((0, 1), (held.Removed, held.Waiting));
        Assert.Equal(["Kitchen"], held.WaitingFor); // which still has a in pack 1
        await kitchen.SyncAsync();
        Assert.Equal(1, onMain.Prune().Removed);
        Assert.False(File.Exists(onMain.PackPath(main.Id, 1)));
    }

    [Fact]
    public async Task A_photo_packed_on_two_computers_at_once_comes_out_as_one_of_them_not_a_mix()
    {
        var (main, laptop, a, _) = await TwoComputersAsync();
        var mainCache = Path.Combine(_temp, "main-thumbs");
        var laptopCache = Path.Combine(_temp, "laptop-thumbs");
        var onMain = new ThumbPacks(main.Database, Folder, mainCache);
        var onLaptop = new ThumbPacks(laptop.Database, Folder, laptopCache);
        PutThumb(mainCache, a.Id, "a");
        onMain.Write();
        Edit(main, a.Id, 1000);
        await SyncAllAsync(main, laptop);

        // Both have it on their disk, make it again and pack it before either hears of the other's: the main PC's goes in
        // its pack 2, the laptop's in its pack 1 (the number the main PC's old one had).
        using (var db = laptop.Database.Open()) db.Execute("UPDATE Media SET OnlineOnly = 0 WHERE Id = @Id", a);
        PutThumb(mainCache, a.Id, "made on the main PC");
        PutThumb(laptopCache, a.Id, "made on the laptop");
        Assert.Equal(1, onMain.Write());
        Assert.Equal(1, onLaptop.Write());
        await SyncAllAsync(main, laptop);

        var there = (await onMain.ReadAsync(a.Id, Ct))?.Jpeg;
        Assert.Contains(there, new[] { Thumb("made on the main PC"), Thumb("made on the laptop") });
        Assert.Equal(there, (await onLaptop.ReadAsync(a.Id, Ct))?.Jpeg);
    }

    [Fact]
    public async Task An_out_of_date_thumbnail_is_shown_until_a_current_one_can_be_had()
    {
        var (main, laptop, _, b) = await TwoComputersAsync();
        var mainCache = Path.Combine(_temp, "main-thumbs");
        var laptopCache = Path.Combine(_temp, "laptop-thumbs");
        PutThumb(mainCache, b.Id, "b");
        new ThumbPacks(main.Database, Folder, mainCache).Write();
        Edit(main, b.Id, 2000); // edited on the main PC, and not made again yet
        await SyncAllAsync(main, laptop);

        var onLaptop = new ThumbPacks(laptop.Database, Folder, laptopCache);
        using var cache = new Imaging.ThumbnailCache(laptopCache) { Shared = onLaptop.ReadAsync };
        var source = laptop.Media.Get(b.Id)!.Path;
        var path = await cache.GetOrCreateAsync(b.Id, source, Ct);
        Assert.Equal(Thumb("b"), File.ReadAllBytes(path!)); // better than none
        Assert.False(cache.TryGetCached(b.Id, out _)); // but not taken as current
        Assert.Equal(path, await cache.GetOrCreateAsync(b.Id, source, Ct));
        Assert.False(Imaging.ThumbnailCache.HasCurrent(laptopCache, b.Id));

        PutThumb(mainCache, b.Id, "b edited");
        new ThumbPacks(main.Database, Folder, mainCache).Write();
        await SyncAllAsync(main, laptop);
        cache.Invalidate([b.Id]); // as the app does when the change comes
        path = await cache.GetOrCreateAsync(b.Id, source, Ct);
        Assert.Equal(Thumb("b edited"), File.ReadAllBytes(path!));
        Assert.True(cache.TryGetCached(b.Id, out _));
    }

    // ---------- Paths and ids ----------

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
    public void New_ids_go_up_and_named_ids_follow_their_names()
    {
        var ids = Enumerable.Range(0, 1000).Select(_ => SyncIds.New()).ToList();
        Assert.Equal(ids.Order(), ids);
        Assert.Equal(ids.Count, ids.Distinct().Count());
        Assert.All(ids, id => Assert.InRange(id, 1L << 40, 1L << 53));

        Assert.Equal(SyncIds.TagHash("Christmas", 0), SyncIds.TagHash("christmas", 0));
        Assert.NotEqual(SyncIds.TagHash("Christmas", 0), SyncIds.TagHash("Christmas", 1));
        Assert.NotEqual(SyncIds.TagHash("Élan", 0), SyncIds.TagHash("élan", 0)); // NOCASE folds A–Z only

        var main = new SyncPaths([(@"D:\OneDrive", "{OneDrive}")]);
        var laptop = new SyncPaths([(@"C:\Users\me\OneDrive", "{OneDrive}")]);
        var photo = SyncIds.PathHash("media", @"D:\OneDrive\Pictures\a.jpg", main);
        Assert.Equal(photo, SyncIds.PathHash("media", @"c:\users\me\onedrive\pictures\A.JPG", laptop));
        Assert.NotEqual(photo, SyncIds.PathHash("folder", @"D:\OneDrive\Pictures\a.jpg", main));
        Assert.Equal(SyncIds.PathHash("folder", @"D:\OneDrive\Pictures\", main), SyncIds.PathHash("folder", @"C:\Users\me\OneDrive\Pictures", laptop));
        Assert.InRange(photo, 1L, 1L << 52);
    }
}
