using System.Globalization;

namespace PhotoGallery.Core.Places;

/// <summary>
/// Names of states and provinces by GeoNames' admin1 codes (US states and Canadian provinces: elsewhere OneDrive's
/// region names do), and of countries, with the other names people use for them.
/// </summary>
public static class Regions
{
    /// <summary>(country, admin1) → the state's name and its short form ("Washington", "WA").</summary>
    public static IReadOnlyDictionary<(string Country, string Admin1), (string Name, string Code)> States { get; } = Load();

    private static Dictionary<(string, string), (string, string)> Load()
    {
        var states = new Dictionary<(string, string), (string, string)>();
        foreach (var pair in """
            AL Alabama|AK Alaska|AZ Arizona|AR Arkansas|CA California|CO Colorado|CT Connecticut|DE Delaware|FL Florida|
            GA Georgia|HI Hawaii|ID Idaho|IL Illinois|IN Indiana|IA Iowa|KS Kansas|KY Kentucky|LA Louisiana|ME Maine|
            MD Maryland|MA Massachusetts|MI Michigan|MN Minnesota|MS Mississippi|MO Missouri|MT Montana|NE Nebraska|
            NV Nevada|NH New Hampshire|NJ New Jersey|NM New Mexico|NY New York|NC North Carolina|ND North Dakota|OH Ohio|
            OK Oklahoma|OR Oregon|PA Pennsylvania|RI Rhode Island|SC South Carolina|SD South Dakota|TN Tennessee|TX Texas|
            UT Utah|VT Vermont|VA Virginia|WA Washington|WV West Virginia|WI Wisconsin|WY Wyoming|DC District of Columbia
            """.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            states[("US", pair[..2])] = (pair[3..], pair[..2]);
        foreach (var (admin1, code, name) in new[]
                 {
                     ("01", "AB", "Alberta"), ("02", "BC", "British Columbia"), ("03", "MB", "Manitoba"), ("04", "NB", "New Brunswick"),
                     ("05", "NL", "Newfoundland and Labrador"), ("07", "NS", "Nova Scotia"), ("08", "ON", "Ontario"),
                     ("09", "PE", "Prince Edward Island"), ("10", "QC", "Quebec"), ("11", "SK", "Saskatchewan"), ("12", "YT", "Yukon"),
                     ("13", "NT", "Northwest Territories"), ("14", "NU", "Nunavut"),
                 })
            states[("CA", admin1)] = (name, code);
        return states;
    }

    private static readonly Dictionary<string, string[]> OtherNames = new(StringComparer.Ordinal)
    {
        // "The US": "us" alone is a word, never a name.
        ["US"] = ["USA", "U.S.A.", "The US", "America", "United States of America"],
        ["GB"] = ["UK", "The UK", "Britain", "Great Britain", "England", "Scotland", "Wales", "Northern Ireland"],
        ["NL"] = ["Holland", "The Netherlands"],
        ["CZ"] = ["Czech Republic", "Czechia"],
        ["KR"] = ["Korea", "South Korea"],
        ["TR"] = ["Turkey", "Türkiye"],
        ["AE"] = ["UAE", "Emirates"],
        ["CI"] = ["Ivory Coast"],
        ["VA"] = ["Vatican", "Vatican City"],
    };

    /// <summary>A country's English name, its own, and others it goes by ("Germany", "Deutschland"; "USA", "America").</summary>
    public static (string Name, IReadOnlyList<string> Names)? Country(string code)
    {
        try
        {
            var region = new RegionInfo(code);
            var names = new List<string> { region.EnglishName, region.NativeName };
            names.AddRange(OtherNames.GetValueOrDefault(code) ?? []);
            return (region.EnglishName, names.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
        }
        catch (ArgumentException)
        {
            return null; // not one Windows knows (GeoNames has a few more)
        }
    }
}
