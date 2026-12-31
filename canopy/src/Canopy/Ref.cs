using Canopy.Scalar;

namespace Canopy;

/// <summary>Refers to a row of another table. Its columns and facts are properties.</summary>
/// <remarks>
/// Only Canopy creates one, so it always refers to a real row. An optional reference is <c>Ref&lt;T&gt;?</c>.
/// </remarks>
/// <remarks>
/// References are classes because .NET cannot load two structs that contain each other's type through a generic
/// struct, and tables often refer to each other. Rules cannot tell the difference.
/// </remarks>
public sealed class Ref<T> : IEquatable<Ref<T>>, IComparable<Ref<T>> where T : struct
{
    internal Ref(Store store, int index) => (Store, Index) = (store, index);

    internal Store Store { get; }

    internal int Index { get; }

    /// <summary>Whether both refer to the same row, or neither to any.</summary>
    public static bool operator ==(Ref<T>? left, Ref<T>? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether they refer to different rows, or only one to any.</summary>
    public static bool operator !=(Ref<T>? left, Ref<T>? right) => !(left == right);

    /// <summary>Whether both refer to the same row.</summary>
    public bool Equals(Ref<T>? other) =>
        other is not null && Index == other.Index && ReferenceEquals(Store, other.Store);

    public override bool Equals(object? other) => Equals(other as Ref<T>);

    public override int GetHashCode() => Index;

    /// <summary>Compares the positions of two rows in their table. No row comes before every row.</summary>
    public int CompareTo(Ref<T>? other) => other is null ? 1 : Index.CompareTo(other.Index);

    public override string ToString() => $"{typeof(T).Name}#{Index}";
}

/// <summary>Refers to consecutive rows of another table. Text is a <c>Range&lt;byte&gt;</c>.</summary>
public sealed class Range<T> : IEquatable<Range<T>>, IComparable<Range<T>> where T : struct
{
    internal Range(Store? store, int start, int count) => (Store, Start, Count) = (store, start, count);

    internal Store? Store { get; }

    internal int Start { get; }

    /// <summary>A range without rows.</summary>
    public static Range<T> Empty { get; } = new(null, 0, 0);

    /// <summary>The number of rows.</summary>
    public int Count { get; }

    /// <summary>References to the rows, in order.</summary>
    public Query<Ref<T>> Rows => new RangeRows<T>(this);

    /// <summary>Whether both refer to the same rows, or neither to any. This does not compare what the rows contain.</summary>
    public static bool operator ==(Range<T>? left, Range<T>? right) => left is null ? right is null : left.Equals(right);

    /// <summary>Whether they refer to different rows, or only one to any.</summary>
    public static bool operator !=(Range<T>? left, Range<T>? right) => !(left == right);

    /// <summary>For hosts: the row at a position that the range has. Rules use <see cref="At"/>.</summary>
    public Ref<T> this[int position] => At(position) ?? throw new ArgumentOutOfRangeException(nameof(position));

    /// <summary>The row at a position in the range, or none if the range has no such position.</summary>
    public Ref<T>? At(int position) =>
        position >= 0 && position < Count ? new Ref<T>(Store!, Start + position) : null;

    /// <summary>The position of a row in the range, or none if it is not one of these.</summary>
    public int? IndexOf(Ref<T> row) => Contains(row) ? row.Index - Start : null;

    /// <summary>Some of the rows, from a position on. Positions that the range does not have are left out.</summary>
    public Range<T> Part(int from, int count)
    {
        var first = Math.Clamp(from, 0, Count);
        return new(Store, Start + first, Math.Clamp(count, 0, Count - first));
    }

    /// <summary>Whether a row is one of these.</summary>
    public bool Contains(Ref<T> row) => row.Index >= Start && row.Index - Start < Count;

    /// <summary>Carries a state from each row to the next. See <see cref="Table{T}.SolveSequence{S}(S, Func{T, S, S})"/>.</summary>
    public Query<Step<T, S>> SolveSequence<S>(S start, Func<T, S, S> step) where S : struct =>
        Trees.Sequence([this], Store, start, (row, state) => step(row.Load(), state));

    /// <inheritdoc cref="SolveSequence{S}(S, Func{T, S, S})"/>
    public Query<Step<T, S>> SolveSequence<S>(S start, Func<Ref<T>, S, S> step) where S : struct =>
        Trees.Sequence([this], Store, start, step);

    /// <summary>Whether both refer to the same rows. This does not compare what the rows contain.</summary>
    public bool Equals(Range<T>? other) =>
        other is not null && Start == other.Start && Count == other.Count && (Count == 0 || ReferenceEquals(Store, other.Store));

    public override bool Equals(object? other) => Equals(other as Range<T>);

    public override int GetHashCode() => HashCode.Combine(Start, Count);

    /// <summary>Compares where two ranges start, then how long they are.</summary>
    public int CompareTo(Range<T>? other) =>
        other is null ? 1 : Start != other.Start ? Start.CompareTo(other.Start) : Count.CompareTo(other.Count);

    public override string ToString() => $"{typeof(T).Name}[{Start}..{Start + Count}]";
}

/// <summary>
/// The value of a fact combined by <see cref="Combine.Union"/>. A set that outgrew its limit is unknown, and an
/// unknown set contains everything.
/// </summary>
public readonly struct Set<T> where T : notnull
{
    readonly IReadOnlyList<T> members;
    readonly Func<IEnumerable<T>>? everything;

    internal Set(IReadOnlyList<T> members, bool unknown, Func<IEnumerable<T>>? everything) =>
        (this.members, IsUnknown, this.everything) = (members, unknown, everything);

    /// <summary>Whether the set outgrew its limit.</summary>
    public bool IsUnknown { get; }

    /// <summary>Whether the set contains a member. An unknown set contains every one.</summary>
    public bool Contains(T member) => IsUnknown || members.Contains(member);

    internal IEnumerable<T> Members =>
        !IsUnknown ? members : everything?.Invoke() ?? throw new InvalidOperationException("The set is unknown.");
}

/// <summary>What a referenced byte has.</summary>
public static class ByteRows
{
    extension(Ref<byte> row)
    {
        /// <summary>The byte itself.</summary>
        public byte Value => row.Load();
    }
}
