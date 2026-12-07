namespace PhotoGallery.Core.Data;

/// <summary>
/// What a gallery's filters hide between the photos it shows: for each shown item, the items of the wider list (the same
/// view without the narrowing filters, in the same order) after it and before the next one shown.
/// </summary>
public sealed class HiddenGaps
{
    private readonly IReadOnlyList<(long Id, long? MomentId)> _wider;
    private readonly Dictionary<long, (int From, int To)> _gaps = [];

    /// <param name="wider">The wider list, in the same order as <paramref name="shown"/>.</param>
    /// <param name="shown">
    /// What's shown (part of the wider list, in its order). Each gets <see cref="MediaSummary.HiddenAfter"/> and
    /// <see cref="MediaSummary.HiddenTilesAfter"/>: with similar shots grouped, one per moment, and none for a moment a
    /// shown photo already stands for.
    /// </param>
    public HiddenGaps(IReadOnlyList<(long Id, long? MomentId)> wider, IReadOnlyList<MediaSummary> shown)
    {
        _wider = wider;
        var at = new Dictionary<long, int>(wider.Count);
        for (var i = 0; i < wider.Count; i++) at.TryAdd(wider[i].Id, i);
        var stoodFor = new HashSet<long>();
        foreach (var item in shown)
            if (item is { StandsForMoment: true, MomentId: { } moment }) stoodFor.Add(moment);

        var moments = new HashSet<long>();
        var next = wider.Count; // where the next shown item is in the wider list (the end after the last)
        for (var i = shown.Count - 1; i >= 0; i--)
        {
            var item = shown[i];
            item.HiddenAfter = item.HiddenTilesAfter = 0;
            if (!at.TryGetValue(item.Id, out var from)) continue;
            if (next > from + 1)
            {
                moments.Clear();
                var tiles = 0;
                for (var k = from + 1; k < next; k++)
                    if (wider[k].MomentId is not { } m || !stoodFor.Contains(m) && moments.Add(m)) tiles++;
                item.HiddenAfter = next - from - 1;
                item.HiddenTilesAfter = tiles;
                _gaps[item.Id] = (from + 1, next);
            }
            next = Math.Min(next, from);
        }
    }

    /// <summary>The ids hidden after this shown item, in order (none without a gap).</summary>
    public List<long> IdsAfter(long id)
    {
        if (!_gaps.TryGetValue(id, out var gap)) return [];
        var ids = new List<long>(gap.To - gap.From);
        for (var k = gap.From; k < gap.To; k++) ids.Add(_wider[k].Id);
        return ids;
    }
}
