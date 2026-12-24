using Dapper;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Media;
using PhotoGallery.Core.Places;
using PhotoGallery.Core.Search;

namespace PhotoGallery.Core.Tests;

public class LocatedPhotosTests
{
    internal static CityIndex Towns()
    {
        var towns = new CityIndex();
        towns.Add(new City("Munich", "DE", "02", 48.137, 11.575, 1_500_000));
        towns.Add(new City("Unterföhring", "DE", "02", 48.192, 11.643, 11_000)); // a suburb
        towns.Add(new City("Salzburg", "AT", "05", 47.800, 13.044, 150_000));
        towns.Add(new City("Spokane", "US", "WA", 47.659, -117.426, 229_000));
        towns.Add(new City("Coeur d'Alene", "US", "ID", 47.678, -116.780, 54_000));
        towns.Add(new City("London", "GB", "ENG", 51.507, -0.128, 8_900_000));
        return towns;
    }

    [Fact]
    public void A_photo_is_in_its_nearest_town_s_country_and_state()
    {
        var located = LocatedPhotos.Build([(1, 48.14, 11.58), (2, 47.80, 13.05), (3, 47.66, -117.40), (4, 47.68, -116.79)], Towns());

        Assert.Equal([1L], located.InCountry("DE"));
        Assert.Equal([2L], located.InCountry("AT"));
        Assert.Equal([3L, 4L], located.InCountry("US"));
        Assert.Equal([3L], located.InState("US", "WA"));
        Assert.Equal([4L], located.InState("US", "ID"));
        Assert.Equal(4, located.Count);
    }

    [Fact]
    public void A_big_town_takes_the_photos_around_it_whose_nearest_town_is_a_suburb()
    {
        var towns = Towns();
        var munich = towns.Search("munich").Single();
        var suburb = towns.Search("unterfohring").Single();
        // Nearer the suburb, but within Munich's reach (15 km); and one well out of it.
        var located = LocatedPhotos.Build([(1, 48.18, 11.63), (2, 48.45, 11.58)], towns);

        Assert.Equal([1L], located.InTown(munich));
        Assert.Equal([1L, 2L], located.InTown(suburb)); // 2 is nearer it (29 km) than Munich (35 km)
        Assert.Equal(15_000, LocatedPhotos.Reach(munich));
        Assert.Equal(1_500, LocatedPhotos.Reach(new City("Hamlet", "US", "WA", 0, 0, 900)));
    }

    [Fact]
    public void A_photo_far_from_any_town_is_in_no_country()
    {
        var located = LocatedPhotos.Build([(1, 45.0, -140.0)], Towns()); // the Pacific
        Assert.Empty(located.Countries);
        Assert.Equal(1, located.Count);
    }
}

public class SearchRankingTests
{
    [Fact]
    public void The_photos_near_the_best_match_are_kept_best_first()
    {
        // 20 photos from 0.30 down to 0.11: the best minus 0.07 keeps those at 0.23 and up, and at least twelve.
        var similarity = Enumerable.Range(0, 20).ToDictionary(i => (long)i, i => 0.30 - i * 0.01);

        var ranked = SearchRanking.Rank(similarity.Keys, id => similarity[id], []);

        Assert.Equal(Enumerable.Range(0, 12).Select(i => (long)i), ranked);
    }

    [Fact]
    public void A_narrow_spread_keeps_everything_close()
    {
        var similarity = Enumerable.Range(0, 30).ToDictionary(i => (long)i, i => 0.20 - i * 0.002);
        Assert.Equal(30, SearchRanking.Rank(similarity.Keys, id => similarity[id], []).Count);
    }

    [Fact]
    public void Photos_with_the_words_are_kept_and_come_higher()
    {
        var similarity = new Dictionary<long, double?> { [1] = 0.30, [2] = 0.25 };
        for (var i = 3; i < 20; i++) similarity[i] = 0.10 - i * 0.001; // far below the best: only the twelve are shown
        similarity[50] = null; // not compared yet

        var ranked = SearchRanking.Rank(similarity.Keys, id => similarity[id], [15, 50]);

        // 15 isn't among the twelve but has the words: it's in, above those that only look about as alike. 50 can't be
        // compared, so it goes in with the least alike shown, and up for having the words.
        Assert.Equal([1L, 2, 50, 15, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12], ranked);
    }
}

public sealed class LibraryNamesTests : IDisposable
{
    private const string Root = @"D:\Lib";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"pg-test-{Guid.NewGuid():N}.db");
    private readonly GalleryDatabase _db;
    private readonly MediaRepository _media;

    public LibraryNamesTests()
    {
        _db = new GalleryDatabase(_dbPath);
        _db.Migrate();
        _media = new MediaRepository(_db);
    }

    public void Dispose()
    {
        _db.CloseConnections();
        foreach (var f in new[] { _dbPath, _dbPath + "-wal", _dbPath + "-shm" }) File.Delete(f);
    }

    private long Add(string relative, DateTime taken, (double, double)? at = null, MediaKind kind = MediaKind.Photo)
    {
        var item = new MediaItem
        {
            Path = Path.Combine(Root, relative), FileName = Path.GetFileName(relative), FileSize = 100, FileModified = 1, Kind = kind,
            DateTaken = MediaRepository.ToUnix(taken), DateSource = DateSource.Exif, Latitude = at?.Item1, Longitude = at?.Item2,
        };
        using var db = _db.Open();
        using var tx = db.BeginTransaction();
        var folder = Path.GetDirectoryName(item.Path)!;
        item.FolderId = _media.EnsureFolder(db, tx, _media.GetFolderIds(), folder, Root);
        _media.Upsert(db, tx, item, folder);
        tx.Commit();
        return item.Id;
    }

    private void Execute(string sql, object? parameters = null)
    {
        using var db = _db.Open();
        db.Execute(sql, parameters);
    }

    private void Face(long mediaId, long personId) => Execute("INSERT INTO MediaFaces (MediaId, PersonId) VALUES (@mediaId, @personId)", new { mediaId, personId });

    private LibraryNames Names() =>
        LibraryNames.Build(_db, LocatedPhotos.Build(_media.GetLocations(), LocatedPhotosTests.Towns()));

    private HashSet<long> Find(string text)
    {
        var names = Names();
        return names.Find(SearchQuery.Parse(text, names.Vocabulary, new DateTime(2026, 12, 24)));
    }

    [Fact]
    public void Finds_someone_where_and_when_they_were()
    {
        Execute("INSERT INTO People (Id, Name) VALUES (1, 'Megan'), (2, 'Emily Stone'), (3, 'Hidden One')");
        Execute("UPDATE People SET Hidden = 1 WHERE Id = 3");
        var munich = Add(@"Trips\a.jpg", new DateTime(2019, 3, 1), (48.14, 11.58));
        var spokane = Add(@"Home\b.jpg", new DateTime(2019, 5, 1), (47.66, -117.40));
        var older = Add(@"Trips\c.jpg", new DateTime(2015, 3, 1), (48.13, 11.57));
        var both = Add(@"Home\d.jpg", new DateTime(2020, 1, 1), (47.66, -117.41));
        foreach (var id in new[] { munich, spokane, older, both }) Face(id, 1);
        Face(both, 2);
        Face(spokane, 3);

        Assert.Equal([munich, older], Find("megan in germany").Order());
        Assert.Equal([munich], Find("megan in germany in 2019"));
        Assert.Equal([spokane, both], Find("megan in washington").Order());
        Assert.Equal([both], Find("megan and emily"));
        Assert.Equal([both], Find("emily")); // a first name
        Assert.False(Names().Vocabulary.Has("hidden one", NameKind.Person));
        Assert.Equal([munich, older], Find("megan in munich germany").Order());

        // A GeoNames town of one word isn't a name of its own; under the name OneDrive gives a town, though, the photos
        // OneDrive didn't name are in it too.
        Assert.Empty(SearchQuery.Parse("megan in munich", Names().Vocabulary).Places);
        Execute("INSERT INTO Tags (Id, Name, Source, TagType) VALUES (7, 'Munich, Bavaria', 1, 3)");
        Execute("INSERT INTO MediaTags (MediaId, TagId) VALUES (@munich, 7)", new { munich });
        Assert.Equal([munich, older], Find("megan in munich").Order());
    }

    [Fact]
    public void A_folder_named_for_a_place_counts_but_not_one_with_most_of_the_library()
    {
        Execute("INSERT INTO People (Id, Name) VALUES (1, 'Megan')");
        var located = Add(@"Camera Roll\a.jpg", new DateTime(2019, 3, 1), (48.14, 11.58));
        var trip = Add(@"Germany 2015\Day 1\b.jpg", new DateTime(2015, 6, 1)); // no location
        var elsewhere = Add(@"Spain\c.jpg", new DateTime(2016, 6, 1));
        foreach (var id in new[] { located, trip, elsewhere }) Face(id, 1);
        for (var i = 0; i < 10; i++) Add($@"Other\filler{i}.jpg", new DateTime(2020, 1, 1)); // so the trip is a small part

        Assert.Equal([located, trip], Find("megan in germany").Order());

        // OneDrive's name for a town that's a word of a big folder: just its own photos.
        var roll = Add(@"Camera Roll\d.jpg", new DateTime(2020, 1, 1));
        for (var i = 0; i < 6; i++) Add($@"Camera Roll\filler{i}.jpg", new DateTime(2020, 1, 1));
        Execute("INSERT INTO Tags (Id, Name, Source, TagType) VALUES (9, 'Roll, AZ', 1, 3)");
        Execute("INSERT INTO MediaTags (MediaId, TagId) VALUES (@roll, 9)", new { roll });
        Assert.Equal([roll], Find("photos in roll"));
    }

    [Fact]
    public void The_UK_and_the_US_by_their_short_names()
    {
        var london = Add(@"a.jpg", new DateTime(2019, 3, 1), (51.50, -0.12));
        var spokane = Add(@"b.jpg", new DateTime(2019, 3, 1), (47.66, -117.40));

        Assert.Equal([london], Find("in the uk"));
        Assert.Equal([london], Find("photos in uk"));
        Assert.Equal([spokane], Find("in the us"));
        Assert.Equal([spokane], Find("in the U.S."));
        Assert.Equal([spokane], Find("usa"));
        // OneDrive's name for photos it only knew the state of.
        Execute("INSERT INTO Tags (Id, Name, Source, TagType) VALUES (4, 'WA, United States', 1, 3)");
        Execute("INSERT INTO MediaTags (MediaId, TagId) VALUES (@spokane, 4)", new { spokane });

        foreach (var words in new[] { "uk", "photos of us", "a trip to us", "in wa" }) // two letters alone, "us" and a state's code are words
            Assert.Empty(SearchQuery.Parse(words, Names().Vocabulary).Places);
    }

    [Fact]
    public void Your_places_and_OneDrive_s_place_names_are_places()
    {
        var home = Add(@"a.jpg", new DateTime(2019, 3, 1), (47.66, -117.40));
        var beach = Add(@"b.jpg", new DateTime(2019, 3, 1), (45.89, -123.96));
        Execute("INSERT INTO Places (Id, Name, Latitude, Longitude, RadiusMeters, LonScale) VALUES (1, 'Home', 47.66, -117.40, 100, 0.67)");
        Execute("INSERT INTO MediaPlaces (MediaId, PlaceId) VALUES (@home, 1)", new { home });
        Execute("INSERT INTO Tags (Id, Name, Source, TagType) VALUES (5, 'Cannon Beach, OR', 1, 3)");
        Execute("INSERT INTO MediaTags (MediaId, TagId) VALUES (@beach, 5)", new { beach });

        Assert.Equal([home], Find("at home"));
        Assert.Equal([beach], Find("sunset cannon beach"));
        Assert.Equal([beach], Find("cannon beach, or"));
    }

    [Fact]
    public void Videos_of_someone_are_the_ones_taken_around_photos_of_them_or_saying_their_name()
    {
        Execute("INSERT INTO People (Id, Name) VALUES (1, 'Megan')");
        var photo = Add(@"a.jpg", new DateTime(2019, 3, 1, 12, 0, 0));
        Face(photo, 1);
        var near = Add(@"b.mp4", new DateTime(2019, 3, 1, 12, 8, 0), kind: MediaKind.Video);
        Add(@"c.mp4", new DateTime(2019, 3, 1, 14, 0, 0), kind: MediaKind.Video); // hours later
        var named = Add(@"Megan's recital\d.mp4", new DateTime(2018, 1, 1), kind: MediaKind.Video);

        Assert.Equal([near, named], Find("videos of megan").Order());
        Assert.Equal([photo], Find("megan")); // no videos without asking: nobody is recognised in them
    }
}
