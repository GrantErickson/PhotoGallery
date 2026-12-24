namespace PhotoGallery.Core.Search;

/// <summary>
/// Puts the photos a search's names found in order by how much they look like the rest of its words, and keeps the
/// part that looks most like them. How alike CLIP finds a picture and words depends on the words ("wearing a coat"
/// matches at 0.15 where "elephant" doesn't at 0.18), so no one score says what matches: tried on a library, photos
/// within <see cref="Margin"/> of the best one were about half coats at the edge, and mostly coats above it.
/// </summary>
public static class SearchRanking
{
    /// <summary>How far below the best match a photo can be and still be shown.</summary>
    public const double Margin = 0.07;

    /// <summary>Shown however far below the best they are, so there's always something to look at.</summary>
    public const int AtLeast = 12;

    /// <summary>Added for having the words themselves (in a name, folder, tag, text or speech), like the plain search does.</summary>
    public const double WordBonus = 0.1;

    /// <summary>
    /// Of <paramref name="among"/>, the photos that look most like the words, best first, and those that have the words
    /// themselves (<paramref name="withWords"/>, best word match first) wherever they look.
    /// </summary>
    /// <param name="similarity">How alike a photo and the words look; null if the photo hasn't been compared yet.</param>
    public static List<long> Rank(IEnumerable<long> among, Func<long, double?> similarity, IReadOnlyList<long> withWords)
    {
        var scored = among
            .Select(id => (Id: id, Similarity: similarity(id)))
            .Where(s => s.Similarity is not null)
            .Select(s => (s.Id, Similarity: s.Similarity!.Value))
            .OrderByDescending(s => s.Similarity)
            .ToList();
        var scores = new Dictionary<long, double>();
        var lowest = 0.0;
        if (scored.Count > 0)
        {
            var cut = scored[0].Similarity - Margin;
            for (var i = 0; i < scored.Count && (i < AtLeast || scored[i].Similarity >= cut); i++)
                (scores[scored[i].Id], lowest) = (scored[i].Similarity, scored[i].Similarity);
        }
        for (var rank = 0; rank < withWords.Count; rank++)
        {
            var id = withWords[rank];
            // Not compared yet: with the least alike shown, in word order.
            scores[id] = (similarity(id) ?? lowest - rank * 1e-7) + WordBonus;
        }
        return scores.OrderByDescending(s => s.Value).Select(s => s.Key).ToList();
    }
}
