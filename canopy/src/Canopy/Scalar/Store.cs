using System.Runtime.CompilerServices;
using Canopy.Parallel;

namespace Canopy.Scalar;

/// <summary>Every table of one input, or of one run.</summary>
sealed class Store
{
    readonly Dictionary<Type, StoredRows> tables = [];
    readonly Dictionary<Type, object> sequences = [];
    readonly IReadOnlyDictionary<Type, Lazy<StoredRows>>? finished;
    long used, held;

    public Store()
    {
    }

    /// <summary>The tables of a finished parallel run. Each becomes rows when it is first looked at.</summary>
    public Store(Func<Store, IReadOnlyDictionary<Type, Lazy<StoredRows>>> finished) => this.finished = finished(this);

    /// <summary>The facts read since the last value was observed, or null when evidence is not recorded.</summary>
    public List<Evidence>? Reads { get; init; }

    public long Allowance { get; init; } = long.MaxValue;

    /// <summary>The most bytes that were in use at once.</summary>
    public long Most { get; private set; }

    public IEnumerable<StoredRows> Tables => tables.Values;

    public void Add<T>(Rows<T> rows) where T : struct => tables.Add(typeof(T), rows);

    public bool Has<T>() => tables.ContainsKey(typeof(T));

    public Rows<T> Rows<T>() where T : struct =>
        tables.TryGetValue(typeof(T), out var rows)
            ? (Rows<T>)rows
            : finished is not null && finished.TryGetValue(typeof(T), out var later) ? (Rows<T>)later.Value
            : throw new InvalidOperationException($"{typeof(T).Name} is not a table here.");

    public FactRows<T> Facts<T>() where T : struct, ITable<T> => (FactRows<T>)Rows<T>();

    /// <summary>Records which column divides a table into sequences.</summary>
    public void Divide<T>(Func<IEnumerable<Range<T>>> ranges) where T : struct => sequences[typeof(T)] = ranges;

    public IEnumerable<Range<T>>? Sequences<T>() where T : struct =>
        sequences.TryGetValue(typeof(T), out var ranges) ? ((Func<IEnumerable<Range<T>>>)ranges)() : null;

    public void Charge(long bytes)
    {
        used += bytes;
        Look();
    }

    /// <summary>
    /// A rule gathers a row until it ends, to group or sort it, or because it may not add facts while it reads. Of thousands of rows a rule can make
    /// billions, so they count before they are facts, and also if they never become any.
    /// </summary>
    public void Hold<T>()
    {
        held += Unsafe.SizeOf<T>();
        Look();
    }

    /// <summary>A rule has ended, and what it gathered is gone.</summary>
    public void LetGo() => held = 0;

    void Look()
    {
        Most = Math.Max(Most, used + held);
        if (Most > Allowance) throw new RunStopped(RunStatus.NeedsMoreRoom, $"The run needs at least {Most} bytes.");
    }
}

/// <summary>Ends a run without outputs.</summary>
sealed class RunStopped(RunStatus status, string message) : Exception(message)
{
    public RunStatus Status { get; } = status;
}

abstract class StoredRows(string name)
{
    public string Name { get; } = name;

    public abstract int Count { get; }

    /// <summary>Whether rows still move.</summary>
    public virtual bool IsFinal => true;

    /// <summary>Where a row that was added at a position ended up, or -1 if it was dropped.</summary>
    public virtual int FinalIndex(int added) => added;

    public virtual Production? Producer(int index) => null;

    public abstract string Text(int index);
}

/// <summary>The rows of one table: a list, or the columns of a finished parallel run.</summary>
class Rows<T>(TableInfo<T> info, ColumnSet? columns = null) : StoredRows(info.Name) where T : struct
{
    /// <summary>The columns, if a parallel run finished this table.</summary>
    protected ColumnSet? Columns { get; } = columns;

    List<T>? list = columns is null ? [] : null;

    public TableInfo<T> Info { get; } = info;

    /// <summary>Every row. For columns, the list is made when it is first asked for.</summary>
    public List<T> List
    {
        get
        {
            if (list is { } made) return made;
            lock (Info)
            {
                if (list is { } other) return other;
                var all = new List<T>(Columns!.Rows);
                for (var i = 0; i < Columns.Rows; i++) all.Add(Info.Load!(Columns, i));
                return list = all;
            }
        }

        protected set => list = value;
    }

    public override int Count => Columns?.Rows ?? List.Count;

    /// <summary>One row, read from the columns if there are any, without making the others.</summary>
    public T this[int index]
    {
        get
        {
            if (Columns is null || list is not null) return List[index];
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual((uint)index, (uint)Columns.Rows, nameof(index));
            return Info.Load!(Columns, index);
        }
    }

    public override string Text(int index) => this[index].ToString()!;
}

/// <summary>What a repeat's end does with a fact of any type.</summary>
interface GrowingRows
{
    Type Type { get; }

    int Nesting { get; }

    /// <summary>A place for each row, none of them given yet.</summary>
    int[] NewPlaces();

    /// <summary>Gives the rows that are nested so deep their places, after those that are nested less deep.</summary>
    void PlaceRows(int depth, int[] places, Importer importer);

    /// <summary>Puts rows in their places, if they have any, and lets references follow the rows they refer to.</summary>
    void Settle(int[]? places, Importer importer);
}

/// <summary>A table of facts: one row for each key, or for each member of a set.</summary>
/// <param name="columns">The rows, if a parallel run finished them.</param>
/// <param name="unknown">The keys of the unknown sets, if a parallel run found any.</param>
sealed class FactRows<T>(TableInfo<T> info, Store store, ColumnSet? columns = null, ColumnSet? unknown = null)
    : Rows<T>(info, columns), GrowingRows where T : struct, ITable<T>
{
    sealed class Members
    {
        public List<int> Rows { get; } = [];

        public bool Unknown { get; set; }
    }

    readonly bool isSet = info.Combine == Combine.Union;
    readonly Dictionary<T, int> positions = new(info.Combine == Combine.Union ? null : info.Keys);
    readonly Dictionary<T, Members> sets = new(info.Keys);
    List<Production?> producers = [];
    int[]? finalIndex;

    /// <summary>Where the end of a repeat put each row, if it moved them.</summary>
    int[]? settled;

    /// <summary>Whether facts can be found by their keys. Few hosts look for one in a finished run, so the first pays.</summary>
    volatile bool isIndexed = columns is null;

    readonly Rows<T>? finishedUnknown = unknown is null ? null : new(info, unknown);

    public override bool IsFinal => Columns is not null || finalIndex is not null;

    /// <summary>One row for each unknown set. Only its key has a meaning.</summary>
    public IReadOnlyList<T> Unknown { get => finishedUnknown?.List ?? field; private set; } = [];

    /// <summary>Adds a fact, and says whether anything new is known.</summary>
    public bool Add(T fact, Production? producer)
    {
        if (positions.TryGetValue(fact, out var position))
        {
            if (isSet) return false;
            var held = List[position];
            var merged = Info.Merge!(held, fact);
            if (Info.Combine == Combine.Only && Info.Order!(fact, held) != 0)
                throw new RunStopped(RunStatus.Defect, $"There must be one value, but rules gave {held} and {fact}.");
            if (merged.Equals(held)) return false;
            List[position] = merged;
            producers[position] = producer;
            return true;
        }

        if (isSet)
        {
            if (!sets.TryGetValue(fact, out var set)) sets.Add(fact, set = new());
            if (set.Unknown) return false;
            if (Info.Limit > 0 && set.Rows.Count == Info.Limit) return set.Unknown = true;
            set.Rows.Add(List.Count);
        }

        if (Info.Nesting > 0 && Info.NestingOf!(fact) > Info.Nesting)
            throw new RunStopped(RunStatus.Defect, NestedTooDeep(Name, Info.Nesting));
        store.Charge(Info.RowSize);
        positions.Add(fact, List.Count);
        List.Add(fact);
        producers.Add(producer);
        return true;
    }

    public bool TryFind(T key, out T fact)
    {
        Index();
        var found = positions.TryGetValue(key, out var position);
        fact = found ? this[position] : default;
        if (found && store.Reads is { } reads) reads.Add(Evidence.Of(store, this, position)!);
        return found;
    }

    public Set<V> Find<V>(T key, Func<T, V> member, Func<IEnumerable<V>>? everything) where V : notnull
    {
        Index();
        if (!sets.TryGetValue(key, out var set)) return new([], false, null);
        if (store.Reads is { } reads)
            foreach (var row in set.Rows) reads.Add(Evidence.Of(store, this, row)!);
        return new([.. set.Rows.Select(row => member(this[row]))], set.Unknown, everything);
    }

    /// <summary>What every device says of a row that is nested deeper than its fact allows.</summary>
    public static string NestedTooDeep(string fact, int nesting) => $"A row of {fact} is nested deeper than {nesting}, which is the nesting that the fact states.";

    Type GrowingRows.Type => typeof(T);

    int GrowingRows.Nesting => Info.Nesting;

    int[] GrowingRows.NewPlaces()
    {
        var places = new int[List.Count];
        Array.Fill(places, -1);
        return places;
    }

    void GrowingRows.PlaceRows(int depth, int[] places, Importer importer)
    {
        var next = places.Count(place => place >= 0);
        var rows = Enumerable.Range(0, List.Count).Where(i => Info.NestingOf!(List[i]) == depth).Select(i => (Index: i, Row: Info.Import(List[i], importer))).ToArray();
        Array.Sort(rows, (a, b) => Info.Order!(a.Row, b.Row));
        foreach (var row in rows) places[row.Index] = next++;
    }

    void GrowingRows.Settle(int[]? places, Importer importer)
    {
        var (rows, made) = (new T[List.Count], new Production?[List.Count]);
        for (var i = 0; i < rows.Length; i++)
            (rows[places?[i] ?? i], made[places?[i] ?? i]) = (Info.Import(List[i], importer), producers[i]);

        // References are part of keys, so everything is found anew.
        positions.Clear();
        (List, producers, settled) = ([.. rows], [.. made], places);
        for (var i = 0; i < rows.Length; i++) positions.Add(rows[i], i);
        var held = sets.Values.ToList();
        sets.Clear();
        foreach (var set in held.Where(s => s.Rows.Count > 0)) sets.Add(List[set.Rows[0]], set);
    }

    int Compare(T a, T b)
    {
        var byDepth = Info.Nesting == 0 ? 0 : Info.NestingOf!(a).CompareTo(Info.NestingOf(b));
        return byDepth != 0 ? byDepth : Info.Order!(a, b);
    }

    /// <summary>Puts the rows in the order of their columns, so that how they arrived leaves no trace.</summary>
    public void Finish()
    {
        var kept = Enumerable.Range(0, List.Count).Where(i => !isSet || !sets[List[i]].Unknown).ToArray();
        Array.Sort(kept, (a, b) => Compare(List[a], List[b]));
        var final = new int[List.Count];
        Array.Fill(final, -1);
        for (var i = 0; i < kept.Length; i++) final[kept[i]] = i;

        var unknown = sets.Where(set => set.Value.Unknown).Select(set => set.Key).ToList();
        unknown.Sort(Info.Order!);
        Unknown = unknown;

        List = [.. kept.Select(i => List[i])];
        producers = [.. kept.Select(i => producers[i])];
        positions.Clear();
        for (var i = 0; i < List.Count; i++) positions.Add(List[i], i);
        foreach (var set in sets.Values)
        {
            if (set.Unknown) set.Rows.Clear();
            for (var i = 0; i < set.Rows.Count; i++) set.Rows[i] = final[set.Rows[i]];
            set.Rows.Sort();
        }

        finalIndex = settled is null ? final : [.. settled.Select(place => final[place])];
    }

    /// <summary>Makes the rows of a finished parallel run findable by their keys.</summary>
    void Index()
    {
        if (isIndexed) return;
        lock (positions)
        {
            if (isIndexed) return;
            positions.EnsureCapacity(Count);
            for (var i = 0; i < Count; i++)
            {
                var fact = this[i];
                positions.Add(fact, i);
                if (!isSet) continue;
                if (!sets.TryGetValue(fact, out var set)) sets.Add(fact, set = new());
                set.Rows.Add(i);
            }

            foreach (var key in Unknown) sets.Add(key, new() { Unknown = true });
            isIndexed = true;
        }
    }

    public int IndexOf(T fact)
    {
        Index();
        return positions.TryGetValue(fact, out var position) ? position : -1;
    }

    public override int FinalIndex(int added) => Columns is null ? finalIndex![added] : added;

    public override Production? Producer(int index) => Columns is null ? producers[index] : null;
}
