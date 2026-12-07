namespace PhotoGallery.Core.Data;

/// <summary>
/// Where to show a list that's loaded again with other filters, so turning filters on and off keeps you at the same
/// photos: at the photo you were at, or failing that where it would have been.
/// </summary>
public static class KeepInView
{
    /// <summary>How a list is sorted, as <see cref="MediaRepository.Query"/> sorts it.</summary>
    public enum Sort
    {
        Newest,
        Oldest,
        BestLooking,
        /// <summary>An album's own order, search matches, least sharp first: nothing to place a missing item by.</summary>
        Own,
    }

    public static Sort SortOf(MediaFilter f) =>
        f.Order == MediaOrder.BestLooking ? Sort.BestLooking
        : f.AlbumId is not null || f.Order == MediaOrder.Blurriest || f.Order == MediaOrder.Listed && f.Ids is not null ? Sort.Own
        : f.Order == MediaOrder.Oldest ? Sort.Oldest
        : Sort.Newest;

    /// <summary>
    /// The index in <paramref name="items"/> to show where <paramref name="anchor"/> was shown: the same item; or else the
    /// nearest in time of its moment (the best of it, with one per moment); or else the nearest in time (by date), where it would come
    /// (best first), or the nearest of its neighbours in <paramref name="before"/> that's still there (an own order).
    /// -1 when there's nothing to show it by.
    /// </summary>
    /// <param name="before">The list it was in, when that list was in the same order (otherwise null).</param>
    public static int Find(IReadOnlyList<MediaSummary> items, MediaSummary anchor, Sort sort, IReadOnlyList<MediaSummary>? before)
    {
        if (items.Count == 0) return -1;
        for (var i = 0; i < items.Count; i++)
            if (items[i].Id == anchor.Id) return i;
        if (anchor.MomentId is { } moment && NearestInTime(items, anchor, i => i.MomentId == moment) is var mate and >= 0) return mate;

        switch (sort)
        {
            case Sort.Newest or Sort.Oldest:
                return NearestInTime(items, anchor, _ => true);
            case Sort.BestLooking:
                for (var i = 0; i < items.Count; i++)
                    if (CompareBestLooking(items[i], anchor) > 0) return i;
                return items.Count - 1;
            default:
            {
                if (before is null) return -1;
                var at = -1;
                for (var i = 0; i < before.Count && at < 0; i++)
                    if (before[i].Id == anchor.Id) at = i;
                if (at < 0) return -1;
                var index = new Dictionary<long, int>(items.Count);
                for (var i = 0; i < items.Count; i++) index.TryAdd(items[i].Id, i);
                // The next one still there, else the one before it, then further out.
                for (var step = 1; step < before.Count; step++)
                {
                    if (at + step < before.Count && index.TryGetValue(before[at + step].Id, out var after)) return after;
                    if (at - step >= 0 && index.TryGetValue(before[at - step].Id, out var earlier)) return earlier;
                }
                return -1;
            }
        }
    }

    private static int NearestInTime(IReadOnlyList<MediaSummary> items, MediaSummary anchor, Func<MediaSummary, bool> which)
    {
        var nearest = -1;
        var gap = long.MaxValue;
        for (var i = 0; i < items.Count; i++)
        {
            if (!which(items[i])) continue;
            var distance = Math.Abs(items[i].DateTaken - anchor.DateTaken);
            if (distance < gap)
            {
                gap = distance;
                nearest = i;
            }
        }
        return nearest;
    }

    /// <summary>As <see cref="MediaOrder.BestLooking"/> sorts: by level (stars or score), then scored ones first, best first, then newest.</summary>
    private static int CompareBestLooking(MediaSummary a, MediaSummary b)
    {
        var c = Similarity.PhotoQuality.Rank(b.Rating, b.Quality).CompareTo(Similarity.PhotoQuality.Rank(a.Rating, a.Quality));
        if (c == 0) c = (a.Quality is null).CompareTo(b.Quality is null);
        if (c == 0 && a.Quality is { } qa && b.Quality is { } qb) c = qb.CompareTo(qa);
        if (c == 0) c = b.DateTaken.CompareTo(a.DateTaken);
        if (c == 0) c = b.Id.CompareTo(a.Id);
        return c;
    }
}
