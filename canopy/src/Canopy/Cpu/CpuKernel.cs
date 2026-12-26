using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using System.Runtime.Intrinsics;
using Canopy.Parallel;

namespace Canopy.Cpu;

/// <summary>Computes some rows of the columns that one step writes.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public delegate void CpuKernel(CpuColumns columns, int from, int to, CpuRows made);

/// <summary>Rows that one kernel makes, when their number is known only at the end.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CpuRows
{
    const int First = 64;

    readonly string kinds;
    readonly Arrays? arrays;

    /// <param name="room">For how many rows there is room at first.</param>
    internal CpuRows(string kinds, Arrays? arrays = null, int room = First)
    {
        (this.kinds, this.arrays, Size) = (kinds, arrays, Math.Max(room, First));
        Columns = new Array[kinds.Length];
        for (var i = 0; i < kinds.Length; i++) Columns[i] = kinds[i] == 'w' ? arrays?.Rent<long>(Size) ?? new long[Size] : (Array)(arrays?.Rent<int>(Size) ?? new int[Size]);
    }

    /// <summary>For facts that spread: what is still to go on with.</summary>
    public CpuSpread Spread { get; internal init; } = null!;

    /// <summary>For climbing a tree: how many rows to go up before leaving the rest for later.</summary>
    public int Furthest { get; internal init; } = int.MaxValue;

    /// <summary>
    /// For a tree where every row comes after its parent, or every row before it: which way to go over the rows once. If not
    /// all are like that, zero.
    /// </summary>
    public int Direction { get; internal init; }

    /// <summary>For climbing a tree: whether rows were left.</summary>
    public bool IsLeft { get; set; }

    /// <summary>Whether other cores change the same places.</summary>
    public bool IsShared { get; internal init; }

    /// <summary>For the general form: the rows of each result, and the bytes of each that writes some.</summary>
    public CpuRows[] Results { get; internal init; } = [];

    public CpuBytes[] Written { get; internal init; } = [];

    /// <summary>For the general form: what is carried to the first row and, afterwards, what the last row leaves.</summary>
    public long[] Carried { get; internal init; } = [];

    internal Array[] Columns { get; }

    /// <summary>Where rows go that are facts of a growing table, which takes them a batch at a time.</summary>
    internal Grown.Claimer? Into { get; private init; }

    /// <summary>Rows of a growing fact, which are written into what a claimer keeps.</summary>
    internal CpuRows(Grown.Claimer into)
    {
        (Into, kinds, Columns) = (into, "", new Array[into.Columns]);
        into.Begin(this);
    }

    /// <summary>Says where the next rows go, and for how many there is room there.</summary>
    internal void GoOn(Array[] columns, int count, int size)
    {
        columns.CopyTo(Columns, 0);
        (Count, Size) = (count, size);
    }

    /// <summary>How many rows there are.</summary>
    public int Count { get; set; }

    /// <summary>How many rows there is room for.</summary>
    public int Size { get; private set; }

    public int[] Narrow(int column) => (int[])Columns[column];

    public long[] Wide(int column) => (long[])Columns[column];

    /// <summary>Whether a row that is there twice counts once.</summary>
    internal bool IsSet { get; init; }

    /// <summary>
    /// What is kept of rows with the same words in all columns but the last one, as <see cref="Parallel.Produce"/> numbers it, or zero. Where
    /// the rows turn out to have different words, they are kept as they are from then on.
    /// </summary>
    internal int Folds { get; set; }

    /// <summary>How many rows were put together with others, which a rule made all the same.</summary>
    internal long Folded { get; private set; }

    /// <summary>The room for rows that are folded: what the second cache holds with room to spare.</summary>
    internal const int FoldingRoom = 4096;

    /// <summary>For rows that were to be folded and are not: how many there may be.</summary>
    internal int Expected { private get; init; }

    // Rows that are folded are kept at the start of the columns, one for each key that has been met, and are found by a table of their
    // places that stays from one fold to the next. So each row is looked at once. Rows from kept on are new.
    int[]? places;
    int mask, kept;
    long fed, decidedAt;
    int decidedKept;

    /// <summary>For rows that are folded: how many the core may give it in all.</summary>
    internal int All { private get; init; }

    /// <summary>Puts the new rows together with those that have the same words.</summary>
    void Fold()
    {
        if (Count != kept) Choose(new Folding());
    }

    /// <summary>Something that is done with the columns whose words say which rows go together, and with the number that is folded.</summary>
    interface IOverColumns
    {
        void Run<TKey, TValue>(CpuRows rows, TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue;
    }

    /// <summary>Does it with the types of these columns.</summary>
    /// <remarks>
    /// Which columns are keys and what is done with the last is chosen once, not for each row: a look at the type of a column for each row took
    /// about 18 ns a row, some four times what all else takes where the groups are few.
    /// </remarks>
    void Choose<TWork>(TWork work) where TWork : struct, IOverColumns
    {
        if (Folds == Parallel.Produce.Once) Choose(work, new NoValue(), Columns.Length);
        else if (Columns[^1] is long[] wide)
        {
            if (Folds == Parallel.Produce.Summed) Choose(work, new SumOfWide(wide), Columns.Length - 1);
            else if (Folds == Parallel.Produce.Smallest) Choose(work, new LeastOfWide(wide), Columns.Length - 1);
            else Choose(work, new MostOfWide(wide), Columns.Length - 1);
        }
        else
        {
            var narrow = (int[])Columns[^1];
            if (Folds == Parallel.Produce.Smallest) Choose(work, new LeastOfNarrow(narrow), Columns.Length - 1);
            else Choose(work, new MostOfNarrow(narrow), Columns.Length - 1);
        }
    }

    void Choose<TWork, TValue>(TWork work, TValue value, int keys) where TWork : struct, IOverColumns where TValue : struct, IFoldedValue
    {
        if (keys == 1 && Columns[0] is int[] key) work.Run(this, new OneNarrowKey(key), value);
        else if (keys == 1) work.Run(this, new OneWideKey((long[])Columns[0]), value);
        else if (keys == 2 && Columns[0] is int[] first && Columns[1] is int[] second) work.Run(this, new TwoNarrowKeys(first, second), value);
        else work.Run(this, new AnyKeys(Columns, keys), value);
    }

    readonly struct Folding : IOverColumns
    {
        public void Run<TKey, TValue>(CpuRows rows, TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue => rows.FoldWith(key, value);
    }

    void FoldWith<TKey, TValue>(TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue
    {
        // At most half of the places are taken, as many rows as the columns have room for.
        var wanted = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(2 * Math.Max(Size, Count)));
        if (places is null || mask + 1 < wanted)
        {
            if (places is not null) arrays?.Return(places);
            (places, mask) = (arrays?.Rent<int>(wanted) ?? new int[wanted], wanted - 1);
            Array.Fill(places, -1, 0, wanted);
            for (var i = 0; i < kept; i++)
            {
                var at = Place(key.Hash(i));
                while (places[at] >= 0) at = (at + 1) & mask;
                places[at] = i;
            }
        }

        var (table, last, end) = (places, mask, kept);
        for (var i = kept; i < Count; i++)
        {
            var at = Place(key.Hash(i));
            int found;
            while ((found = table[at]) >= 0 && !key.Same(found, i)) at = (at + 1) & last;
            if (found >= 0)
            {
                value.Add(found, i);
                continue;
            }

            table[at] = end;
            if (end != i)
            {
                key.Move(end, i);
                value.Move(end, i);
            }

            end++;
        }

        (fed, Folded) = (fed + Count - kept, Folded + Count - end);
        kept = Count = end;

        int Place(uint hash) => (int)(hash ^ hash >> 15) & mask;
    }

    /// <summary>Folds the rows that are left, after which no more come.</summary>
    internal void FoldRest()
    {
        Fold();
        ReturnPlaces();
    }

    /// <summary>Stops folding, and leaves the rows as they are.</summary>
    void EndFolding()
    {
        Folds = 0;
        ReturnPlaces();
    }

    void ReturnPlaces()
    {
        if (places is not null) arrays?.Return(places);
        places = null;
    }

    /// <summary>
    /// Where several cores have folded rows, a key may be among those of each. So one core folds all rows of each range of keys into the first
    /// row of each key, and then the others are left out: no key is left more than once, the rows stay in the order in which their keys came,
    /// which what comes after may rely on, and it gets as many rows as there are keys. Few rows are not worth it, and rows that a core has
    /// stopped folding stay as they are.
    /// </summary>
    internal static CpuRows[] Together(CpuRows[] parts, Workers workers)
    {
        var full = parts.Where(p => p.Count > 0).ToArray();
        var all = full.Sum(p => (long)p.Count);
        if (full.Length < 2 || all <= FoldingRoom || all > Array.MaxLength || full.Any(p => p.Folds == 0)) return parts;
        var cores = full.Length;
        var arrays = full[0].arrays;
        var one = new CpuRows(full[0].kinds, arrays, (int)all) { Folds = full[0].Folds };
        var begins = new int[cores + 1];
        for (var i = 0; i < cores; i++) begins[i + 1] = begins[i] + full[i].Count;
        workers.Each(cores, i =>
        {
            for (var c = 0; c < one.Columns.Length; c++) Array.Copy(full[i].Columns[c], 0, one.Columns[c], begins[i], full[i].Count);
        });
        one.Count = (int)all;
        foreach (var part in parts)
        {
            one.Folded += part.Folded;
            foreach (var column in part.Columns) arrays?.Return(column);
        }

        one.FoldApart(cores, workers);
        return [one];
    }

    /// <summary>Folds all rows with the same words into the first of them, on several cores, and leaves out the others.</summary>
    void FoldApart(int cores, Workers workers)
    {
        var rows = Count;
        // The range of each row, then the rows of each range in their order, and whether a row has gone into another.
        var range = arrays?.Rent<int>(rows) ?? new int[rows];
        var listed = arrays?.Rent<int>(rows) ?? new int[rows];
        var gone = new bool[rows];
        var places = new int[cores, cores];
        workers.Each(cores, chunk =>
        {
            var (from, to) = (Workers.FirstOf(chunk, cores, rows), Workers.FirstOf(chunk + 1, cores, rows));
            Choose(new Ranging(range, from, to, cores));
            for (var i = from; i < to; i++) places[chunk, range[i]]++;
        });
        var begins = new int[cores + 1];
        var next = 0;
        for (var r = 0; r < cores; r++)
        {
            begins[r] = next;
            for (var chunk = 0; chunk < cores; chunk++) (places[chunk, r], next) = (next, next + places[chunk, r]);
        }

        begins[cores] = next;
        workers.Each(cores, chunk =>
        {
            for (var i = Workers.FirstOf(chunk, cores, rows); i < Workers.FirstOf(chunk + 1, cores, rows); i++) listed[places[chunk, range[i]]++] = i;
        });
        workers.Each(cores, r => Choose(new Merging(listed, begins[r], begins[r + 1], gone)));

        // What is left, in its order.
        var left = new long[cores];
        workers.Each(cores, chunk =>
        {
            for (var i = Workers.FirstOf(chunk, cores, rows); i < Workers.FirstOf(chunk + 1, cores, rows); i++) left[chunk] += gone[i] ? 0 : 1;
        });
        var kept = (int)Workers.Accumulate(left);
        for (var c = 0; c < Columns.Length; c++)
        {
            if (Columns[c] is int[] narrow) Columns[c] = Left(narrow);
            else Columns[c] = Left((long[])Columns[c]);
        }

        arrays?.Return(range);
        arrays?.Return(listed);
        (Folded, Count) = (Folded + rows - kept, kept);

        T[] Left<T>(T[] column) where T : unmanaged
        {
            var into = arrays?.Rent<T>(Math.Max(kept, First)) ?? new T[Math.Max(kept, First)];
            workers.Each(cores, chunk =>
            {
                var at = (int)left[chunk];
                for (var i = Workers.FirstOf(chunk, cores, rows); i < Workers.FirstOf(chunk + 1, cores, rows); i++)
                    if (!gone[i]) into[at++] = column[i];
            });
            arrays?.Return(column);
            return into;
        }
    }

    // Another product than the one that finds the place in a table, so that the keys of one range do not crowd there.
    readonly struct Ranging(int[] range, int from, int to, int ranges) : IOverColumns
    {
        public void Run<TKey, TValue>(CpuRows rows, TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue
        {
            for (var i = from; i < to; i++) range[i] = (int)((ulong)(key.Hash(i) * 0x85EBCA6Bu) * (ulong)ranges >> 32);
        }
    }

    readonly struct Merging(int[] listed, int from, int to, bool[] gone) : IOverColumns
    {
        public void Run<TKey, TValue>(CpuRows rows, TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue
        {
            var length = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(2 * (to - from), 2));
            var table = rows.arrays?.Rent<int>(length) ?? new int[length];
            Array.Fill(table, -1, 0, length);
            var last = length - 1;
            for (var n = from; n < to; n++)
            {
                var i = listed[n];
                var hash = key.Hash(i);
                var at = (int)(hash ^ hash >> 15) & last;
                int found;
                while ((found = table[at]) >= 0 && !key.Same(found, i)) at = (at + 1) & last;
                if (found >= 0)
                {
                    value.Add(found, i);
                    gone[i] = true;
                }
                else table[at] = i;
            }

            rows.arrays?.Return(table);
        }
    }

    /// <summary>The columns whose words say which rows go together.</summary>
    interface IFoldedKey
    {
        uint Hash(int row);

        bool Same(int one, int other);

        void Move(int to, int from);
    }

    /// <summary>The number that is added to, or the smallest or largest of which is kept, if there is one.</summary>
    interface IFoldedValue
    {
        void Add(int into, int row);

        void Move(int to, int from);
    }

    readonly struct OneNarrowKey(int[] column) : IFoldedKey
    {
        public uint Hash(int row) => CpuColumns.Hash(0, column[row]);

        public bool Same(int one, int other) => column[one] == column[other];

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct OneWideKey(long[] column) : IFoldedKey
    {
        public uint Hash(int row) => CpuColumns.Hash(CpuColumns.Hash(0, (int)column[row]), (int)(column[row] >> 32));

        public bool Same(int one, int other) => column[one] == column[other];

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct TwoNarrowKeys(int[] first, int[] second) : IFoldedKey
    {
        public uint Hash(int row) => CpuColumns.Hash(CpuColumns.Hash(0, first[row]), second[row]);

        public bool Same(int one, int other) => first[one] == first[other] && second[one] == second[other];

        public void Move(int to, int from) => (first[to], second[to]) = (first[from], second[from]);
    }

    readonly struct AnyKeys(Array[] columns, int keys) : IFoldedKey
    {
        public uint Hash(int row)
        {
            var hash = 0u;
            for (var c = 0; c < keys; c++) hash = columns[c] is int[] narrow ? CpuColumns.Hash(hash, narrow[row]) : CpuColumns.Hash(CpuColumns.Hash(hash, (int)((long[])columns[c])[row]), (int)(((long[])columns[c])[row] >> 32));
            return hash;
        }

        public bool Same(int one, int other)
        {
            for (var c = 0; c < keys; c++)
                if (columns[c] is int[] narrow ? narrow[one] != narrow[other] : ((long[])columns[c])[one] != ((long[])columns[c])[other]) return false;
            return true;
        }

        public void Move(int to, int from)
        {
            for (var c = 0; c < keys; c++) Array.Copy(columns[c], from, columns[c], to, 1);
        }
    }

    readonly struct NoValue : IFoldedValue
    {
        public void Add(int into, int row) { }

        public void Move(int to, int from) { }
    }

    readonly struct SumOfWide(long[] column) : IFoldedValue
    {
        public void Add(int into, int row) => column[into] = unchecked(column[into] + column[row]);

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct LeastOfWide(long[] column) : IFoldedValue
    {
        public void Add(int into, int row) => column[into] = Math.Min(column[into], column[row]);

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct MostOfWide(long[] column) : IFoldedValue
    {
        public void Add(int into, int row) => column[into] = Math.Max(column[into], column[row]);

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct LeastOfNarrow(int[] column) : IFoldedValue
    {
        public void Add(int into, int row) => column[into] = Math.Min(column[into], column[row]);

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct MostOfNarrow(int[] column) : IFoldedValue
    {
        public void Add(int into, int row) => column[into] = Math.Max(column[into], column[row]);

        public void Move(int to, int from) => column[to] = column[from];
    }

    /// <summary>From how many rows on it is worth looking for some that are there twice, and how many there may be until the next look.</summary>
    int many = int.MaxValue, nextLook = int.MaxValue;

    internal int LookTwice { init => many = nextLook = value; }

    /// <summary>
    /// Leaves out rows that are there already. Where few are, it takes longer until the next look, so that all looks together
    /// see each row about once.
    /// </summary>
    void LeaveOut()
    {
        var slots = arrays?.Rent<int>(4 * Size) ?? new int[4 * Size];
        var mask = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)(2 * Size)) - 1;
        Array.Fill(slots, -1, 0, mask + 1);
        var kept = 0;
        for (var i = 0; i < Count; i++)
        {
            var hash = 0u;
            foreach (var column in Columns) hash = column is int[] narrow ? CpuColumns.Hash(hash, narrow[i]) : CpuColumns.Hash(CpuColumns.Hash(hash, (int)((long[])column)[i]), (int)(((long[])column)[i] >> 32));
            var at = (int)(hash ^ hash >> 15) & mask;
            while (slots[at] >= 0 && !IsSame(slots[at], i)) at = (at + 1) & mask;
            if (slots[at] >= 0) continue;
            slots[at] = kept;
            if (kept != i)
                foreach (var column in Columns)
                {
                    if (column is int[] narrow) narrow[kept] = narrow[i];
                    else ((long[])column)[kept] = ((long[])column)[i];
                }

            kept++;
        }

        arrays?.Return(slots);
        nextLook = kept > Size / 2 ? 8 * Size : many;
        Count = kept;

        bool IsSame(int a, int b)
        {
            foreach (var column in Columns)
                if (column is int[] narrow ? narrow[a] != narrow[b] : ((long[])column)[a] != ((long[])column)[b])
                    return false;
            return true;
        }
    }

    /// <summary>Makes room for more rows after it is full, and keeps those there are. Afterwards <see cref="Count"/> says how many that is.</summary>
    public void Grow() => Grow(Size);

    /// <summary>The same when it has only so many rows, but no room for as many as a kernel makes at once.</summary>
    /// <param name="more">How many that are, if it is more than a vector has.</param>
    public void Grow(int made, int more = 0)
    {
        Count = made;
        if (Into is { } claimer)
        {
            claimer.Take(this, more);
            return;
        }

        if (IsSet && Folds == 0 && Size >= nextLook) LeaveOut();
        if (Folds != 0)
        {
            // Rows of few keys stay in the room that there is, and where more than half of it stays full there is more. Whether to go on is
            // decided on the first stretch, and again each time the room is to grow, on the rows since the last time: of s rows of one of g
            // keys alike about s * s / 2g meet a key that was there, so as many as s * s / All or fewer say that there are about half as many
            // keys as the core has rows, or more. Then a table puts little together. So rows whose keys stop repeating, as those in the
            // order of time may, cost one more growth at most. Rows whose keys begin to repeat later are not folded after all, which is what
            // every row was before there was folding.
            var isFirst = fed == 0;
            Fold();
            if (isFirst || Count > Size / 2)
            {
                var since = fed - decidedAt;
                // Where a row gives many, a core is given more than it was said to be: at least as many as it has had are still to come.
                if ((since - (Count - decidedKept)) * Math.Max(All, 2 * fed) <= since * since) EndFolding();
                (decidedAt, decidedKept) = (fed, Count);
            }
        }

        if (Count <= Size / 2 && Count <= Size - more) return;
        var larger = Math.Max(Math.Max(checked(2 * Size), checked(Count + more)), Folds != 0 ? 0 : Expected);
        for (var i = 0; i < Columns.Length; i++)
        {
            Array column = kinds[i] == 'w' ? arrays?.Rent<long>(larger) ?? new long[larger] : arrays?.Rent<int>(larger) ?? new int[larger];
            Array.Copy(Columns[i], column, Count);
            arrays?.Return(Columns[i]);
            Columns[i] = column;
        }

        Size = larger;
    }
}

/// <summary>The columns of a run, by number.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CpuColumns
{
    readonly Array?[] columns;
    readonly int[] counts;

    /// <summary>The facts that the current repeat produces, by number.</summary>
    internal Dictionary<int, GrownTable> Grown { get; } = [];

    /// <summary>What decides which facts of the current repeat are next, if anything does.</summary>
    internal BestFirst? Choice { get; set; }

    /// <summary>How many rows each <see cref="Parallel.Chain"/> has, by its heads.</summary>
    internal Dictionary<int, int> Chained { get; } = [];

    /// <summary>Adds a word to the hash of a key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static uint Hash(uint hash, int word) => (hash ^ (uint)word) * 0x9E3779B1u;

    /// <summary>Where the list of a hash begins, among a power of two of them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Slot(uint hash, int length) => (int)((hash ^ (hash >> 15)) & (uint)(length - 1));

    /// <summary>The bucket of a hash among any number of them.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Bucket(uint hash, int buckets) => (int)((hash ^ (hash >> 15)) % (uint)Math.Max(buckets, 1));

    /// <summary>How the rows of each column of starts are found by a key.</summary>
    internal Dictionary<int, KeyIndex> Indexes { get; } = [];

    public KeyIndex Index(int start) => Indexes[start];

    /// <summary>Where the rows of each place of a lookup begin.</summary>
    public KeyStarts Starts(int start) => new(Narrow(start), Indexes[start].Slots);

    /// <summary>As many numbers as a vector has, from bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static Vector<int> Widen(byte[] column, int row)
    {
        if (Vector<int>.Count == 8)
        {
            var words = Vector128.WidenLower(Vector128.CreateScalarUnsafe(BinaryPrimitives.ReadUInt64LittleEndian(column.AsSpan(row, 8))).AsByte());
            return Vector256.Create(Vector128.WidenLower(words), Vector128.WidenUpper(words)).AsInt32().AsVector();
        }

        Span<int> all = stackalloc int[Vector<int>.Count];
        for (var i = 0; i < all.Length; i++) all[i] = column[row + i];
        return new(all);
    }

    /// <summary>Makes a word at least as large as another.</summary>
    public static void Raise(ref int place, uint word, bool isShared)
    {
        if (!isShared) place = (int)word;
        else for (var held = Volatile.Read(ref place); word > (uint)held && Interlocked.CompareExchange(ref place, (int)word, held) is var now && now != held;) held = now;
    }

    /// <summary>Makes a word at most as large as another.</summary>
    public static void Lower(ref int place, uint word, bool isShared)
    {
        if (!isShared) place = (int)word;
        else for (var held = Volatile.Read(ref place); word < (uint)held && Interlocked.CompareExchange(ref place, (int)word, held) is var now && now != held;) held = now;
    }

    /// <summary>What is wrong with the rules, if a kernel found something.</summary>
    public string? Problem { get; set; }

    /// <summary>Puts a value of zero or more in a place that has none. False if there is another one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Claim(ref int place, int value, bool isShared)
    {
        var held = place;
        if (held < 0 && isShared) held = Interlocked.CompareExchange(ref place, value, held);
        else if (held < 0) place = value;
        return held < 0 || held == value;
    }

    /// <summary>
    /// Whether this core is the first at a place, and must fill it and then set it to one. If not, it has waited until the
    /// first one had.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Begin(ref int isThere, bool isShared)
    {
        const int Taken = 2;
        if (!isShared) return isThere == 0;
        if (Volatile.Read(ref isThere) == 0 && Interlocked.CompareExchange(ref isThere, Taken, 0) == 0) return true;
        while (Volatile.Read(ref isThere) == Taken) Thread.SpinWait(1);
        return false;
    }

    /// <summary>Whether a row is one of the few that are picked as if at random.</summary>
    public static bool IsSampled(int row)
    {
        var mixed = (uint)row;
        mixed = (mixed ^ (mixed >> 16)) * 0x85EBCA6Bu;
        mixed = (mixed ^ (mixed >> 13)) * 0xC2B2AE35u;
        return ((mixed ^ (mixed >> 16)) & 31) == 0;
    }

    /// <summary>A number that is negative until another core has written it, or if that takes too long, or without a row.</summary>
    public static int Await(int[] column, int row)
    {
        if (row < 0) return -1;
        var spin = new SpinWait();
        for (var i = 0; i < 256 && Volatile.Read(ref column[row]) < 0; i++) spin.SpinOnce();
        return Volatile.Read(ref column[row]);
    }

    internal CpuColumns(int count, int[] counts) => (columns, this.counts) = (new Array?[count], counts);

    /// <summary>The same columns but for some, which are its own.</summary>
    internal CpuColumns With(params ReadOnlySpan<(int Column, Array Array)> own)
    {
        var other = new CpuColumns(columns.Length, counts);
        columns.CopyTo(other.columns, 0);
        foreach (var (column, array) in own) other.columns[column] = array;
        return other;
    }

    internal Array? this[int column]
    {
        get => columns[column];
        set => columns[column] = value;
    }

    internal int Length => columns.Length;

    /// <summary>How many rows a table has.</summary>
    public int Rows(int count) => counts[count];

    /// <summary>Whether a set that is still growing has a member, by the words of its key and of the member.</summary>
    public bool Has(int fact, params ReadOnlySpan<int> words) => Grown.TryGetValue(fact, out var table) && table.Has(words);

    public int[] Narrow(int column) => (int[])columns[column]!;

    public long[] Wide(int column) => (long[])columns[column]!;

    public byte[] Bytes(int column) => (byte[])columns[column]!;

    /// <summary>What to go on with once everything that is so from the start is marked, as each core found it.</summary>
    internal IReadOnlyList<CpuSpread> Frontier { get; set; } = [];

    /// <summary>Whether a row has its bit. One that does not exist has none.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasBit(int[] bits, int row) => (uint)(row >> 5) < (uint)bits.Length && (Volatile.Read(ref bits[row >> 5]) >> row & 1) != 0;

    /// <summary>
    /// A value of a row that may not exist, because rules may compute what they later drop. Such a value is zero.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T At<T>(T[] column, int row) where T : struct => (uint)row < (uint)column.Length ? column[row] : default;
}

/// <summary>The starts of the places of a lookup, however its keys are found.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct KeyStarts(int[] starts, int[]? slots)
{
    /// <summary>The numbers that the starts are read from, if keys are not in a table.</summary>
    public int[] Numbers => starts;

    /// <summary>
    /// Where the rows of a place begin, which is the next number where they end. In a table a place is twice the row of its key, or -1, so that
    /// the rows of a place are the row itself or none, and nothing is read to know which.
    /// </summary>
    public int this[int at]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => slots is null ? starts[at] : (at + 1) >> 1;
    }
}

/// <summary>Finds the rows with a key. The rows of each place are next to each other.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct KeyIndex
{
    // Four fields, so that the runtime keeps each in a register of its own in a kernel's loop.
    readonly uint least;
    readonly ulong second, shape;

    /// <summary>Whether keys are found in one table of keys and rows.</summary>
    public bool IsTable => slots is not null;

    /// <param name="least">The smallest first word of a key.</param>
    /// <param name="leastSecond">The smallest second one.</param>
    /// <param name="seconds">How many numbers there are from that to the largest.</param>
    /// <param name="places">How many places there are.</param>
    /// <param name="shift">
    /// How many numbers there are for each row, as a power of two. The last one is the row. If each key has a place of its own, there is no
    /// other. Otherwise keys are found by their hash, and the words of the row's key come first, so that other keys at the same place are
    /// passed over without looking anywhere else.
    /// </param>
    public KeyIndex(uint least, uint leastSecond, uint seconds, int places, int shift) =>
        (this.least, second, shape) = (least, leastSecond | (ulong)seconds << 32, (uint)places | (ulong)(uint)shift << 32);

    uint leastSecond => (uint)second;

    uint seconds => (uint)(second >> 32);

    int places => (int)shape;

    int shift => (int)(shape >> 32);

    // Keys of one word of which no two rows have the same are found in one table of keys and rows, half of it empty: each is in the first
    // place from that of its hash on that had none when it came, and a row of -1 marks what is still empty. So a look reads one place of
    // memory where lists read two, the start and the list. The rows of a table are then not read again: the rows of a place are the numbers
    // of rows themselves.
    readonly int[]? slots;

    internal int[]? Slots => slots;

    KeyIndex(int[] slots, int places) : this(0, 0, 0, places, 1) => this.slots = slots;

    /// <summary>One table for keys of one word that no two rows share, in the members of a lookup, or null if two rows do.</summary>
    /// <param name="slots">Two numbers for each slot, all -1.</param>
    internal static KeyIndex? Table(int[] slots, int places, int[] word, int[]? left, int rows, Workers workers)
    {
        var index = new KeyIndex(slots, places);
        var isShared = false;
        workers.For(rows, (_, from, to) =>
        {
            ref var first = ref Unsafe.As<int, long>(ref MemoryMarshal.GetArrayDataReference(slots));
            for (var i = from; i < to && !Volatile.Read(ref isShared); i++)
            {
                if (left is not null && left[i] < 0) continue;
                var (key, entry) = (word[i], (uint)word[i] | (long)i << 32);
                for (var slot = index.PlaceOf(CpuColumns.Hash(0, key)); ; slot = slot + 1 == places ? 0 : slot + 1)
                {
                    var seen = Interlocked.CompareExchange(ref Unsafe.Add(ref first, slot), entry, -1L);
                    if (seen == -1L) break;
                    if ((int)seen == key)
                    {
                        Volatile.Write(ref isShared, true);
                        break;
                    }
                }
            }
        });
        return isShared ? null : index;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int Find(int word)
    {
        ref var first = ref Unsafe.As<int, long>(ref MemoryMarshal.GetArrayDataReference(slots!));
        for (var slot = PlaceOf(CpuColumns.Hash(0, word)); ; slot = slot + 1 == places ? 0 : slot + 1)
        {
            // A slot holds the key below and the row above, which is -1 where the slot is empty. Rows are below 2^29.
            var entry = Unsafe.Add(ref first, slot);
            if (entry < 0) return -1;
            if ((int)entry == word) return (int)(entry >> 32) * 2;
        }
    }
    /// <summary>The shift for keys of so many words that are found by their hash.</summary>
    internal static int ShiftFor(int words) => 32 - BitOperations.LeadingZeroCount((uint)words);

    /// <summary>The place of a hash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int PlaceOf(uint hash) => (int)((ulong)hash * (uint)places >> 32);

    /// <summary>The place of a key. If each has its own, one that no row has gets the place after all, which has no rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word) => slots is not null ? Find(word) : shift > 0 ? PlaceOf(CpuColumns.Hash(0, word)) : (int)Math.Min((uint)word - least, (uint)places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word, int second)
    {
        if (shift > 0) return PlaceOf(CpuColumns.Hash(CpuColumns.Hash(0, word), second));
        var last = (uint)second - leastSecond;
        return last < seconds ? (int)Math.Min((ulong)((uint)word - least) * seconds + last, (ulong)places) : places;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word, int second, int third) => PlaceOf(CpuColumns.Hash(CpuColumns.Hash(CpuColumns.Hash(0, word), second), third));

    public int Place(params ReadOnlySpan<int> words)
    {
        var hash = 0u;
        foreach (var word in words) hash = CpuColumns.Hash(hash, word);
        return PlaceOf(hash);
    }

    /// <summary>
    /// Whether what looks read is more than the last cache holds. Only then is asking ahead for it worth the keys being computed twice: on a
    /// Ryzen 7 7800X3D, 10 M looks among 10 M keys took a fifth less so, and among 1 M keys no less.
    /// </summary>
    public bool IsFar(int[] starts, int[] members) => sizeof(int) * ((long)starts.Length + members.Length) > Sorting.LastCache;

    /// <summary>
    /// Asks the cache for what a look for a key reads first: its slot of a table, or where the rows of its place begin. A kernel asks this for
    /// some rows ahead of those that it works on, so that the processor waits for memory for many rows at once (Chen, Ailamaki, Gibbons and
    /// Mowry, "Improving Hash Join Performance through Prefetching", ICDE 2004).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ask(int[] starts, int word)
    {
        if (slots is not null) Fetch(slots, 2 * PlaceOf(CpuColumns.Hash(0, word)));
        else Fetch(starts, Place(word));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ask(int[] starts, int word, int second) => Fetch(starts, Place(word, second));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ask(int[] starts, int word, int second, int third) => Fetch(starts, Place(word, second, third));

    public void Ask(int[] starts, params ReadOnlySpan<int> words) => Fetch(starts, Place(words));

    /// <summary>Asks for where the rows of a place are, by where they begin, which was asked for before. A slot of a table holds its row.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AskMembers(int[] starts, int[] members, int word)
    {
        if (slots is null) FetchMembers(members, starts[Place(word)]);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AskMembers(int[] starts, int[] members, int word, int second) => FetchMembers(members, starts[Place(word, second)]);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AskMembers(int[] starts, int[] members, int word, int second, int third) => FetchMembers(members, starts[Place(word, second, third)]);

    public void AskMembers(int[] starts, int[] members, params ReadOnlySpan<int> words) => FetchMembers(members, starts[Place(words)]);

    // What is asked for ahead may be past the end, which asking does not mind.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe void Fetch(int[] numbers, int at)
    {
        if (Sse.IsSupported) Sse.Prefetch0(Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(numbers), at)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    unsafe void FetchMembers(int[] members, int at)
    {
        if (Sse.IsSupported) Sse.Prefetch0(Unsafe.AsPointer(ref At(members, at)));
    }

    // Where a row is among the members comes from the starts, so it is always one of them.

    /// <summary>The numbers of the row that is somewhere among the rows of all places.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    ref int At(int[] members, int at) => ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(members), (nint)(uint)at << shift);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int[] members, int at) => slots is null ? Unsafe.Add(ref At(members, at), (1 << shift) - 1) : at;

    /// <summary>Two numbers that are next to each other, read at once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Pair(ref int first) => Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<int, byte>(ref first));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong Pair(int first, int second) => BitConverter.IsLittleEndian ? (uint)first | (ulong)(uint)second << 32 : (uint)second | (ulong)(uint)first << 32;

    /// <summary>Whether the row there has a key, if it is at the place of that key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int[] members, int at, int word) => shift == 0 || slots is not null || At(members, at) == word;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int[] members, int at, int word, int second) => shift == 0 || Pair(ref At(members, at)) == Pair(word, second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int[] members, int at, int word, int second, int third) => Pair(ref At(members, at)) == Pair(word, second) && Unsafe.Add(ref At(members, at), 2) == third;

    public bool Has(int[] members, int at, params ReadOnlySpan<int> words) => members.AsSpan(at << shift, words.Length).SequenceEqual(words);

    // Where each list is in the order of the words of keys, those of one key are next to each other.

    /// <summary>The first row from start to before end whose key is not before the one given.</summary>
    public int First(int[] members, int start, int end, params ReadOnlySpan<int> words) => shift == 0 ? start : Search(members, start, end, words, pastEqual: false);

    /// <summary>The first one whose key comes after it.</summary>
    public int After(int[] members, int start, int end, params ReadOnlySpan<int> words) => shift == 0 ? end : Search(members, start, end, words, pastEqual: true);

    int Search(int[] members, int start, int end, ReadOnlySpan<int> words, bool pastEqual)
    {
        while (start < end)
        {
            var middle = (int)((uint)(start + end) >> 1);
            var order = 0;
            for (var i = 0; i < words.Length && order == 0; i++) order = ((uint)Unsafe.Add(ref At(members, middle), i)).CompareTo((uint)words[i]);
            if (order < 0 || (pastEqual && order == 0)) start = middle + 1;
            else end = middle;
        }

        return start;
    }
}
