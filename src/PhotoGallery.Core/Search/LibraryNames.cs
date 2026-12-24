using Dapper;
using Microsoft.Data.Sqlite;
using PhotoGallery.Core.Data;
using PhotoGallery.Core.Places;

namespace PhotoGallery.Core.Search;

/// <summary>
/// The names a search can use, from the library: people you or OneDrive named (and their first names), your places,
/// OneDrive's place names ("Spokane, WA": the town and the region), and the towns, states and countries photos were
/// taken in (<see cref="LocatedPhotos"/>). <see cref="Find"/> gives the photos a search's names stand for.
/// OpenStreetMap's spots aren't among them: a spot is where a photo was taken from, and the Eiffel Tower is mostly
/// photographed from somewhere else, so they're left as words (the word search finds the photos taken there).
/// </summary>
public sealed class LibraryNames
{
    /// <summary>Countries and states whose names are ordinary words too: like a one-word town, only "in Turkey".</summary>
    private static readonly HashSet<string> OrdinaryWords = new(StringComparer.Ordinal)
        { "turkey", "chad", "jordan", "georgia", "china", "jersey", "guinea", "chile", "america", "niger", "cuba", "indiana", "victoria" };

    private readonly GalleryDatabase _database;
    private readonly LocatedPhotos _located;
    private readonly List<City> _towns = [];
    private readonly List<(long Id, long? ParentId, string Name)> _folders;

    private LibraryNames(GalleryDatabase database, LocatedPhotos located, List<(long, long?, string)> folders) =>
        (_database, _located, _folders) = (database, located, folders);

    public NameVocabulary Vocabulary { get; } = new();

    /// <summary>Reads the names (a few thousand, in well under a second).</summary>
    public static LibraryNames Build(GalleryDatabase database, LocatedPhotos located)
    {
        using var db = database.Open();
        var names = new LibraryNames(database, located, db.Query<(long, long?, string)>("SELECT Id, ParentId, Name FROM Folders").AsList());
        var v = names.Vocabulary;

        foreach (var (id, name) in db.Query<(long, string)>(
                     "SELECT p.Id, trim(p.Name) FROM People p WHERE p.Name IS NOT NULL AND p.Hidden = 0 AND EXISTS (SELECT 1 FROM MediaFaces f WHERE f.PersonId = p.Id)"))
        {
            var person = new KnownName(name, NameKind.Person, $"person:{id}");
            var words = SearchQuery.Tokenize(name);
            if (words.Count == 1) v.Add(person, NameMatch.NotAfterArticle);
            else if (words.Count > 1)
            {
                v.Add(person);
                v.Add(person, NameMatch.FirstName, name[words[0].Start..words[0].End]);
            }
        }

        foreach (var (id, name) in db.Query<(long, string)>("SELECT Id, Name FROM Places"))
            v.Add(new KnownName(name, NameKind.Place, $"place:{id}"), Place(name));

        // OneDrive's: "Spokane, WA" is found by "Spokane WA", "in Spokane", and (with the others in WA) "WA" after a town.
        var townsNamed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (id, name) in db.Query<(long, string)>(
                     "SELECT t.Id, t.Name FROM Tags t WHERE t.TagType = @place AND EXISTS (SELECT 1 FROM MediaTags mt WHERE mt.TagId = t.Id)",
                     new { place = (int)Cloud.TagType.Place }))
        {
            var tag = new KnownName(name, NameKind.Place, $"tag:{id}");
            v.Add(tag, Place(name));
            var comma = name.IndexOf(',');
            if (comma < 0) continue;
            var (town, region) = (name[..comma].Trim(), name[(comma + 1)..].Trim());
            // "WA, United States" (all OneDrive knew): WA is a state, not a town, so "in WA" isn't just these.
            v.Add(tag, town.Length <= 2 ? NameMatch.Qualifier : Place(town), town);
            townsNamed.Add(PlaceSearch.Fold(town));
            v.Add(tag, region.Length <= 2 ? NameMatch.Qualifier : Place(region), region);
        }

        // GeoNames' towns add the photos OneDrive gave no place name, and a big town's surroundings. Not under names of
        // their own, though: almost every photo with a location has OneDrive's name, and the villages near one are
        // often ordinary words. So under a name OneDrive gives a town, one of more than a word, and their full name
        // ("Spokane WA", "Paris France").
        foreach (var town in located.Towns)
        {
            var known = new KnownName(town.DisplayName, NameKind.Place, $"town:{names._towns.Count}");
            names._towns.Add(town);
            if (SearchQuery.Tokenize(town.Name).Count > 1 || townsNamed.Contains(PlaceSearch.Fold(town.Name))) v.Add(known, Place(town.Name), town.Name);
            v.Add(known, NameMatch.Anywhere, town.DisplayName);
        }

        foreach (var (country, admin1) in located.States)
        {
            if (!Regions.States.TryGetValue((country, admin1), out var state)) continue;
            var known = new KnownName(state.Name, NameKind.Place, $"state:{country}:{admin1}");
            v.Add(known, Region(state.Name));
            v.Add(known, NameMatch.Qualifier, state.Code);
        }

        foreach (var code in located.Countries)
        {
            if (Regions.Country(code) is not { } country) continue;
            var known = new KnownName(country.Name, NameKind.Place, $"country:{code}");
            foreach (var name in country.Names) v.Add(known, Region(name), name);
            v.Add(known, NameMatch.Qualifier, code);
        }
        return names;
    }

    /// <summary>A place with a one-word name only counts after "in", "at"… (<see cref="NameMatch.AfterPreposition"/>).</summary>
    private static NameMatch Place(string name) => SearchQuery.Tokenize(name).Count == 1 ? NameMatch.AfterPreposition : NameMatch.Anywhere;

    /// <summary>A country or state counts anywhere, unless its name is an ordinary word too or as short as one ("UK").</summary>
    private static NameMatch Region(string name) =>
        OrdinaryWords.Contains(PlaceSearch.Fold(name)) || PlaceSearch.Fold(name).Length < 3 ? NameMatch.AfterPreposition : NameMatch.Anywhere;

    /// <summary>
    /// The photos and videos the search narrows down to: with everyone named, taken at every place named (any of a
    /// group's) and in any of the dates, and only videos if it asks for them.
    /// </summary>
    public HashSet<long> Find(SearchQuery query)
    {
        using var db = _database.Open();
        var parts = query.People.Concat(query.Places).Select(g => (Func<HashSet<long>>)(() => PhotosOf(db, g, query.VideosOnly))).ToList();
        if (query.Dates.Count > 0) parts.Add(() => TakenIn(db, query.Dates));
        if (query.VideosOnly) parts.Add(() => db.Query<long>("SELECT Id FROM Media WHERE Kind = @video AND IsHidden = 0", new { video = (int)Media.MediaKind.Video }).ToHashSet());
        HashSet<long>? found = null;
        foreach (var part in parts)
        {
            var ids = part();
            if (found is null) found = ids;
            else found.IntersectWith(ids);
            if (found.Count == 0) break;
        }
        return found ?? [];
    }

    private static HashSet<long> TakenIn(SqliteConnection db, IReadOnlyList<DateSpan> dates)
    {
        var p = new DynamicParameters();
        var any = dates.Select((d, n) =>
        {
            var conditions = new List<string>();
            if (d.From is { } from)
            {
                conditions.Add($"DateTaken >= @from{n}");
                p.Add($"from{n}", MediaRepository.ToUnix(from));
            }
            if (d.To is { } to)
            {
                conditions.Add($"DateTaken < @to{n}");
                p.Add($"to{n}", MediaRepository.ToUnix(to));
            }
            return conditions.Count == 0 ? "1" : "(" + string.Join(" AND ", conditions) + ")";
        });
        return db.Query<long>($"SELECT Id FROM Media WHERE IsHidden = 0 AND ({string.Join(" OR ", any)})", p).ToHashSet();
    }

    /// <param name="videos">
    /// Videos are asked for. Nobody is recognised in a video (OneDrive finds faces in photos only), so a video is of
    /// someone if it was taken within <see cref="VideoNearPhoto"/> of a photo of them, or their name is in its file or
    /// folder name or said in it.
    /// </param>
    private HashSet<long> PhotosOf(SqliteConnection db, NameGroup group, bool videos)
    {
        var ids = new HashSet<long>();
        foreach (var kind in group.Names.GroupBy(n => n.Key[..n.Key.IndexOf(':')]))
        {
            var values = kind.Select(n => n.Key[(n.Key.IndexOf(':') + 1)..]).ToList();
            switch (kind.Key)
            {
                case "person":
                    ids.UnionWith(db.Query<long>("SELECT MediaId FROM MediaFaces WHERE PersonId IN @ids", new { ids = values.Select(long.Parse) }));
                    break;
                case "place":
                    ids.UnionWith(db.Query<long>("SELECT MediaId FROM MediaPlaces WHERE PlaceId IN @ids", new { ids = values.Select(long.Parse) }));
                    break;
                case "tag":
                    ids.UnionWith(db.Query<long>("SELECT MediaId FROM MediaTags WHERE TagId IN @ids", new { ids = values.Select(long.Parse) }));
                    break;
                case "town":
                    foreach (var town in values) ids.UnionWith(_located.InTown(_towns[int.Parse(town)]));
                    break;
                case "state":
                    foreach (var state in values.Select(s => s.Split(':')))
                        ids.UnionWith(_located.InState(state[0], state[1]));
                    break;
                case "country":
                    foreach (var code in values) ids.UnionWith(_located.InCountry(code));
                    break;
            }
        }
        if (group.Names.Count > 0 && group.Names[0].Kind == NameKind.Place) ids.UnionWith(InFoldersNamed(db, group.Words));
        if (videos && group.Names.Count > 0 && group.Names[0].Kind == NameKind.Person)
        {
            ids.UnionWith(VideosAround(db, ids));
            foreach (var name in group.Names.Select(n => n.Name).Distinct())
                ids.UnionWith(db.Query<long>("SELECT rowid FROM MediaFts WHERE MediaFts MATCH @match",
                    new { match = $"{{Name Folder Speech}} : \"{name.Replace("\"", "")}\"" }));
        }
        return ids;
    }

    /// <summary>How close in time a video has to be to a photo of someone to count as a video of them: the same outing.</summary>
    public static readonly TimeSpan VideoNearPhoto = TimeSpan.FromMinutes(10);

    /// <summary>The videos taken within <see cref="VideoNearPhoto"/> of one of these photos.</summary>
    private static List<long> VideosAround(SqliteConnection db, IReadOnlyCollection<long> photos)
    {
        var times = db.Query<long>("SELECT m.DateTaken FROM json_each(@ids) i CROSS JOIN Media m ON m.Id = i.value",
            new { ids = System.Text.Json.JsonSerializer.Serialize(photos) }).ToArray();
        if (times.Length == 0) return [];
        Array.Sort(times);
        var near = (long)VideoNearPhoto.TotalSeconds;
        return db.Query<(long Id, long Taken)>("SELECT Id, DateTaken FROM Media WHERE Kind = @video AND IsHidden = 0",
                new { video = (int)Media.MediaKind.Video })
            .Where(v =>
            {
                var at = Array.BinarySearch(times, v.Taken);
                if (at >= 0) return true;
                at = ~at;
                return (at < times.Length && times[at] - v.Taken <= near) || (at > 0 && v.Taken - times[at - 1] <= near);
            })
            .Select(v => v.Id)
            .ToList();
    }

    /// <summary>
    /// The photos in folders named for the place ("Germany 2015", "Trip to Kenya"), and the folders in them: all many
    /// photos without a location have to say where they were taken. Not a folder with a fifth of the library or more
    /// in it, like Camera Roll for "Roll, Arizona".
    /// </summary>
    private List<long> InFoldersNamed(SqliteConnection db, IReadOnlyList<string> phrases)
    {
        var named = _folders.Where(f =>
        {
            var words = $" {string.Join(' ', SearchQuery.Tokenize(f.Name).Select(t => t.Folded))} ";
            return phrases.Any(p => words.Contains($" {p} ", StringComparison.Ordinal));
        }).Select(f => f.Id).ToList();
        if (named.Count == 0) return [];

        var children = _folders.Where(f => f.ParentId is not null).ToLookup(f => f.ParentId!.Value, f => f.Id);
        var total = db.ExecuteScalar<long>("SELECT count(*) FROM Media WHERE IsHidden = 0");
        var found = new List<long>();
        foreach (var top in named)
        {
            var folders = new List<long> { top };
            for (var i = 0; i < folders.Count; i++) folders.AddRange(children[folders[i]]);
            var ids = db.Query<long>("SELECT m.Id FROM json_each(@folders) f CROSS JOIN Media m ON m.FolderId = f.value WHERE m.IsHidden = 0",
                new { folders = System.Text.Json.JsonSerializer.Serialize(folders) }).AsList();
            if (ids.Count * 5 < total) found.AddRange(ids);
        }
        return found;
    }
}
