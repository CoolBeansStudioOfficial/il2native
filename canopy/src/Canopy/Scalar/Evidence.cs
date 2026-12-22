namespace Canopy.Scalar;

/// <summary>The rows that led to a value. Recorded only when a run asks why its facts hold.</summary>
sealed class Evidence
{
    readonly Evidence? first;
    readonly Evidence? second;
    readonly (StoredRows Rows, int Index, bool Final)? row;

    Evidence(Evidence? first, Evidence? second) => (this.first, this.second) = (first, second);

    Evidence(StoredRows rows, int index) => row = (rows, index, rows.IsFinal);

    public static Evidence? Of(Store store, StoredRows rows, int index) =>
        store.Reads is null ? null : new(rows, index);

    public static Evidence? Both(Evidence? first, Evidence? second) =>
        first is null ? second : second is null ? first : new(first, second);

    /// <summary>Applies part of a rule to a value, adding the facts it read to the evidence.</summary>
    public static Item<R> Observe<T, R>(Store? store, Item<T> item, Func<T, R> function)
    {
        if (store?.Reads is not { } reads) return new(function(item.Value), null);
        reads.Clear();
        var value = function(item.Value);
        var evidence = item.Evidence;
        foreach (var read in reads) evidence = Both(evidence, read);
        reads.Clear();
        return new(value, evidence);
    }

    /// <summary>The rows, in the order they were read, without repeats.</summary>
    public IEnumerable<(StoredRows Rows, int Index)> Rows()
    {
        var seen = new HashSet<(StoredRows, int)>();
        var waiting = new Stack<Evidence>([this]);
        while (waiting.TryPop(out var next))
        {
            if (next.row is { } row)
            {
                var index = row.Final ? row.Index : row.Rows.FinalIndex(row.Index);
                if (index >= 0 && seen.Add((row.Rows, index))) yield return (row.Rows, index);
            }

            if (next.second is not null) waiting.Push(next.second);
            if (next.first is not null) waiting.Push(next.first);
        }
    }
}

/// <summary>The rule that first gave a fact its value, and the rows it used.</summary>
sealed record Production(string Rule, Evidence? Evidence);
