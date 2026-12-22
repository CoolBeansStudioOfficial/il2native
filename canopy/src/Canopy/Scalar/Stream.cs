namespace Canopy.Scalar;

/// <summary>A value on its way through a rule, and the rows that led to it when evidence is being recorded.</summary>
readonly record struct Item<T>(T Value, Evidence? Evidence);

/// <summary>A key of a join or group. A missing reference equals another.</summary>
readonly record struct Key<K>(K Value);

sealed class Stream<T>(Store? store, IEnumerable<Item<T>> items) : Query<T>(store)
{
    internal override IEnumerable<Item<T>> Items() => items;
}

sealed class RangeRows<T>(Range<T> range) : Query<Ref<T>>(range.Store) where T : struct
{
    internal override IEnumerable<Item<Ref<T>>> Items()
    {
        if (range.Count == 0) yield break;
        var rows = Store!.Rows<T>();
        for (var i = range.Start; i < range.Start + range.Count; i++)
            yield return new(new Ref<T>(Store, i), Evidence.Of(Store, rows, i));
    }
}

sealed class RangeValues<T>(Range<T> range) : Query<T>(range.Store) where T : struct
{
    internal override IEnumerable<Item<T>> Items()
    {
        if (range.Count == 0) yield break;
        var rows = Store!.Rows<T>();
        for (var i = range.Start; i < range.Start + range.Count; i++)
            yield return new(rows[i], Evidence.Of(Store, rows, i));
    }
}

/// <summary>One of the keys rows are ordered by.</summary>
sealed record Order<T>(Func<T, object?> Key, Comparison<object?> Compare)
{
    public static Order<T> By<K>(Func<T, K> key, bool descending)
    {
        var comparer = Comparer<K>.Default;
        return new(
            row => key(row),
            descending
                ? (a, b) => comparer.Compare((K)b!, (K)a!)
                : (a, b) => comparer.Compare((K)a!, (K)b!));
    }
}
