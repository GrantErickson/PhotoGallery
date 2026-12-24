using System.Globalization;
using System.Text;
using PhotoGallery.Core.Places;

namespace PhotoGallery.Core.Search;

public enum NameKind
{
    Person,
    Place,
}

/// <summary>A name searches recognise: who or where it is (<see cref="Key"/>, see <see cref="LibraryNames"/>), and how it's shown.</summary>
public sealed record KnownName(string Name, NameKind Kind, string Key);

/// <summary>Where in a search a name is taken as one.</summary>
public enum NameMatch
{
    /// <summary>Anywhere: a full name, a country or state, a name of more than one word.</summary>
    Anywhere,
    /// <summary>Not straight after "the", "a" or "an": someone with a one-word name ("the mark" isn't Mark).</summary>
    NotAfterArticle,
    /// <summary>
    /// Only after "in", "at", "near", "around", "from" or "to", or another place and "and" or "or": a one-word town,
    /// spot or place of yours, as many are ordinary words too. "at Costco", "in Paris or Rome", but not "sunset in
    /// Cannon Beach" (Sunset, BC), "the seaside" (Seaside, Oregon) or "dinosaur bones" (Dinosaur, Colorado).
    /// </summary>
    AfterPreposition,
    /// <summary>
    /// A first name standing for someone with a longer one (not after an article either). Someone whose whole name it
    /// is comes first: "Anne" is Anne, not Anne Smith; with no one of that name it's everyone of that first name.
    /// </summary>
    FirstName,
    /// <summary>Only straight after a place, to narrow it down: "Spokane, WA", "Paris TX".</summary>
    Qualifier,
}

/// <summary>The people and places a search can name, by the words that name them (case and accents don't matter).</summary>
public sealed class NameVocabulary
{
    internal readonly record struct Entry(KnownName Name, NameMatch Match);

    private readonly Dictionary<string, List<Entry>> _entries = new(StringComparer.Ordinal);

    /// <summary>The most words a name has.</summary>
    internal int LongestName { get; private set; }

    public int Count => _entries.Count;

    /// <summary>
    /// Adds a way of writing a name: <paramref name="words"/>, else its own <see cref="KnownName.Name"/>. Words that
    /// are mostly something else ("in", "me", "and") are never names, and a place's one word needs three letters (two
    /// for a <see cref="NameMatch.Qualifier"/>, like WA, or after a preposition, like "in UK").
    /// </summary>
    public void Add(KnownName name, NameMatch match = NameMatch.Anywhere, string? words = null)
    {
        var tokens = SearchQuery.Tokenize(words ?? name.Name).Where(t => !t.Quoted).Select(t => t.Folded).ToList();
        if (tokens.Count == 0) return;
        if (tokens.Count == 1)
        {
            var only = tokens[0];
            var shortest = name.Kind == NameKind.Person || match is NameMatch.Qualifier or NameMatch.AfterPreposition ? 2 : 3;
            if (only.Length < shortest || SearchQuery.CommonWords.Contains(only) || only.All(char.IsDigit)) return;
        }
        var key = string.Join(' ', tokens);
        if (!_entries.TryGetValue(key, out var list)) _entries[key] = list = [];
        if (!list.Any(e => e.Name == name && e.Match == match)) list.Add(new Entry(name, match));
        LongestName = Math.Max(LongestName, tokens.Count);
    }

    internal IReadOnlyList<Entry> Find(string key) => _entries.TryGetValue(key, out var list) ? list : [];

    /// <summary>Whether these words name a person or place (of this kind) already.</summary>
    public bool Has(string words, NameKind kind) =>
        _entries.TryGetValue(string.Join(' ', SearchQuery.Tokenize(words).Select(t => t.Folded)), out var list) && list.Any(e => e.Name.Kind == kind);

    /// <summary>Every name's words, and what they stand for (to see what a library's searches will recognise).</summary>
    public IEnumerable<(string Words, KnownName Name, NameMatch Match)> All =>
        _entries.SelectMany(e => e.Value.Select(v => (e.Key, v.Name, v.Match)));
}

/// <summary>People or places a search names together: a photo matches if it has any of them.</summary>
/// <param name="Text">How it's shown: "Megan", "Germany", "Sarah Smith or Sarah Jones".</param>
/// <param name="Words">The words that named them, folded ("cannon beach"; two for "Spain or Portugal"), to find them in folder names too.</param>
public sealed record NameGroup(string Text, IReadOnlyList<string> Words, IReadOnlyList<KnownName> Names);

/// <summary>When photos were taken: from <see cref="From"/> up to (not including) <see cref="To"/>; either may be open.</summary>
/// <param name="Text">How it's shown: "in 2019", "in June 2019", "from 2015 to 2018", "since 2019".</param>
public sealed record DateSpan(DateTime? From, DateTime? To, string Text);

/// <summary>
/// A search, understood: who's in the photo, where and when it was taken, and what else it has (<see cref="Rest"/>,
/// matched by words and by what the picture looks like). "megan and emily in germany in 2019 wearing coats" is Megan
/// and Emily, in Germany, in 2019, and "wearing coats". Every person and place has to match; a date, any of them.
/// Anything in quotes is left as words.
/// </summary>
public sealed record SearchQuery(IReadOnlyList<NameGroup> People, IReadOnlyList<NameGroup> Places, IReadOnlyList<DateSpan> Dates,
    bool VideosOnly, string Rest)
{
    /// <summary>Words that are mostly something else, never a name on their own.</summary>
    internal static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "the", "or", "of", "in", "on", "at", "to", "by", "as", "is", "it", "be", "am", "are", "was",
        "me", "my", "us", "we", "our", "you", "your", "he", "she", "his", "her", "him", "they", "them", "their", "i",
        "if", "so", "no", "not", "up", "do", "go", "oh", "ok", "hi", "de", "la", "le", "el", "for", "from", "with",
        "near", "around", "into", "this", "that", "these", "those", "some", "all", "any", "one", "two", "new", "old",
        "photo", "photos", "picture", "pictures", "pic", "pics", "image", "images", "video", "videos", "shot", "shots",
    };

    private static readonly HashSet<string> Articles = new(StringComparer.Ordinal) { "the", "a", "an" };

    /// <summary>What a one-word place comes after (<see cref="NameMatch.AfterPreposition"/>).</summary>
    private static readonly HashSet<string> Prepositions = new(StringComparer.Ordinal) { "in", "at", "near", "around", "from", "to" };

    /// <summary>Words that tie a name to a place ("in Germany", "at the lake house") or a person ("photos of Megan", "with Emily").</summary>
    private static readonly HashSet<string> PlaceLead = new(StringComparer.Ordinal) { "in", "at", "near", "around", "from", "to", "of", "the", "a", "an" };
    private static readonly HashSet<string> PersonLead = new(StringComparer.Ordinal) { "of", "with", "and", "&", "plus" };

    /// <summary>Between two names: "Megan and Emily", "Spain or Portugal", "Megan in Germany".</summary>
    private static readonly HashSet<string> Joiners = new(StringComparer.Ordinal)
        { "and", "&", "or", "with", "plus", "in", "at", "near", "around", "from", "to", "of", "the", "a", "an" };

    /// <summary>Words that say nothing about the picture once the names are taken out ("photos of", "and me").</summary>
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "photo", "photos", "picture", "pictures", "pic", "pics", "image", "images", "shot", "shots", "video", "videos",
        "of", "with", "and", "&", "or", "plus", "in", "at", "on", "near", "around", "from", "to", "the", "a", "an",
        "me", "us", "my", "our", "all", "some", "show", "find",
    };

    private static readonly Dictionary<string, int> Months = new(StringComparer.Ordinal)
    {
        ["january"] = 1, ["jan"] = 1, ["february"] = 2, ["feb"] = 2, ["march"] = 3, ["mar"] = 3, ["april"] = 4, ["apr"] = 4,
        ["may"] = 5, ["june"] = 6, ["jun"] = 6, ["july"] = 7, ["jul"] = 7, ["august"] = 8, ["aug"] = 8, ["september"] = 9,
        ["sep"] = 9, ["sept"] = 9, ["october"] = 10, ["oct"] = 10, ["november"] = 11, ["nov"] = 11, ["december"] = 12, ["dec"] = 12,
    };

    private static readonly HashSet<string> DateLead = new(StringComparer.Ordinal) { "in", "from", "during", "of", "between", "since", "before", "after" };
    private static readonly HashSet<string> RangeWords = new(StringComparer.Ordinal) { "to", "through", "thru", "until", "till" };

    /// <summary>Whether it names anyone, anywhere or any time, or asks for videos: otherwise it's only words.</summary>
    public bool Narrows => People.Count > 0 || Places.Count > 0 || Dates.Count > 0 || VideosOnly;

    /// <summary>"Megan", "Megan and Emily", "Megan, Emily and Mark", "Sarah Smith or Sarah Jones"; empty without people.</summary>
    public string PeopleText => People.Count <= 1
        ? string.Join("", People.Select(g => g.Text))
        : string.Join(", ", People.SkipLast(1).Select(g => g.Text)) + " and " + People[^1].Text;

    /// <summary>"in Germany", "in Paris, France", "in Spain or Portugal"; empty without places.</summary>
    public string PlacesText => Places.Count == 0 ? "" : "in " + string.Join(", ", Places.Select(g => g.Text));

    /// <summary>"in 2019", "from 2015 to 2018", "in 2015 or in 2018"; empty without dates.</summary>
    public string DatesText => string.Join(" or ", Dates.Select(d => d.Text));

    /// <summary>
    /// What it narrows down to, as a phrase: "Photos of Megan and Emily in Germany in 2019", "Videos in Kenya". Nobody
    /// is recognised in videos, so videos of someone are "Videos taken around photos of Megan" (see <see cref="LibraryNames"/>).
    /// </summary>
    public string Summary => string.Join(' ', new[]
    {
        VideosOnly ? People.Count > 0 ? "Videos taken around photos" : "Videos" : "Photos",
        People.Count > 0 ? "of " + PeopleText : "", PlacesText, DatesText,
    }.Where(s => s.Length > 0));

    /// <summary>Which people, places and dates the words name, and what's left.</summary>
    /// <param name="today">For years: up to next year's count as one.</param>
    public static SearchQuery Parse(string text, NameVocabulary names, DateTime? today = null)
    {
        var tokens = Tokenize(text);
        var used = new bool[tokens.Count];
        var dates = FindDates(text, tokens, used, (today ?? DateTime.Today).Year + 1);

        var spans = new List<(int Start, int Length, NameKind Kind, List<KnownName> Names)>();
        for (var i = 0; i < tokens.Count;)
        {
            // Straight after a place ("Paris, TX"), or after one and "or" ("in Paris or Rome").
            bool PlaceEndsAt(int t) => spans.Count > 0 && spans[^1].Start + spans[^1].Length == t && spans[^1].Kind == NameKind.Place;
            var before = i > 0 && !tokens[i - 1].Quoted ? tokens[i - 1].Folded : null;
            var afterPreposition = before is not null && (Prepositions.Contains(before) || (before is "and" or "or" or "&" && PlaceEndsAt(i - 1)));
            var match = tokens[i].Quoted || used[i] ? null : Match(tokens, used, i, names, PlaceEndsAt(i), afterPreposition);
            if (match is { } m)
            {
                spans.Add((i, m.Length, m.Kind, m.Names));
                i += m.Length;
            }
            else i++;
        }

        // "videos of Emily", "Kenya videos" (but not "video games").
        var videos = false;
        for (var i = 0; i < tokens.Count; i++)
            if (!used[i] && !tokens[i].Quoted &&
                (tokens[i].Folded == "videos" || (tokens[i].Folded == "video" && i + 1 < tokens.Count && tokens[i + 1].Folded == "of")))
                videos = used[i] = true;

        if (spans.Count == 0 && dates.Count == 0 && !videos) return new SearchQuery([], [], [], false, text.Trim());

        var groups = new List<(NameKind Kind, List<KnownName> Names, List<(int Start, int Length)> Spans)>();
        for (var k = 0; k < spans.Count; k++)
        {
            var (start, length, kind, found) = spans[k];
            for (var t = start; t < start + length; t++) used[t] = true;
            // The words leading up to it: "in", "at the", "photos of", "with".
            var lead = kind == NameKind.Place ? PlaceLead : PersonLead;
            var from = k == 0 ? 0 : spans[k - 1].Start + spans[k - 1].Length;
            for (var t = start - 1; t >= from && t >= start - 3 && !tokens[t].Quoted && lead.Contains(tokens[t].Folded); t--) used[t] = true;

            var gap = k == 0 ? null : tokens.Skip(from).Take(start - from).ToList();
            if (gap is not null && gap.All(t => !t.Quoted && Joiners.Contains(t.Folded)))
            {
                for (var t = from; t < start; t++) used[t] = true;
                // "Megan or Emily", "Spain and Portugal": either one (a photo can't be in both). Otherwise both:
                // "Megan and Emily", "Paris, France".
                var previous = groups[^1];
                var either = previous.Kind == kind && gap.Count == 1 &&
                             (gap[0].Folded == "or" || (kind == NameKind.Place && gap[0].Folded is "and" or "&" or "plus"));
                if (either)
                {
                    previous.Names.AddRange(found.Where(n => !previous.Names.Contains(n)));
                    previous.Spans.Add((start, length));
                    continue;
                }
            }
            groups.Add((kind, found, [(start, length)]));
        }

        var rest = tokens.Where((t, i) => !used[i]).ToList();
        while (rest.Count > 0 && !rest[0].Quoted && Filler.Contains(rest[0].Folded)) rest.RemoveAt(0);
        while (rest.Count > 0 && !rest[^1].Quoted && Filler.Contains(rest[^1].Folded)) rest.RemoveAt(rest.Count - 1);

        NameGroup Group((NameKind Kind, List<KnownName> Names, List<(int Start, int Length)> Spans) g) => new(
            Show(g.Kind, g.Names, g.Spans.Select(s => Words(tokens, s.Start, s.Length)).ToList()),
            g.Spans.Select(s => Words(tokens, s.Start, s.Length)).Distinct().ToList(),
            g.Names);
        return new SearchQuery(
            groups.Where(g => g.Kind == NameKind.Person).Select(Group).ToList(),
            groups.Where(g => g.Kind == NameKind.Place).Select(Group).ToList(),
            dates,
            videos,
            string.Join(' ', rest.Select(t => text[t.Start..t.End])));
    }

    /// <summary>
    /// Years ("2019", "in 2019"), a month of one ("June 2019"), years from one to another ("2015-2018", "2015 to 2018",
    /// "between 2015 and 2018"), and since, before or after one. Marks their words used.
    /// </summary>
    private static List<DateSpan> FindDates(string text, List<Token> tokens, bool[] used, int lastYear)
    {
        int? Year(int i) => i >= 0 && i < tokens.Count && !tokens[i].Quoted && tokens[i].Folded.Length == 4 &&
                            int.TryParse(tokens[i].Folded, NumberStyles.None, CultureInfo.InvariantCulture, out var y) && y >= 1900 && y <= lastYear
            ? y
            : null;
        var dates = new List<DateSpan>();
        var previousEnd = -1;
        for (var i = 0; i < tokens.Count; i++)
        {
            if (Year(i) is not { } year) continue;
            var (start, end) = (i, i + 1);
            DateTime from = new(year, 1, 1), to = from.AddYears(1);
            var shown = year.ToString(CultureInfo.InvariantCulture);
            if (i > 0 && !tokens[i - 1].Quoted && Months.TryGetValue(tokens[i - 1].Folded, out var month))
            {
                (from, to, start) = (new DateTime(year, month, 1), new DateTime(year, month, 1).AddMonths(1), i - 1);
                shown = from.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
            }
            var lead = start > 0 && !tokens[start - 1].Quoted && DateLead.Contains(tokens[start - 1].Folded) ? tokens[start - 1].Folded : null;

            // To another year: "2015-2018", "2015 to 2018", "between 2015 and 2018".
            int? until = null;
            if (Year(i + 1) is { } next && text[tokens[i].End..tokens[i + 1].Start].IndexOfAny(['-', '–', '—']) >= 0) (until, end) = (next, i + 2);
            else if (Year(i + 2) is { } after && !tokens[i + 1].Quoted &&
                     (RangeWords.Contains(tokens[i + 1].Folded) || (lead == "between" && tokens[i + 1].Folded == "and"))) (until, end) = (after, i + 3);
            if (until < year) until = null;
            if (until is { } last) to = new DateTime(last + 1, 1, 1);

            var span = lead switch
            {
                "since" => new DateSpan(from, null, $"since {shown}"),
                "after" => new DateSpan(to, null, $"after {shown}"),
                "before" => new DateSpan(null, from, $"before {shown}"),
                _ => new DateSpan(from, to, until is { } u ? $"from {shown} to {u}" : $"in {shown}"),
            };
            if (lead is not null) start--;
            // "2015 or 2018": either.
            if (previousEnd >= 0 && start - previousEnd == 1 && tokens[previousEnd].Folded is "and" or "or" or "&") used[previousEnd] = true;
            for (var t = start; t < end; t++) used[t] = true;
            dates.Add(span);
            previousEnd = end;
            i = end - 1;
        }
        return dates;
    }

    /// <summary>The longest name starting at token <paramref name="i"/>, if there's one there.</summary>
    private static (int Length, NameKind Kind, List<KnownName> Names)? Match(List<Token> tokens, bool[] used, int i, NameVocabulary names,
        bool afterPlace, bool afterPreposition)
    {
        var afterArticle = i > 0 && !tokens[i - 1].Quoted && Articles.Contains(tokens[i - 1].Folded);
        for (var length = Math.Min(names.LongestName, tokens.Count - i); length >= 1; length--)
        {
            if (Enumerable.Range(i, length).Any(t => tokens[t].Quoted || used[t])) continue;
            var key = Words(tokens, i, length);
            var entries = names.Find(key).ToList();
            // "Megan's": Megan.
            if (tokens[i + length - 1].Folded.EndsWith("'s", StringComparison.Ordinal))
                entries.AddRange(names.Find(key[..^2]));
            entries.RemoveAll(e => e.Match switch
            {
                NameMatch.Qualifier => !afterPlace,
                NameMatch.NotAfterArticle or NameMatch.FirstName => afterArticle,
                NameMatch.AfterPreposition => !afterPreposition,
                _ => false,
            });
            if (entries.Count == 0) continue;

            // Someone you named comes before a place of the same name, and a whole name before a first name.
            var people = entries.Where(e => e.Name.Kind == NameKind.Person).ToList();
            if (people.Count > 0)
            {
                var whole = people.Where(e => e.Match != NameMatch.FirstName).ToList();
                return (length, NameKind.Person, (whole.Count > 0 ? whole : people).Select(e => e.Name).Distinct().ToList());
            }
            return (length, NameKind.Place, entries.Select(e => e.Name).Distinct().ToList());
        }
        return null;
    }

    /// <summary>
    /// How a group is shown: its one name ("Spokane, WA"), the people's names ("Sarah Smith or Sarah Jones"), or for
    /// places of the same name ("Paris, France" and "Paris, TX") the name as it's written there ("Paris").
    /// </summary>
    private static string Show(NameKind kind, List<KnownName> names, List<string> typed)
    {
        var distinct = names.Select(n => n.Name).Distinct(StringComparer.CurrentCultureIgnoreCase).ToList();
        if (distinct.Count == 1 || kind == NameKind.Person) return string.Join(" or ", distinct);
        return string.Join(" or ", typed.Select(words =>
        {
            var named = names.Select(n => n.Name.Split(',')[0].Trim()).FirstOrDefault(n => string.Join(' ', Tokenize(n).Select(t => t.Folded)) == words);
            return named ?? CultureInfo.CurrentCulture.TextInfo.ToTitleCase(words);
        }).Distinct());
    }

    private static string Words(List<Token> tokens, int start, int length) => string.Join(' ', tokens.Skip(start).Take(length).Select(t => t.Folded));

    /// <summary>A word of a search (or of a name), where it is in the text, and folded for comparing.</summary>
    public readonly record struct Token(int Start, int End, string Folded, bool Quoted);

    /// <summary>
    /// Words: letters and digits, with an apostrophe inside one ("d'Alene", "Megan's") and dots between letters
    /// ("U.S.A." is "usa"); hyphens and other marks separate them. Text in quotes is marked as quoted.
    /// </summary>
    public static List<Token> Tokenize(string text)
    {
        var tokens = new List<Token>();
        var quoted = false;
        var i = 0;
        while (i < text.Length)
        {
            var c = text[i];
            if (c is '"' or '“' or '”')
            {
                quoted = !quoted;
                i++;
                continue;
            }
            if (!char.IsLetterOrDigit(c) && c != '&')
            {
                i++;
                continue;
            }
            var start = i;
            if (c == '&') i++;
            else
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || char.GetUnicodeCategory(text[i]) == UnicodeCategory.NonSpacingMark ||
                       (text[i] is '\'' or '’' or '.' && i + 1 < text.Length && char.IsLetter(text[i + 1]) && char.IsLetter(text[i - 1]))))
                    i++;
            var word = new StringBuilder(i - start);
            foreach (var ch in PlaceSearch.Fold(text[start..i]))
                if (ch == '’') word.Append('\'');
                else if (ch != '.') word.Append(ch);
            tokens.Add(new Token(start, i, word.ToString(), quoted));
        }
        return tokens;
    }
}
