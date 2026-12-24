using PhotoGallery.Core.Places;
using PhotoGallery.Core.Search;

namespace PhotoGallery.Core.Tests;

public class SearchQueryTests
{
    private static readonly DateTime Today = new(2026, 12, 24);

    /// <summary>People and places as <see cref="LibraryNames"/> adds them (all made up).</summary>
    private static NameVocabulary Names()
    {
        var v = new NameVocabulary();
        void Person(long id, string name)
        {
            var person = new KnownName(name, NameKind.Person, $"person:{id}");
            if (!name.Contains(' ')) v.Add(person, NameMatch.NotAfterArticle);
            else
            {
                v.Add(person);
                v.Add(person, NameMatch.FirstName, name.Split(' ')[0]);
            }
        }
        Person(1, "Megan");
        Person(2, "Emily");
        Person(3, "Mark");
        Person(4, "Sarah Jones");
        Person(5, "Sarah Smith");
        Person(6, "Anne");
        Person(7, "Anne Lee");
        Person(8, "Georgia Brown");

        var germany = new KnownName("Germany", NameKind.Place, "country:DE");
        v.Add(germany);
        v.Add(germany, NameMatch.Anywhere, "Deutschland");
        v.Add(new KnownName("France", NameKind.Place, "country:FR"));
        v.Add(new KnownName("Netherlands", NameKind.Place, "country:NL"), NameMatch.Anywhere, "The Netherlands");
        v.Add(new KnownName("Turkey", NameKind.Place, "country:TR"), NameMatch.AfterPreposition);
        var oregon = new KnownName("Oregon", NameKind.Place, "state:US:OR");
        v.Add(oregon);
        v.Add(oregon, NameMatch.Qualifier, "OR"); // "or" is never a name
        var texas = new KnownName("Texas", NameKind.Place, "state:US:TX");
        v.Add(texas);
        v.Add(texas, NameMatch.Qualifier, "TX");
        foreach (var (key, name) in new[] { ("tag:1", "Seaside, OR"), ("tag:2", "Paris, Ile-de-France"), ("tag:3", "Rome, Latium"), ("tag:4", "Cannon Beach, OR") })
        {
            var tag = new KnownName(name, NameKind.Place, key);
            var town = name.Split(',')[0];
            v.Add(tag, town.Contains(' ') ? NameMatch.Anywhere : NameMatch.AfterPreposition, town);
            v.Add(tag);
        }
        v.Add(new KnownName("Paris, TX", NameKind.Place, "town:7"), NameMatch.AfterPreposition, "Paris");
        v.Add(new KnownName("Home", NameKind.Place, "place:1"), NameMatch.AfterPreposition);
        return v;
    }

    private static SearchQuery Parse(string text) => SearchQuery.Parse(text, Names(), Today);

    private static string[] Shown(IEnumerable<NameGroup> groups) => groups.Select(g => g.Text).ToArray();

    [Fact]
    public void People_and_places_are_taken_out_and_the_rest_is_what_to_look_for()
    {
        var query = Parse("megan in germany wearing a coat");

        Assert.Equal(["Megan"], Shown(query.People));
        Assert.Equal(["Germany"], Shown(query.Places));
        Assert.Equal("wearing a coat", query.Rest);
        Assert.True(query.Narrows);
        Assert.Equal("Photos of Megan in Germany", query.Summary);
    }

    [Theory]
    [InlineData("megan wearing a coat in germany")]
    [InlineData("Megan, Deutschland, wearing a coat")]
    [InlineData("photos of MEGAN in Germany wearing a coat")]
    public void Names_can_come_anywhere(string text)
    {
        var query = Parse(text);
        Assert.Equal(["Megan"], Shown(query.People));
        Assert.Equal(["Germany"], Shown(query.Places));
        Assert.Equal("wearing a coat", query.Rest);
    }

    [Fact]
    public void Everyone_named_has_to_be_there_unless_it_says_or()
    {
        var both = Parse("megan and emily at the beach");
        Assert.Equal(["Megan", "Emily"], Shown(both.People));
        Assert.Equal("beach", both.Rest);
        Assert.Equal("Photos of Megan and Emily", both.Summary);

        var either = Parse("megan or emily");
        Assert.Equal(["Megan or Emily"], Shown(either.People));
        Assert.Equal("", either.Rest);
    }

    [Fact]
    public void A_first_name_is_everyone_of_that_name_unless_someone_has_just_that_name()
    {
        Assert.Equal(["Sarah Jones or Sarah Smith"], Shown(Parse("sarah").People));
        Assert.Equal(["Sarah Smith"], Shown(Parse("sarah smith").People));
        Assert.Equal(["Anne"], Shown(Parse("anne").People));
    }

    [Fact]
    public void A_person_comes_before_a_place_of_the_same_name()
    {
        var v = Names();
        v.Add(new KnownName("Georgia", NameKind.Place, "state:US:GA"));
        Assert.Equal(["Georgia Brown"], Shown(SearchQuery.Parse("georgia", v, Today).People));
    }

    [Fact]
    public void Someone_s_is_them()
    {
        var query = Parse("Megan’s birthday");
        Assert.Equal(["Megan"], Shown(query.People));
        Assert.Equal("birthday", query.Rest);
    }

    [Theory]
    [InlineData("the mark on the wall")]
    [InlineData("\"mark\" on the wall")]
    public void A_name_after_the_or_in_quotes_is_just_a_word(string text)
    {
        var query = Parse(text);
        Assert.False(query.Narrows);
        Assert.Equal(text, query.Rest);
    }

    [Fact]
    public void Words_in_quotes_stay_words_beside_names()
    {
        var query = Parse("megan \"germany\" shirt");
        Assert.Equal(["Megan"], Shown(query.People));
        Assert.Empty(query.Places);
        Assert.Equal("germany shirt", query.Rest);
    }

    [Theory]
    [InlineData("seaside", false)]
    [InlineData("megan at the seaside", false)]
    [InlineData("sunset seaside", false)]
    [InlineData("megan in seaside", true)]
    [InlineData("emily at home", true)]
    [InlineData("home videos", false)]
    public void A_one_word_place_needs_in_or_at(string text, bool place)
    {
        Assert.Equal(place, Parse(text).Places.Count > 0);
    }

    [Fact]
    public void A_place_of_more_words_needs_nothing_before_it()
    {
        var query = Parse("sunset cannon beach");
        Assert.Equal(["Cannon Beach, OR"], Shown(query.Places));
        Assert.Equal("sunset", query.Rest);
    }

    [Fact]
    public void Places_named_together_are_either_but_one_after_another_both()
    {
        var either = Parse("megan in paris or rome");
        Assert.Single(either.Places);
        Assert.Equal(["tag:2", "town:7", "tag:3"], either.Places[0].Names.Select(n => n.Key));
        Assert.Equal(["paris", "rome"], either.Places[0].Words);
        Assert.Equal("in Paris or Rome", either.PlacesText);

        Assert.Single(Parse("in paris and rome").Places);

        var both = Parse("megan in paris, texas");
        Assert.Equal(["Paris", "Texas"], Shown(both.Places));
    }

    [Fact]
    public void A_state_s_short_name_counts_only_after_a_place()
    {
        var query = Parse("in paris TX");
        Assert.Equal(2, query.Places.Count);
        Assert.Equal("state:US:TX", query.Places[1].Names.Single().Key);

        // "or" between places is "or", not Oregon.
        var either = Parse("in seaside or paris");
        Assert.Single(either.Places);
        Assert.DoesNotContain(either.Places[0].Names, n => n.Key == "state:US:OR");
    }

    [Theory]
    [InlineData("turkey dinner", false)]
    [InlineData("christmas in turkey", true)]
    [InlineData("tulips in the netherlands", true)]
    public void A_country_that_is_an_ordinary_word_needs_in(string text, bool place)
    {
        Assert.Equal(place, Parse(text).Places.Count > 0);
    }

    [Fact]
    public void Years_months_and_spans_of_years_are_when()
    {
        var year = Parse("megan in 2019").Dates.Single();
        Assert.Equal((new DateTime(2019, 1, 1), new DateTime(2020, 1, 1), "in 2019"), (year.From, year.To, year.Text));

        var month = Parse("emily june 2019 beach");
        Assert.Equal((new DateTime(2019, 6, 1), new DateTime(2019, 7, 1)), (month.Dates.Single().From, month.Dates.Single().To));
        Assert.Equal("beach", month.Rest);
        Assert.Equal("Photos of Emily in June 2019", month.Summary);

        foreach (var span in new[] { "2015-2018", "2015 to 2018", "between 2015 and 2018", "from 2015 through 2018" })
        {
            var d = Parse(span).Dates.Single();
            Assert.Equal((new DateTime(2015, 1, 1), new DateTime(2019, 1, 1), "from 2015 to 2018"), (d.From, d.To, d.Text));
        }

        Assert.Equal((new DateTime(2023, 1, 1), (DateTime?)null), (Parse("since 2023").Dates[0].From, Parse("since 2023").Dates[0].To));
        Assert.Equal(((DateTime?)null, new DateTime(2010, 1, 1)), (Parse("before 2010").Dates[0].From, Parse("before 2010").Dates[0].To));
        Assert.Equal((new DateTime(2020, 1, 1), (DateTime?)null), (Parse("after 2019").Dates[0].From, Parse("after 2019").Dates[0].To));

        var two = Parse("2015 or 2018 at the beach");
        Assert.Equal(["in 2015", "in 2018"], two.Dates.Select(d => d.Text));
        Assert.Equal("beach", two.Rest);
    }

    [Theory]
    [InlineData("route 1000")]
    [InlineData("2099 space odyssey")] // later than next year
    [InlineData("\"2019\"")]
    public void Other_numbers_are_words(string text) => Assert.Empty(Parse(text).Dates);

    [Fact]
    public void Videos_of_someone_are_videos_but_a_video_game_isnt()
    {
        var videos = Parse("videos of emily in germany");
        Assert.True(videos.VideosOnly);
        Assert.Equal(["Emily"], Shown(videos.People));
        Assert.Equal("", videos.Rest);
        Assert.Equal("Videos taken around photos of Emily in Germany", videos.Summary);
        Assert.Equal("Videos in Germany", Parse("germany videos").Summary);

        var game = Parse("video games");
        Assert.False(game.Narrows);
        Assert.Equal("video games", game.Rest);
    }

    [Theory]
    [InlineData("photos of megan and me")]
    [InlineData("pictures with megan")]
    public void Words_that_say_nothing_about_the_picture_are_left_out(string text) => Assert.Equal("", Parse(text).Rest);

    [Fact]
    public void Words_that_name_nothing_are_searched_as_they_are()
    {
        var query = Parse("Christmas morning, presents!");
        Assert.False(query.Narrows);
        Assert.Equal("Christmas morning, presents!", query.Rest);
    }

    [Fact]
    public void Common_words_and_numbers_never_become_names()
    {
        var v = new NameVocabulary();
        v.Add(new KnownName("In", NameKind.Place, "tag:1"));
        v.Add(new KnownName("OR", NameKind.Place, "state:US:OR"), NameMatch.Qualifier);
        v.Add(new KnownName("Me", NameKind.Person, "person:1"));
        v.Add(new KnownName("Ab", NameKind.Place, "tag:2")); // a place needs three letters
        v.Add(new KnownName("12345", NameKind.Place, "tag:3"));
        Assert.Equal(0, v.Count);
    }

    [Fact]
    public void Words_are_folded_and_split_like_names()
    {
        Assert.Equal(["coeur", "d'alene", "zurich", "usa", "st", "louis"],
            SearchQuery.Tokenize("Coeur d’Alene, Zürich U.S.A. St. Louis").Select(t => t.Folded));
        Assert.Equal(["ile", "de", "france"], SearchQuery.Tokenize("Île-de-France").Select(t => t.Folded));
    }
}
