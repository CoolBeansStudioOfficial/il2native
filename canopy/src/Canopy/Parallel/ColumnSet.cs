using System.ComponentModel;
using Canopy.Scalar;

namespace Canopy.Parallel;

/// <summary>The rows of one table, column by column, as parallel back ends take and give them.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ColumnSet
{
    readonly int[]?[] narrow;
    readonly long[]?[] wide;
    readonly byte[]?[] small;
    readonly Store store;

    /// <summary>Makes room for rows. A store is where references come from, or lead to.</summary>
    internal ColumnSet(string kinds, int rows, Store store)
    {
        (Rows, this.store) = (rows, store);
        narrow = [.. kinds.Select(kind => kind == 'n' ? new int[rows] : null)];
        wide = [.. kinds.Select(kind => kind == 'w' ? new long[rows] : null)];
        small = [.. kinds.Select(kind => kind == 's' ? new byte[rows] : null)];
    }

    /// <summary>
    /// Takes columns that are filled already, and may be longer than there are rows. The last ones may be missing, and then hold nothing with a meaning. One that is null says of each row which it is.
    /// </summary>
    internal ColumnSet(string kinds, int rows, Store store, Array?[] columns)
    {
        (Rows, this.store) = (rows, store);
        narrow = [.. kinds.Select((kind, i) => kind != 'n' ? null : i < columns.Length ? (int[]?)columns[i] : new int[rows])];
        wide = [.. kinds.Select((kind, i) => kind != 'w' ? null : i < columns.Length ? (long[]?)columns[i] : new long[rows])];
        small = [.. kinds.Select((kind, i) => kind != 's' ? null : i < columns.Length ? (byte[]?)columns[i] : new byte[rows])];
    }

    public int Rows { get; private set; }

    /// <summary>Forgets the columns, which others get. There are no rows from here on.</summary>
    internal void Release()
    {
        Rows = 0;
        Array.Clear(narrow);
        Array.Clear(wide);
        Array.Clear(small);
    }

    internal int Count => narrow.Length;

    internal Array this[int column] => (Array?)narrow[column] ?? (Array?)wide[column] ?? (Array?)small[column] ?? (narrow[column] = [.. Enumerable.Range(0, Rows)]);

    internal void Replace(int column, Array values)
    {
        if (values is int[] numbers) narrow[column] = numbers;
        else if (values is byte[] bytes) small[column] = bytes;
        else wide[column] = (long[])values;
    }

    public void Set(int column, int row, int value) => narrow[column]![row] = value;

    /// <summary>Sets a truth value, a byte or an enum whose declared values all fit in one.</summary>
    public void SetSmall(int column, int row, int value) =>
        small[column]![row] = (uint)value <= byte.MaxValue ? (byte)value : throw new ArgumentException($"A row holds {value} for an enum that declares no such value.");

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

    /// <summary>A number of 32 bits. A column that is not there says which row it is.</summary>
    public int Narrow(int column, int row) => narrow[column] is { } numbers ? numbers[row] : row;

    public int Small(int column, int row) => small[column]![row];

    public long Wide(int column, int row) => wide[column]![row];

    public Ref<T> Ref<T>(int column, int row) where T : struct => new(store, Narrow(column, row));

    public Ref<T>? OptionalRef<T>(int column, int row) where T : struct =>
        Narrow(column, row) is >= 0 and var index ? new(store, index) : null;

    public Range<T> Range<T>(int column, int row) where T : struct =>
        new(store, Narrow(column, row), Narrow(column + 1, row));
}
