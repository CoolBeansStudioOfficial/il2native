using System.ComponentModel;
using Canopy.Parallel;

namespace Canopy.Scalar;

/// <summary>Implemented by Canopy for every table and fact.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface ITable<T> where T : struct, ITable<T>
{
    static abstract TableInfo<T> Info { get; }
}

/// <summary>What scalar execution needs to know about a table.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class TableInfo<T> where T : struct
{
    public required string Name { get; init; }

    /// <summary>Bytes per row, counted the same way on every machine.</summary>
    public required int RowSize { get; init; }

    /// <summary>Moves a row from the host's input to a run, checking what it refers to.</summary>
    public required Func<T, Importer, T> Import { get; init; }

    /// <summary>How parallel back ends store the columns. See <see cref="Schedule.Columns"/>.</summary>
    public string Columns { get; init; } = "b";

    /// <summary>Writes a row of the host's input to columns, checking what it refers to.</summary>
    public Action<T, int, ColumnSet>? Save { get; init; }

    /// <summary>Reads a row from columns.</summary>
    public Func<ColumnSet, int, T>? Load { get; init; }

    /// <summary>Orders rows by their columns, first to last.</summary>
    public Comparison<T>? Order { get; init; }

    /// <summary>Compares the keys of facts.</summary>
    public IEqualityComparer<T>? Keys { get; init; }

    public Combine Combine { get; init; }

    public int Limit { get; init; }

    /// <summary>How deep rows may refer to each other, or zero if they cannot while they are made.</summary>
    public int Nesting { get; init; }

    public Func<T, int>? NestingOf { get; init; }

    /// <summary>Combines the values of two facts with one key. Not used for sets.</summary>
    public Func<T, T, T>? Merge { get; init; }
}

/// <summary>Compares facts by their keys.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class KeyComparer<T>(Func<T, T, bool> equal, Func<T, int> hash) : IEqualityComparer<T>
{
    public bool Equals(T? x, T? y) => equal(x!, y!);

    public int GetHashCode(T row) => hash(row);
}

/// <summary>Moves references from the host's input to a run.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class Importer
{
    readonly Store from;
    readonly Store to;
    readonly IReadOnlyDictionary<Type, int[]> places = new Dictionary<Type, int[]>();

    internal Importer(Store from, Store to) => (this.from, this.to) = (from, to);

    /// <summary>Moves references to the final places of rows that a repeat made.</summary>
    internal Importer(Store store, IReadOnlyDictionary<Type, int[]> places) : this(store, store) => this.places = places;

    public Ref<T> Move<T>(Ref<T>? row) where T : struct =>
        ReferenceEquals(row?.Store, from)
            ? new(to, places.TryGetValue(typeof(T), out var final) ? final[row!.Index] : row!.Index)
            : throw new ArgumentException($"A row refers to a {typeof(T).Name} that is not in this input.");

    public Ref<T>? MoveOptional<T>(Ref<T>? row) where T : struct => row is null ? null : Move(row);

    public Range<T> Move<T>(Range<T>? range) where T : struct =>
        range is { Count: 0, Store: null } ? range
        : ReferenceEquals(range?.Store, from) ? new(to, range!.Start, range.Count)
        : throw new ArgumentException($"A row refers to a range of {typeof(T).Name} that is not in this input.");
}
