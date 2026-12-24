using PhotoGallery.Core;
using PhotoGallery.Core.Places;
using PhotoGallery.Core.Search;

namespace PhotoGallery.App.Services;

/// <summary>What a search found, best first, and how it was understood.</summary>
/// <param name="Pictures">The pictures were compared with the words (CLIP), not just the words matched.</param>
public sealed record SearchResults(List<long> Ids, bool Pictures, SearchQuery Query);

/// <summary>
/// Searching. The people, places and dates a search names (<see cref="SearchQuery"/>) narrow the library down through
/// what it already knows (faces, places, dates), and the rest of the words put those in order by how much the pictures
/// look like them, or match them as words. A search that names nothing is matched as before, by its words and by what
/// the pictures look like (<see cref="EmbeddingService.SearchAsync"/>).
/// </summary>
public sealed class SearchService(AppServices services)
{
    private readonly Lock _gate = new();
    private Task<LibraryNames>? _building;
    private LibraryNames? _names;
    private DateTime _namesAt;
    private (DateTime At, LocatedPhotos Photos)? _located;

    /// <summary>The names searches recognise, once read (for suggesting them as you type); null before.</summary>
    public NameVocabulary? Vocabulary => _names?.Vocabulary;

    /// <summary>Gets the names ready (the town list read, and the photos placed in towns and countries) before the first search.</summary>
    public void Prepare() => _ = NamesAsync();

    public async Task<SearchResults> SearchAsync(string text, bool exact, CancellationToken ct = default)
    {
        LibraryNames? names = null;
        try
        {
            names = await NamesAsync();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            Log.Error("Reading the names for searching failed", ex);
        }
        var query = names is null ? new SearchQuery([], [], [], false, text.Trim()) : SearchQuery.Parse(text, names.Vocabulary);
        if (!query.Narrows)
        {
            if (exact) return new SearchResults(await Task.Run(() => services.Media.SearchWords(text), ct), false, query);
            var (ids, pictures) = await services.Similar.SearchAsync(text, ct);
            return new SearchResults(ids, pictures, query);
        }

        var found = await Task.Run(() => names!.Find(query), ct);
        if (query.Rest.Length == 0) return new SearchResults(await Task.Run(() => services.Media.NewestFirst(found), ct), false, query);
        var words = await Task.Run(() => services.Media.SearchWords(query.Rest).Where(found.Contains).ToList(), ct);
        if (exact) return new SearchResults(words, false, query);
        return await services.Similar.RankAsync(query.Rest, found, words, ct) is { } ranked
            ? new SearchResults(ranked, true, query)
            : new SearchResults(words, false, query);
    }

    /// <summary>
    /// The names, read again a minute after they last were (people get named, places made) while searches go on with the
    /// ones there are; the photos are placed in towns and countries again every ten minutes.
    /// </summary>
    private Task<LibraryNames> NamesAsync()
    {
        lock (_gate)
        {
            var stale = DateTime.UtcNow - _namesAt > TimeSpan.FromMinutes(1);
            if (_building is null || _building.IsFaulted || (_building.IsCompleted && stale))
            {
                _namesAt = DateTime.UtcNow;
                _building = Task.Run(BuildAsync);
            }
            return _names is { } ready ? Task.FromResult(ready) : _building;
        }
    }

    private async Task<LibraryNames> BuildAsync()
    {
        var located = _located is { } known && DateTime.UtcNow - known.At < TimeSpan.FromMinutes(10) ? known.Photos : null;
        if (located is null)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            if (await services.PlaceNames.CitiesAsync() is { } cities)
            {
                located = LocatedPhotos.Build(services.Media.GetLocations(), cities);
                _located = (DateTime.UtcNow, located);
                Log.Info($"Placed {located.Count:N0} photos in {located.Countries.Count()} countries for searching, in {clock.ElapsedMilliseconds:N0} ms");
            }
            else located = LocatedPhotos.Empty; // no town list yet: tried again next time
        }
        var names = LibraryNames.Build(services.Database, located);
        _names = names;
        return names;
    }
}
