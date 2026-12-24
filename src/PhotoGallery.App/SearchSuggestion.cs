using PhotoGallery.App.Services;
using PhotoGallery.Core.Cloud;
using PhotoGallery.Core.Search;

namespace PhotoGallery.App;

/// <summary>A line in the search box's list: a recent search, or a person, place or tag whose name matches.</summary>
public sealed record SearchSuggestion(string Query, string Kind, string Glyph)
{
    public override string ToString() => Query;

    private const int Max = 10;

    /// <summary>
    /// Recent searches first (all of them while nothing is typed), then people, places and tags whose names contain
    /// the text, the ones starting with it first. Past the first word, also the people and places the last words
    /// start ("megan in ger" › "megan in Germany").
    /// </summary>
    public static List<SearchSuggestion> For(string text, AppServices services, bool includeRecent = true)
    {
        text = text.Trim();
        var recent = (includeRecent ? services.Settings.RecentSearches : [])
            .Where(r => text.Length == 0 || r.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .Select(r => new SearchSuggestion(r, "recent", ""));
        if (text.Length == 0) return recent.Take(Max).ToList();

        var names = services.People.GetPeople().Where(p => p.Name is not null).Select(p => new SearchSuggestion(p.Name!, "person", ""))
            .Concat(services.Places.GetAll().Select(p => new SearchSuggestion(p.Name, "your place", "")))
            .Concat(PlacesInUse(services).Select(name => new SearchSuggestion(name, "place", "")))
            .Concat(services.Collections.GetTags().Where(t => t.Count > 0 && t.TagType != TagType.Person)
                .Select(t => new SearchSuggestion(t.Name, t.TagType == TagType.Place ? "place" : "tag", t.TagType == TagType.Place ? "" : "")))
            .Where(s => s.Query.Contains(text, StringComparison.CurrentCultureIgnoreCase))
            .OrderByDescending(s => s.Query.StartsWith(text, StringComparison.CurrentCultureIgnoreCase));
        return recent.Concat(names).Concat(Completions(text, services.Search.Vocabulary))
            .DistinctBy(s => s.Query.ToLowerInvariant()).Take(Max).ToList();
    }

    /// <summary>
    /// "megan in ger" › "megan in Germany", "emily at nine mi" › "emily at Nine Mile Falls, WA": the people and places
    /// searches recognise whose names start with the last words typed (up to three), after the words before them.
    /// </summary>
    private static IEnumerable<SearchSuggestion> Completions(string text, NameVocabulary? vocabulary)
    {
        if (vocabulary is null) return [];
        var words = SearchQuery.Tokenize(text);
        for (var n = Math.Min(3, words.Count - 1); n >= 1; n--)
        {
            var last = words.Skip(words.Count - n).ToList();
            if (last.Any(w => w.Quoted) || last[^1].End < text.Length) continue; // typed past it ("megan in germany ")
            var typed = string.Join(' ', last.Select(w => w.Folded));
            if (typed.Length < 2) continue;
            var before = text[..last[0].Start];
            var found = vocabulary.All
                .Where(e => e.Words.StartsWith(typed, StringComparison.Ordinal) && e.Words != typed && e.Match != NameMatch.Qualifier)
                .Select(e => e.Name)
                .DistinctBy(n => n.Name, StringComparer.CurrentCultureIgnoreCase)
                .OrderBy(n => n.Kind) // people first
                .ThenBy(n => n.Name.Length)
                .Take(Max)
                .Select(n => n.Kind == NameKind.Person
                    ? new SearchSuggestion(before + n.Name, "person", "")
                    : new SearchSuggestion(before + n.Name, "place", ""))
                .ToList();
            if (found.Count > 0) return found;
        }
        return [];
    }

    private static (DateTime At, List<string> Names)? _placesInUse;

    /// <summary>OpenStreetMap places photos were taken at (re-read at most once a minute; the list can be long).</summary>
    private static List<string> PlacesInUse(AppServices services)
    {
        if (_placesInUse is { } cached && DateTime.UtcNow - cached.At < TimeSpan.FromMinutes(1)) return cached.Names;
        var names = services.Pois.GetNamesInUse();
        _placesInUse = (DateTime.UtcNow, names);
        return names;
    }

    /// <summary>Remembers a search (most recent first, no repeats).</summary>
    public static void Remember(string text, AppServices services)
    {
        var list = services.Settings.RecentSearches;
        list.RemoveAll(r => string.Equals(r, text, StringComparison.CurrentCultureIgnoreCase));
        list.Insert(0, text);
        if (list.Count > 12) list.RemoveRange(12, list.Count - 12);
        services.SaveSettings();
    }
}
