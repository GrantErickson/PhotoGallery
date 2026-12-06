namespace PhotoGallery.Core.Similarity;

/// <summary>
/// Moments: series of similar photos taken one after another (a burst, a group posed again and again, a view taken a few
/// times), so a gallery can show only the best of each and still show several from an event when they're of different
/// things. Two photos belong together when they were taken within <see cref="WindowSeconds"/> of each other and their
/// CLIP embeddings are at least <see cref="MinSimilarity"/> alike: the same shot taken again, not just the same party.
/// A series grows a photo at a time, but each photo must still be <see cref="AnchorSimilarity"/> like its first one,
/// and it never spans more than <see cref="MaxSpanSeconds"/>: a portrait session that moves from pose to pose, or a
/// soccer game on the same field, stays several moments.
/// Tuned on contact sheets of a real library (220,000 photos): a third of the timeline's photos are another shot of a
/// moment, in 34,000 moments, most of two or three; the whole library takes about two seconds.
/// </summary>
public static class Moments
{
    /// <summary>Bumped when the way of finding them changes: every photo is grouped again.</summary>
    public const int Version = 1;

    public const int WindowSeconds = 120;
    public const double MinSimilarity = 0.92;
    /// <summary>How alike every photo of a moment must be to its first one (a looser bound than between neighbours).</summary>
    public const double AnchorSimilarity = 0.88;
    public const int MaxSpanSeconds = 300;

    /// <summary>At most this many photos before each one are compared with it (a long burst).</summary>
    private const int MaxCompared = 150;

    /// <param name="photos">The photos to group, sorted by when they were taken (in seconds).</param>
    /// <param name="index">Their embeddings; photos without one are left on their own.</param>
    /// <returns>Each photo in a moment of two or more, and its moment: the id of the moment's first photo.</returns>
    public static Dictionary<long, long> Find(IReadOnlyList<(long Id, long Taken)> photos, SimilarityIndex index,
        int windowSeconds = WindowSeconds, double minSimilarity = MinSimilarity, int maxSpanSeconds = MaxSpanSeconds,
        double anchorSimilarity = AnchorSimilarity)
    {
        var count = photos.Count;
        // Union-find over positions; a moment's root is its earliest photo, so its first time is the root's.
        var parent = new int[count];
        for (var i = 0; i < count; i++) parent[i] = i;
        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }

        var threshold = (int)Math.Ceiling(minSimilarity * 127 * 127);
        var anchor = (int)Math.Ceiling(anchorSimilarity * 127 * 127);
        for (var i = 1; i < count; i++)
        {
            var taken = photos[i].Taken;
            var vector = index.VectorOf(photos[i].Id);
            if (vector.IsEmpty) continue;
            for (var j = i - 1; j >= 0 && i - j <= MaxCompared && taken - photos[j].Taken <= windowSeconds; j--)
            {
                int a = Root(i), b = Root(j);
                if (a == b) continue;
                // Joining would make a moment longer than allowed (the earlier root starts it; this photo ends it).
                if (taken - photos[Math.Min(a, b)].Taken > maxSpanSeconds) continue;
                var other = index.VectorOf(photos[j].Id);
                if (other.IsEmpty || Embedding.Dot(vector, other) < threshold) continue;
                // Still like the moment's first photo, and the two moments' first photos like each other: a series that
                // drifts a little each time (a close-up, then the ceremony behind it) isn't chained into one.
                if (!Alike(vector, photos[b].Id) || a != i && !Alike(index.VectorOf(photos[a].Id), photos[b].Id)) continue;
                parent[Math.Max(a, b)] = Math.Min(a, b);
            }
        }

        bool Alike(ReadOnlySpan<sbyte> vector, long id)
        {
            var first = index.VectorOf(id);
            return !first.IsEmpty && Embedding.Dot(vector, first) >= anchor;
        }

        var sizes = new int[count];
        for (var i = 0; i < count; i++) sizes[Root(i)]++;
        var moments = new Dictionary<long, long>();
        for (var i = 0; i < count; i++)
            if (sizes[Root(i)] > 1) moments[photos[i].Id] = photos[Root(i)].Id;
        return moments;
    }
}
