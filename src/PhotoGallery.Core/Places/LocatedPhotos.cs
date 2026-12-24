namespace PhotoGallery.Core.Places;

/// <summary>
/// Which town, state and country each located photo was taken in, for searches like "in Germany" or "in Oregon":
/// OneDrive's place names only say the town and region ("Munich, Bavaria"), and many photos have none. A photo is in
/// the country and state of its nearest town from GeoNames' list (within <see cref="MaxDistanceMeters"/>), and in that
/// town if it's within <see cref="CityIndex.MaxDistanceMeters"/>. A big town also takes the photos around it, out to
/// its <see cref="Reach"/>: their nearest town is often a suburb, or one of its own neighbourhoods (Paris has twenty).
/// </summary>
public sealed class LocatedPhotos
{
    /// <summary>Further than this from any town and a photo isn't in any country (out at sea, say).</summary>
    public const double MaxDistanceMeters = 55_000;

    private readonly Dictionary<string, List<long>> _byCountry = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Country, string Admin1), List<long>> _byState = [];
    private readonly Dictionary<City, List<long>> _byTown = new(ReferenceEqualityComparer.Instance);

    public static LocatedPhotos Empty { get; } = new();

    /// <summary>How many photos have a place.</summary>
    public int Count { get; private set; }

    /// <summary>Countries (ISO codes, "DE") with photos.</summary>
    public IEnumerable<string> Countries => _byCountry.Keys;

    /// <summary>States, provinces and regions (GeoNames' admin1 codes: "WA" in the US, "02" for British Columbia) with photos.</summary>
    public IEnumerable<(string Country, string Admin1)> States => _byState.Keys;

    /// <summary>Towns with photos in them.</summary>
    public IEnumerable<City> Towns => _byTown.Keys;

    /// <summary>
    /// How far out from its centre a town takes photos, whatever their nearest town: 1.5 km for a village, 7 km for a
    /// town of 200,000, at most 15 km for the biggest cities.
    /// </summary>
    public static double Reach(City town) => Math.Clamp(15 * Math.Sqrt(Math.Max(0, town.Population)), 1_500, 15_000);

    /// <summary>Places each photo (a few seconds for a big library: photos taken close together are placed once).</summary>
    public static LocatedPhotos Build(IEnumerable<(long Id, double Latitude, double Longitude)> photos, CityIndex cities)
    {
        var located = new LocatedPhotos();
        // About 500 m: what's near one photo is near the others in the same spot.
        var spots = new Dictionary<(int, int), (City? Nearest, double Distance, List<City> Covering)>();
        foreach (var (id, latitude, longitude) in photos)
        {
            var key = ((int)Math.Floor(latitude * 200), (int)Math.Floor(longitude * 200));
            if (!spots.TryGetValue(key, out var spot)) spots[key] = spot = Place(latitude, longitude, cities);
            located.Count++;
            if (spot.Nearest is { } nearest)
            {
                Add(located._byCountry, nearest.CountryCode, id);
                Add(located._byState, (nearest.CountryCode, nearest.Admin1), id);
                if (spot.Distance <= CityIndex.MaxDistanceMeters && !spot.Covering.Contains(nearest)) Add(located._byTown, nearest, id);
            }
            foreach (var town in spot.Covering) Add(located._byTown, town, id);
        }
        return located;
    }

    private static (City? Nearest, double Distance, List<City> Covering) Place(double latitude, double longitude, CityIndex cities)
    {
        City? nearest = null;
        var best = MaxDistanceMeters;
        List<City> covering = [];
        var scale = Math.Cos(latitude * Math.PI / 180);
        foreach (var town in cities.Around(latitude, longitude))
        {
            var dLon = Math.Abs(town.Longitude - longitude);
            if (dLon > 180) dLon = 360 - dLon;
            double x = dLon * scale * Geo.MetersPerDegree, y = (town.Latitude - latitude) * Geo.MetersPerDegree;
            var d = Math.Sqrt(x * x + y * y);
            if (d < best) (nearest, best) = (town, d);
            if (d <= Reach(town)) covering.Add(town);
        }
        return (nearest, best, covering);
    }

    private static void Add<TKey>(Dictionary<TKey, List<long>> map, TKey key, long id) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var ids)) map[key] = ids = [];
        ids.Add(id);
    }

    public IReadOnlyList<long> InCountry(string code) => _byCountry.GetValueOrDefault(code) ?? [];

    public IReadOnlyList<long> InState(string country, string admin1) => _byState.GetValueOrDefault((country, admin1)) ?? [];

    public IReadOnlyList<long> InTown(City town) => _byTown.GetValueOrDefault(town) ?? [];
}
