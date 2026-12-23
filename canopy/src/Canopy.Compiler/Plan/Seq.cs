using System.Collections;

namespace Canopy.Compiler.Plan;

/// <summary>A list that is equal to another with equal items.</summary>
public sealed class Seq<T>(IEnumerable<T> items) : IReadOnlyList<T>, IEquatable<Seq<T>>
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
}

static class Seq
{
    public static Seq<T> ToSeq<T>(this IEnumerable<T> items) => new(items);

    public static Seq<T> Of<T>(params T[] items) => new(items);
}
