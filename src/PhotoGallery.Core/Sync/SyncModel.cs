namespace PhotoGallery.Core.Sync;

/// <summary>
/// Where copies of a library meet (the cloud): it keeps every row's latest values and one sequence of changes, so a copy
/// can ask for exactly what's newer than what it has. Values are SQLite's: long, double, string, byte[] or null.
/// </summary>
public interface ISyncHub
{
    /// <summary>Merges a copy's changes (see <see cref="HubRow.Merge"/>). Safe to send the same changes again.</summary>
    Task PushAsync(string replica, IReadOnlyList<RowChange> changes, CancellationToken ct = default);

    /// <summary>
    /// Rows changed after <paramref name="since"/> (a hub sequence number), oldest first, looking at no more than
    /// <paramref name="limit"/> of them. Rows whose every value came from <paramref name="replica"/> are left out, as it
    /// has them already; <see cref="PullResult.Through"/> says how far the hub looked.
    /// </summary>
    Task<PullResult> PullAsync(string replica, long since, int limit, CancellationToken ct = default);
}

/// <summary>
/// A row as a copy sends it: its values now, each with the time it last changed there (0 for a value that didn't change,
/// which only fills in what the hub doesn't have), or that it's gone (<see cref="Deleted"/>, with no values).
/// </summary>
/// <param name="Key">The primary key as SQLite's json_array of its columns, e.g. <c>[12]</c> or <c>[12,"Name"]</c>.</param>
/// <param name="Inserted">When the row was (re)made there, if it was since the last push.</param>
/// <param name="Deleted">When it was deleted there, if it's gone.</param>
public sealed record RowChange(string Table, string Key, long? Inserted, long? Deleted, IReadOnlyDictionary<string, CellChange> Cells);

public readonly record struct CellChange(object? Value, long Clock);

/// <param name="Values">The row's values, every column the hub has; null when the row is gone.</param>
public sealed record PulledRow(long Seq, string Table, string Key, bool Exists, IReadOnlyDictionary<string, object?>? Values);

/// <param name="Through">The sequence number the hub looked up to: the copy asks from there next time.</param>
/// <param name="Head">The hub's latest sequence number: once <paramref name="Through"/> reaches it, the copy is up to date.</param>
public sealed record PullResult(IReadOnlyList<PulledRow> Rows, long Through, long Head);

/// <summary>A row in the hub: each value with when and where it was last changed, and when the row was last made and deleted.</summary>
public sealed class HubRow
{
    public required string Table { get; init; }
    public required string Key { get; init; }
    public Dictionary<string, Stamped> Cells { get; init; } = new(StringComparer.Ordinal);
    public Stamp? Born { get; set; }
    public Stamp? Died { get; set; }
    public long Seq { get; set; }

    /// <summary>Made more recently than deleted.</summary>
    public bool Exists => Born is { } born && (Died is not { } died || born.CompareTo(died) > 0);

    /// <summary>
    /// Takes in a copy's change: each value wins if it changed later than the one held (ties go to the higher copy id,
    /// so every hub agrees); a delete counts if it's later than the row was last made; values for a row being made
    /// (or one the hub has never seen) make it exist. A change to a deleted row keeps its values but doesn't bring it
    /// back: only making it again does. True if anything changed.
    /// </summary>
    public bool Merge(string replica, RowChange change)
    {
        var changed = false;
        foreach (var (column, cell) in change.Cells)
        {
            var stamp = new Stamp(cell.Clock, replica);
            // A fill-in (clock 0) loses to any real change; between two fill-ins the higher copy id wins.
            if (Cells.TryGetValue(column, out var held) && held.Stamp.CompareTo(stamp) >= 0) continue;
            Cells[column] = new Stamped(cell.Value, stamp);
            changed = true;
        }

        var made = change.Inserted ?? (Born is null && Died is null && change.Cells.Count > 0 ? change.Cells.Values.Max(c => c.Clock) : null);
        if (made is { } clock && (Born is not { } born || born.CompareTo(new Stamp(clock, replica)) < 0))
        {
            Born = new Stamp(clock, replica);
            changed = true;
        }
        if (change.Deleted is { } deleted && (Died is not { } died || died.CompareTo(new Stamp(deleted, replica)) < 0))
        {
            Died = new Stamp(deleted, replica);
            changed = true;
        }
        return changed;
    }

    /// <summary>Everything in the row came from <paramref name="replica"/>.</summary>
    public bool AllFrom(string replica) =>
        (Born is null || Born.Value.Replica == replica) && (Died is null || Died.Value.Replica == replica)
        && Cells.Values.All(c => c.Stamp.Replica == replica);

    public PulledRow ToPulled() =>
        new(Seq, Table, Key, Exists, Exists ? Cells.ToDictionary(c => c.Key, c => c.Value.Value, StringComparer.Ordinal) : null);
}

/// <summary>When (milliseconds since 1970, by that copy's clock) and on which copy something happened.</summary>
public readonly record struct Stamp(long Clock, string Replica) : IComparable<Stamp>
{
    public int CompareTo(Stamp other)
    {
        var c = Clock.CompareTo(other.Clock);
        return c != 0 ? c : string.CompareOrdinal(Replica, other.Replica);
    }
}

public sealed record Stamped(object? Value, Stamp Stamp);

/// <summary>A hub in memory, for tests and trying things out. One change at a time, so sequence numbers are in order.</summary>
public sealed class MemorySyncHub : ISyncHub
{
    private readonly Dictionary<(string Table, string Key), HubRow> _rows = [];
    private readonly SortedDictionary<long, HubRow> _bySeq = [];
    private long _seq;

    public long Head { get { lock (_rows) return _seq; } }

    public int RowCount { get { lock (_rows) return _rows.Count; } }

    public HubRow? Find(string table, string key) { lock (_rows) return _rows.GetValueOrDefault((table, key)); }

    public Task PushAsync(string replica, IReadOnlyList<RowChange> changes, CancellationToken ct = default)
    {
        lock (_rows)
            foreach (var change in changes)
            {
                if (!_rows.TryGetValue((change.Table, change.Key), out var row))
                    _rows[(change.Table, change.Key)] = row = new HubRow { Table = change.Table, Key = change.Key };
                if (!row.Merge(replica, change)) continue;
                _bySeq.Remove(row.Seq);
                row.Seq = ++_seq;
                _bySeq[row.Seq] = row;
            }
        return Task.CompletedTask;
    }

    public Task<PullResult> PullAsync(string replica, long since, int limit, CancellationToken ct = default)
    {
        lock (_rows)
        {
            var looked = _bySeq.Where(r => r.Key > since).Take(limit).ToList();
            var rows = looked.Where(r => !r.Value.AllFrom(replica)).Select(r => r.Value.ToPulled()).ToList();
            return Task.FromResult(new PullResult(rows, looked.Count > 0 ? looked[^1].Key : Math.Max(since, _seq), _seq));
        }
    }
}
