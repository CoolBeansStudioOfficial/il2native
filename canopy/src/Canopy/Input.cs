using System.ComponentModel;
using Canopy.Parallel;
using Canopy.Scalar;

namespace Canopy;

/// <summary>The tables a host gives to a pipeline. One input may be used for any number of runs.</summary>
public abstract class Input
{
    readonly Store store = new();
    readonly List<Action<Importer, Store>> imports = [];
    readonly List<Action<InputColumns, int>> saves = [];

    /// <summary>For generated code: a table of this input.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected TableBuilder<T> Create<T>() where T : struct, ITable<T> => Create(T.Info);

    /// <summary>For generated code: the bytes of this input.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    protected TableBuilder<byte> CreateBytes() =>
        Create(new TableInfo<byte> { Name = "byte", RowSize = 1, Import = (value, _) => value });

    /// <summary>Copies every table into a run, which never changes the input.</summary>
    internal void CopyTo(Store run)
    {
        var importer = new Importer(store, run);
        foreach (var import in imports) import(importer, run);
    }

    /// <summary>
    /// Every table as columns, for a parallel run, which never changes them. They are kept for later runs until the host
    /// changes the table.
    /// </summary>
    /// <param name="cores">How many cores may work on it.</param>
    internal InputColumns ToColumns(int cores)
    {
        var columns = new InputColumns();
        foreach (var save in saves) save(columns, cores);
        return columns;
    }

    TableBuilder<T> Create<T>(TableInfo<T> info) where T : struct
    {
        var rows = new Rows<T>(info);
        var builder = new TableBuilder<T>(store, rows);
        store.Add(rows);
        imports.Add((importer, run) =>
        {
            builder.CheckComplete();
            var copy = new Rows<T>(info);
            run.Charge((long)info.RowSize * rows.Count);
            copy.List.Capacity = rows.Count;
            foreach (var row in rows.List) copy.List.Add(info.Import(row, importer));
            run.Add(copy);
        });
        (int Version, byte[]? Bytes, ColumnSet? Columns) kept = (-1, null, null);
        saves.Add((columns, cores) =>
        {
            builder.CheckComplete();
            lock (builder)
            {
                if (kept.Version != builder.Version)
                    kept = (builder.Version, (rows.List as List<byte>)?.ToArray(), rows.List is List<byte> ? null : Save(info, rows.List, cores));
            }

            if (kept.Columns is { } set) columns.Tables.Add(set);
            else columns.Bytes = kept.Bytes;
        });
        return builder;
    }

    ColumnSet Save<T>(TableInfo<T> info, List<T> rows, int cores) where T : struct
    {
        const int Grain = 1 << 14;
        var set = new ColumnSet(info.Columns, rows.Count, store);
        try
        {
            new Cpu.Workers(cores, Grain).For(rows.Count, (_, from, to) =>
            {
                for (var i = from; i < to; i++) info.Save!(rows[i], i, set);
            });
        }
        catch (AggregateException several)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(several.InnerExceptions[0]);
        }

        return set;
    }
}

/// <summary>An input as parallel back ends take it.</summary>
sealed class InputColumns
{
    /// <summary>The tables in the order the pipeline names them, without the bytes.</summary>
    public List<ColumnSet> Tables { get; } = [];

    public byte[]? Bytes { get; set; }
}

/// <summary>Fills one table of an input.</summary>
public sealed class TableBuilder<T> where T : struct
{
    readonly Store store;
    readonly Rows<T> rows;
    readonly HashSet<int> reserved = [];

    internal TableBuilder(Store store, Rows<T> rows) => (this.store, this.rows) = (store, rows);

    /// <summary>How many rows there are so far.</summary>
    public int Count => rows.Count;

    /// <summary>Goes up with every change.</summary>
    internal int Version { get; private set; }

    /// <summary>A row. Setting one fills a row that was reserved, or replaces it.</summary>
    public T this[Ref<T> row]
    {
        get => rows[Check(row)];
        set
        {
            rows.List[Check(row)] = value;
            Version++;
            reserved.Remove(row.Index);
        }
    }

    /// <summary>Adds a row, and gives a reference to it for other rows.</summary>
    public Ref<T> Add(T row)
    {
        rows.List.Add(row);
        Version++;
        return new(store, rows.Count - 1);
    }

    /// <summary>Adds consecutive rows.</summary>
    public Range<T> AddRange(params ReadOnlySpan<T> added)
    {
        var start = rows.Count;
        rows.List.AddRange(added);
        Version++;
        return new(store, start, added.Length);
    }

    /// <summary>Makes consecutive rows that are filled later, so that rows can refer to each other.</summary>
    public Range<T> Reserve(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        var start = rows.Count;
        Version++;
        for (var i = 0; i < count; i++)
        {
            reserved.Add(rows.Count);
            rows.List.Add(default);
        }

        return new(store, start, count);
    }

    internal void CheckComplete()
    {
        if (reserved.Count > 0)
            throw new ArgumentException($"{reserved.Count} reserved rows of {rows.Name} were never filled.");
    }

    int Check(Ref<T> row) =>
        ReferenceEquals(row.Store, store) ? row.Index : throw new ArgumentException("The row is not in this table.");
}
