using System.Collections;

namespace Canopy.Compiler.Plan;

/// <summary>A list, for those who do not know of what.</summary>
interface ISeq
{
    IEnumerable<object> Items { get; }

    /// <summary>The same list with what a function gives for each item, or the list itself if that is the same.</summary>
    object Each(Func<object, object> change);
}

/// <summary>A list that is equal to another with equal items.</summary>
public sealed class Seq<T>(IEnumerable<T> items) : IReadOnlyList<T>, IEquatable<Seq<T>>, ISeq
{
    readonly List<T> items = [.. items];

    public static Seq<T> Empty { get; } = new([]);

    public int Count => items.Count;

    public T this[int index] => items[index];

    /// <summary>For readers, which meet a group's totals after the group itself.</summary>
    internal void Add(T item) => items.Add(item);

    public bool Equals(Seq<T>? other) => other is not null && items.SequenceEqual(other.items);

    public override bool Equals(object? other) => Equals(other as Seq<T>);

    public override int GetHashCode() => items.Aggregate(items.Count, (hash, item) => hash * 31 + item!.GetHashCode());

    public IEnumerator<T> GetEnumerator() => items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    IEnumerable<object> ISeq.Items => items.Cast<object>();

    object ISeq.Each(Func<object, object> change)
    {
        List<T>? changed = null;
        for (var i = 0; i < items.Count; i++)
        {
            var next = change(items[i]!);
            if (changed is null && ReferenceEquals(next, items[i])) continue;
            changed ??= [.. items[..i]];
            changed.Add((T)next);
        }

        return changed is null ? this : new Seq<T>(changed);
    }
}

static class Seq
{
    public static Seq<T> ToSeq<T>(this IEnumerable<T> items) => new(items);

    public static Seq<T> Of<T>(params T[] items) => new(items);
}
