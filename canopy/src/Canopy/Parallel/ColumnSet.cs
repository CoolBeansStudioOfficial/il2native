using System.ComponentModel;
using Canopy.Scalar;

namespace Canopy.Parallel;

/// <summary>The rows of one table, column by column, as parallel back ends take and give them.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ColumnSet
{
    readonly int[]?[] narrow;
    readonly long[]?[] wide;
    readonly Store store;

    /// <summary>Makes room for rows. A store is where references come from, or lead to.</summary>
    internal ColumnSet(string kinds, int rows, Store store)
    {
        (Rows, this.store) = (rows, store);
        narrow = [.. kinds.Select(kind => kind == 'n' ? new int[rows] : null)];
        wide = [.. kinds.Select(kind => kind == 'w' ? new long[rows] : null)];
    }

    /// <summary>Takes columns that are filled already. The last ones may be missing, and then hold nothing with a meaning.</summary>
    internal ColumnSet(string kinds, int rows, Store store, Array[] columns)
    {
        (Rows, this.store) = (rows, store);
        narrow = [.. kinds.Select((kind, i) => kind != 'n' ? null : i < columns.Length ? (int[])columns[i] : new int[rows])];
        wide = [.. kinds.Select((kind, i) => kind != 'w' ? null : i < columns.Length ? (long[])columns[i] : new long[rows])];
    }

    public int Rows { get; }

    internal int Count => narrow.Length;

    internal Array this[int column] => (Array?)narrow[column] ?? wide[column]!;

    internal void Replace(int column, Array values)
    {
        if (values is int[] small) narrow[column] = small;
        else wide[column] = (long[])values;
    }

    public void Set(int column, int row, int value) => narrow[column]![row] = value;

    public void Set(int column, int row, long value) => wide[column]![row] = value;

    public void Set<T>(int column, int row, Ref<T>? value) where T : struct =>
        narrow[column]![row] = ReferenceEquals(value?.Store, store)
            ? value!.Index
            : throw new ArgumentException($"A row refers to a {typeof(T).Name} that is not in this input.");

    public void SetOptional<T>(int column, int row, Ref<T>? value) where T : struct
    {
        if (value is null) narrow[column]![row] = -1;
        else Set(column, row, value);
    }

    /// <summary>Sets two columns, the start and the count.</summary>
    public void Set<T>(int column, int row, Range<T>? value) where T : struct
    {
        if (value is not { Count: 0, Store: null } && !ReferenceEquals(value?.Store, store))
            throw new ArgumentException($"A row refers to a range of {typeof(T).Name} that is not in this input.");
        narrow[column]![row] = value.Start;
        narrow[column + 1]![row] = value.Count;
    }

    public int Narrow(int column, int row) => narrow[column]![row];

    public long Wide(int column, int row) => wide[column]![row];

    public Ref<T> Ref<T>(int column, int row) where T : struct => new(store, narrow[column]![row]);

    public Ref<T>? OptionalRef<T>(int column, int row) where T : struct =>
        narrow[column]![row] is >= 0 and var index ? new(store, index) : null;

    public Range<T> Range<T>(int column, int row) where T : struct =>
        new(store, narrow[column]![row], narrow[column + 1]![row]);
}
