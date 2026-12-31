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

    /// <summary>Rows that are in these columns already.</summary>
    CpuRows(string kinds, Array[] columns, Arrays? arrays)
    {
        (this.kinds, this.arrays, Columns) = (kinds, arrays, columns);
        Size = columns.Length == 0 ? 0 : columns.Min(c => c.Length);
    }

    /// <summary>For facts that spread: what is still to go on with.</summary>
    public CpuSpread Spread { get; internal init; } = null!;

    /// <summary>For climbing a tree: how many rows of its way a core remembers at once.</summary>
    public int Remembered { get; internal init; } = 1 << 10;

    /// <summary>
    /// For a tree where every row comes after its parent, or every row before it: which way to go over the rows once. If not
    /// all are like that, zero.
    /// </summary>
    public int Direction { get; internal init; }

    /// <summary>For a climb from the leaves: rows get what they begin with.</summary>
    public bool IsFirst { get; internal init; }

    /// <summary>For a climb: all rows are done, and what is only in their marks or words goes to its columns.</summary>
    public bool IsLast { get; internal init; }

    /// <summary>Whether other cores change the same places.</summary>
    public bool IsShared { get; internal init; }

    /// <summary>For the general form: the rows of each result, and the bytes of each that writes some. Where nothing else is said, these rows are the only result.</summary>
    public CpuRows[] Results { get => field ??= [this]; internal init; }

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

    /// <summary>Adds the one row that a kernel has put so many rows together into.</summary>
    public void AddTotal(long total, long made, params ReadOnlySpan<long> key)
    {
        if (Count == Size) Grow();
        Folded += made - 1;
        for (var c = 0; c < key.Length; c++) Narrow(c)[Count] = unchecked((int)key[c]);
        if (Columns[^1] is long[] wide) wide[Count] = total;
        else Narrow(Columns.Length - 1)[Count] = (int)total;
        Count++;
    }

    /// <summary>A value of a row in a column, whichever kind that is.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put(int[] column, int row, long value) => column[row] = unchecked((int)value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Put(long[] column, int row, long value) => column[row] = value;

    /// <summary>That a kernel put so many matches together with another one of the same row.</summary>
    public void AddMore(long matches) => Folded += matches;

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

    /// <summary>What the cores that make the rows of the same result have seen of its keys together, if there are several.</summary>
    internal SeenTogether? Seen { private get; init; }

    /// <summary>Whether it has shown its rows there.</summary>
    internal bool IsShown { get; set; }

    /// <summary>How many rows tell on which side of half as many keys as rows the keys of so many rows are, see <see cref="CountKeys"/>.</summary>
    internal static long SampleOf(int rows) => PairsAtBorder * (long)Math.Ceiling(Math.Sqrt(rows));

    /// <summary>A copy of the rows that there are, for others to look at.</summary>
    internal CpuRows Copy()
    {
        var copies = new Array[kinds.Length];
        for (var c = 0; c < copies.Length; c++)
        {
            copies[c] = kinds[c] == 'w' ? arrays?.Rent<long>(Count) ?? new long[Count] : arrays?.Rent<int>(Count) ?? new int[Count];
            Array.Copy(Columns[c], copies[c], Count);
        }

        return new(kinds, copies, arrays) { Folds = Folds, Count = Count };
    }

    /// <summary>Gives back what a copy has.</summary>
    internal void GiveBack()
    {
        foreach (var column in Columns) arrays?.Return(column);
    }

    /// <summary>How many keys there are among so many rows, by some of them that cores have shown.</summary>
    internal static long CountShown(CpuRows[] shown, int rows, Workers workers)
    {
        var begins = new int[shown.Length + 1];
        for (var i = 0; i < shown.Length; i++) begins[i + 1] = begins[i] + shown[i].Count;
        return CountKeys(shown, begins, shown[0].Folds, workers);
    }

    /// <summary>
    /// How many keys a core folds in a table that stays in a cache, its own or its share of the one that all have: each takes its row and up to four
    /// places. And there have to be fewer than half as many keys as the core has rows, or it puts little together.
    /// </summary>
    long MostToFold => Math.Min(MostInCache, All / 2);

    long MostInCache => Sorting.OwnCache / (4 * sizeof(int) + kinds.Sum(k => k == 'w' ? sizeof(long) : sizeof(int)));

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
        else if (Columns[^1] is long[] wide) Choose<TWork, long, ulong>(work, wide);
        else Choose<TWork, int, uint>(work, (int[])Columns[^1]);
    }

    // The last type is the same number without a sign.
    void Choose<TWork, T, TUnsigned>(TWork work, T[] column) where TWork : struct, IOverColumns where T : struct, INumber<T> where TUnsigned : struct, INumber<TUnsigned>
    {
        var keys = Columns.Length - 1;
        switch (Folds)
        {
            case Parallel.Produce.Summed: Choose(work, new LastColumn<T, Added<T>>(column), keys); break;
            case Parallel.Produce.Smallest: Choose(work, new LastColumn<T, Least<T>>(column), keys); break;
            case Parallel.Produce.Largest: Choose(work, new LastColumn<T, Most<T>>(column), keys); break;
            case Parallel.Produce.SmallestUnsigned: Choose(work, new LastColumn<TUnsigned, Least<TUnsigned>>(Unsafe.As<TUnsigned[]>(column)), keys); break;
            default: Choose(work, new LastColumn<TUnsigned, Most<TUnsigned>>(Unsafe.As<TUnsigned[]>(column)), keys); break;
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
        // A total of all rows, or of long runs of rows with the same key, needs no table: the new ones become one. Where keys differ, that is seen at once.
        if (Count - kept > 1 && key.AreSame(kept, Count))
        {
            value.AddAll(kept, Count);
            var others = Count - kept - 1;
            (fed, Folded, Count) = (fed + others, Folded + others, kept + 1);
        }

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

    /// <summary>For rows that a core has stopped folding: what was kept of those with the same key.</summary>
    int stoppedFolds;

    /// <summary>Stops folding, and leaves the rows as they are.</summary>
    void EndFolding()
    {
        (stoppedFolds, Folds) = (Folds, 0);
        ReturnPlaces();
    }

    void ReturnPlaces()
    {
        if (places is not null) arrays?.Return(places);
        places = null;
    }

    /// <summary>The most parts that rows are put apart into: more places than these are more than a core's write buffers take.</summary>
    const int MostApart = 64;

    /// <summary>How many rows are put apart at once: where they go fits the nearest cache of a core, beside the lines that it writes to.</summary>
    const int Block = 2048;

    /// <summary>How many times the square root of the rows the sample has by which keys are counted.</summary>
    const int PairsAtBorder = 8;

    /// <summary>
    /// Where several cores have folded rows, a key may be among those of each, and where a core has stopped folding, among its rows as often as a
    /// rule made it. So all rows are put apart by a hash of their key, into parts that a core folds each in a table of its own, each key into its
    /// first row. No key is left more than once, the rows stay in the order in which their keys came first, which what comes after may rely on,
    /// and it gets as many rows as there are keys. Few rows are not worth it. Where a core has stopped folding, this is done only if a sample of
    /// all rows says that there are half as many keys as rows or fewer: a core cannot see that in its own rows, since keys in a sequence repeat
    /// none of them until it has come to its end, which may be longer than the rows of a core.
    /// </summary>
    internal static CpuRows[] Together(CpuRows[] parts, Workers workers)
    {
        var full = parts.Where(p => p.Count > 0).ToArray();
        var all = full.Sum(p => (long)p.Count);
        var isStopped = full.Any(p => p.Folds == 0);
        if (all <= FoldingRoom || all > Array.MaxLength || full.Length < 2 && !isStopped) return parts;
        var rows = (int)all;
        var (arrays, kinds) = (full[0].arrays, full[0].kinds);
        var folds = full[0].Folds != 0 ? full[0].Folds : full[0].stoppedFolds;
        var begins = new int[full.Length + 1];
        for (var i = 0; i < full.Length; i++) begins[i + 1] = begins[i] + full[i].Count;
        long keys = rows;
        if (isStopped)
        {
            keys = CountKeys(full, begins, folds, workers);
            if (2 * keys > rows) return parts;
        }

        // One core folds all in one table, in place: each further pass over the rows takes as long as folding them, and parts are only for
        // cores to have their own.
        if (full.Length == 1)
        {
            var (only, left1) = (full[0], new int[1]);
            only.Folds = folds;
            only.Choose(new FoldingPart(null, 0, rows, (int)Math.Min(keys * 5 / 4 + 16, rows), left1, 0));
            (only.Count, only.Folded) = (left1[0], only.Folded + rows - left1[0]);
            return parts;
        }

        // As many parts as let each part's table and rows stay in the second cache of the core that folds it, and no fewer than there are cores.
        // A key takes its row, the row's place among all, and up to four places of the table.
        var width = 5 * sizeof(int) + kinds.Sum(k => k == 'w' ? sizeof(long) : sizeof(int));
        var wanted = (int)Math.Clamp(keys * width / Sorting.SecondCache + 1, Math.Min(workers.Count, MostApart), MostApart);
        var bits = BitOperations.Log2(BitOperations.RoundUpToPowerOf2((uint)wanted));
        var ranges = 1 << bits;

        // The rows of each part one after another, in their order. How many each core has for each part is counted first. Then each goes over its rows
        // in blocks: where those of a block go is worked out once for all columns, and stays in the core's nearest cache until they are there. The part
        // of a row is found twice, which costs less than an array as long as all rows that keeps it.
        // There are a few pieces for each core, so that none waits long for one that is slow.
        var ofPiece = Math.Max(rows / (4 * workers.Count), 8 * Block);
        var pieces = new List<(CpuRows Part, int From, int To, int Begin)>();
        for (var i = 0; i < full.Length; i++)
        {
            full[i].Folds = folds;
            for (var from = 0L; from < full[i].Count; from += ofPiece) pieces.Add((full[i], (int)from, (int)Math.Min(from + ofPiece, full[i].Count), begins[i]));
        }

        var counts = new int[pieces.Count][];
        workers.Each(pieces.Count, chunk =>
        {
            var (part, first, end, _) = pieces[chunk];
            var (mine, block) = (counts[chunk] = new int[ranges], new int[Block]);
            for (var from = first; from < end; from += Block) part.Choose(new Ranging(block, from, Math.Min(Block, end - from), bits, mine));
        });
        var starts = new int[ranges + 1];
        var next = 0;
        for (var r = 0; r < ranges; r++)
        {
            starts[r] = next;
            for (var chunk = 0; chunk < counts.Length; chunk++) (counts[chunk][r], next) = (next, next + counts[chunk][r]);
        }

        starts[ranges] = next;
        var listed = arrays?.Rent<int>(rows) ?? new int[rows];
        var apart = new Array[kinds.Length];
        for (var c = 0; c < kinds.Length; c++) apart[c] = kinds[c] == 'w' ? arrays?.Rent<long>(rows) ?? new long[rows] : arrays?.Rent<int>(rows) ?? new int[rows];
        workers.Each(pieces.Count, chunk =>
        {
            var (part, first, end, begin) = pieces[chunk];
            var (mine, block) = (counts[chunk], new int[Block]);
            for (var from = first; from < end; from += Block)
            {
                var length = Math.Min(Block, end - from);
                part.Choose(new Ranging(block, from, length, bits, null));
                for (var i = 0; i < length; i++) listed[block[i] = mine[block[i]]++] = begin + from + i;
                for (var c = 0; c < apart.Length; c++)
                {
                    if (apart[c] is long[] wide) Scatter((long[])part.Columns[c], wide, block, from, length);
                    else Scatter((int[])part.Columns[c], (int[])apart[c], block, from, length);
                }
            }
        });
        foreach (var part in parts)
            foreach (var column in part.Columns)
                arrays?.Return(column);

        static void Scatter<T>(T[] from, T[] into, int[] places, int first, int count)
        {
            var rows = from.AsSpan(first, count);
            var to = places.AsSpan(0, count);
            for (var i = 0; i < rows.Length; i++) into[to[i]] = rows[i];
        }

        var kept = new int[ranges];
        var each = (int)Math.Min(keys / ranges * 5 / 4 + 16, rows);
        var view = new CpuRows(kinds, apart, arrays) { Folds = folds };
        workers.Each(ranges, r => view.Choose(new FoldingPart(listed, starts[r], starts[r + 1], each, kept, r)));

        // What is left goes back into the order in which it came. Each core does that for a stretch of the rows: it sets a bit for each row that
        // was the first of its key, and how many bits come before one is its place. The rows of each part are in their order, so those of a
        // stretch are next to each other there, and a stretch has words of bits of its own.
        var chunks = workers.Count;
        var words = (rows + 63) / 64;
        var firsts = arrays?.Rent<long>(words) ?? new long[words];
        var earlier = arrays?.Rent<int>(words) ?? new int[words];
        var spans = new (int From, int To)[chunks][];
        var before = new long[chunks];
        workers.Each(chunks, chunk =>
        {
            var (from, to) = (BorderOf(chunk), BorderOf(chunk + 1));
            var mine = spans[chunk] = new (int, int)[ranges];
            Array.Clear(firsts, from / 64, (to + 63) / 64 - from / 64);
            for (var r = 0; r < ranges; r++)
            {
                var held = listed.AsSpan(starts[r], kept[r]);
                var (first, end) = (FirstFrom(held, from), FirstFrom(held, to));
                mine[r] = (starts[r] + first, starts[r] + end);
                foreach (var row in held[first..end]) firsts[row >> 6] |= 1L << row;
            }

            var count = 0;
            for (var w = from / 64; w < (to + 63) / 64; w++) (earlier[w], count) = (count, count + BitOperations.PopCount((ulong)firsts[w]));
            before[chunk] = count;
        });
        var left = (int)Workers.Accumulate(before);
        workers.Each(chunks, chunk =>
        {
            var begin = (int)before[chunk];
            foreach (var (from, to) in spans[chunk])
                for (var j = from; j < to; j++)
                {
                    var row = listed[j];
                    listed[j] = begin + earlier[row >> 6] + BitOperations.PopCount((ulong)(firsts[row >> 6] & ((1L << row) - 1)));
                }
        });
        arrays?.Return(firsts);
        arrays?.Return(earlier);
        var columns = new Array[kinds.Length];
        for (var c = 0; c < kinds.Length; c++) columns[c] = kinds[c] == 'w' ? Ordered<long>(c) : Ordered<int>(c);
        arrays?.Return(listed);
        return [new(kinds, columns, arrays) { Folds = folds, Count = left, Folded = parts.Sum(p => p.Folded) + rows - left }];

        // No word of bits is of two cores.
        int BorderOf(int chunk) => chunk == chunks ? rows : Workers.FirstOf(chunk, chunks, rows) & ~63;

        static int FirstFrom(ReadOnlySpan<int> rising, int least)
        {
            var (low, high) = (0, rising.Length);
            while (low < high)
            {
                var middle = (low + high) >>> 1;
                if (rising[middle] < least) low = middle + 1;
                else high = middle;
            }

            return low;
        }

        T[] Ordered<T>(int column) where T : unmanaged
        {
            var from = (T[])apart[column];
            var into = arrays?.Rent<T>(Math.Max(left, First)) ?? new T[Math.Max(left, First)];
            workers.Each(chunks, chunk =>
            {
                foreach (var (first, end) in spans[chunk])
                    for (var j = first; j < end; j++) into[listed[j]] = from[j];
            });
            arrays?.Return(from);
            return into;
        }
    }

    /// <summary>
    /// How many keys there may be among the rows of all parts, by how many of a sample are seen once and twice (Chao, 1984). Of s rows of one
    /// of g keys alike about s * s / 2g pairs meet, so at the border of rows / 2 keys a sample of <see cref="PairsAtBorder"/> times the
    /// square root of the rows meets the square of that many pairs, whatever the rows are: enough to tell which side of it the keys are, and
    /// a share of the rows that vanishes as they grow. One row of each stretch is taken, at a place in it as if by chance, so that no cycle in
    /// the keys falls in step with the sample. Keys that come unevenly often are more than this says.
    /// </summary>
    static long CountKeys(CpuRows[] full, int[] begins, int folds, Workers workers)
    {
        var rows = begins[^1];
        var sampled = (int)Math.Min(rows, PairsAtBorder * (long)Math.Ceiling(Math.Sqrt(rows)));
        var (arrays, kinds) = (full[0].arrays, full[0].kinds);
        var taken = arrays?.Rent<int>(sampled) ?? new int[sampled];
        var cores = workers.Count;
        workers.Each(cores, core =>
        {
            for (var i = Workers.FirstOf(core, cores, sampled); i < Workers.FirstOf(core + 1, cores, sampled); i++)
            {
                var (from, to) = (Workers.FirstOf(i, sampled, rows), Workers.FirstOf(i + 1, sampled, rows));
                var mixed = (uint)i * 0x85EBCA6Bu;
                mixed = (mixed ^ (mixed >> 13)) * 0xC2B2AE35u;
                taken[i] = from + (int)((ulong)(mixed ^ (mixed >> 16)) * (ulong)(to - from) >> 32);
            }
        });
        var columns = new Array[kinds.Length];
        for (var c = 0; c < kinds.Length; c++) columns[c] = kinds[c] == 'w' ? Taken<long>(c) : Taken<int>(c);
        var counted = new long[1];
        new CpuRows(kinds, columns, arrays) { Folds = folds }.Choose(new Counting(sampled, counted));
        foreach (var column in columns) arrays?.Return(column);
        arrays?.Return(taken);
        return counted[0];

        T[] Taken<T>(int column) where T : unmanaged
        {
            var into = arrays?.Rent<T>(sampled) ?? new T[sampled];
            workers.Each(cores, core =>
            {
                // The places rise, so each core goes over the parts once.
                var chunk = 0;
                for (var i = Workers.FirstOf(core, cores, sampled); i < Workers.FirstOf(core + 1, cores, sampled); i++)
                {
                    while (taken[i] >= begins[chunk + 1]) chunk++;
                    into[i] = ((T[])full[chunk].Columns[column])[taken[i] - begins[chunk]];
                }
            });
            return into;
        }
    }

    readonly struct Counting(int rows, long[] keys) : IOverColumns
    {
        public void Run<TKey, TValue>(CpuRows all, TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue
        {
            var length = (int)BitOperations.RoundUpToPowerOf2((uint)(2 * rows));
            var table = all.arrays?.Rent<int>(length) ?? new int[length];
            Array.Fill(table, -1, 0, length);
            var times = all.arrays?.Rent<int>(rows) ?? new int[rows];
            Array.Clear(times, 0, rows);
            var (last, different) = (length - 1, 0);
            for (var i = 0; i < rows; i++)
            {
                var hash = key.Hash(i);
                var at = (int)(hash ^ hash >> 15) & last;
                int found;
                while ((found = table[at]) >= 0 && !key.Same(found, i)) at = (at + 1) & last;
                if (found < 0) (table[at], found, different) = (i, i, different + 1);
                times[found]++;
            }

            var (once, twice) = (0L, 0L);
            for (var i = 0; i < rows; i++)
            {
                if (times[i] == 1) once++;
                else if (times[i] == 2) twice++;
            }

            keys[0] = different + once * once / (2 * twice + 1);
            all.arrays?.Return(table);
            all.arrays?.Return(times);
        }
    }

    // Another product than the one that finds the place in a table, so that the keys of one part do not crowd there.
    /// <summary>Finds the parts of some rows from one on, and either counts how many each part has or keeps the part of each row.</summary>
    readonly struct Ranging(int[] range, int first, int count, int bits, int[]? counts) : IOverColumns
    {
        public void Run<TKey, TValue>(CpuRows rows, TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue
        {
            if (counts is { } all)
                for (var i = 0; i < count; i++) all[PartOf(key.Hash(first + i))]++;
            else
                for (var i = 0; i < count; i++) range[i] = PartOf(key.Hash(first + i));
        }

        int PartOf(uint hash) => (int)((ulong)(hash * 0x85EBCA6Bu) >> (32 - bits));
    }

    /// <summary>Folds the rows of one part into the first of each key, which are moved to its beginning.</summary>
    readonly struct FoldingPart(int[]? listed, int from, int to, int expected, int[] kept, int part) : IOverColumns
    {
        public void Run<TKey, TValue>(CpuRows rows, TKey key, TValue value) where TKey : struct, IFoldedKey where TValue : struct, IFoldedValue
        {
            var length = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Max(2 * Math.Min(to - from, expected), 16));
            var table = rows.arrays?.Rent<int>(length) ?? new int[length];
            Array.Fill(table, -1, 0, length);
            var (last, end) = (length - 1, from);
            for (var i = from; i < to; i++)
            {
                var hash = key.Hash(i);
                var at = (int)(hash ^ hash >> 15) & last;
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
                    if (listed is not null) listed[end] = listed[i];
                }

                end++;
                if (2 * (end - from) <= last) continue;

                // There are more keys than were expected.
                rows.arrays?.Return(table);
                length *= 2;
                table = rows.arrays?.Rent<int>(length) ?? new int[length];
                Array.Fill(table, -1, 0, length);
                last = length - 1;
                for (var j = from; j < end; j++)
                {
                    var moved = key.Hash(j);
                    var place = (int)(moved ^ moved >> 15) & last;
                    while (table[place] >= 0) place = (place + 1) & last;
                    table[place] = j;
                }
            }

            kept[part] = end - from;
            rows.arrays?.Return(table);
        }
    }

    /// <summary>The columns whose words say which rows go together.</summary>
    interface IFoldedKey
    {
        uint Hash(int row);

        bool Same(int one, int other);

        /// <summary>Whether all rows from one to before another have the key of the first of them.</summary>
        bool AreSame(int from, int to);

        void Move(int to, int from);
    }

    /// <summary>The number that is added to, or the smallest or largest of which is kept, if there is one.</summary>
    interface IFoldedValue
    {
        void Add(int into, int row);

        /// <summary>Adds all rows from one to before another to the first of them.</summary>
        void AddAll(int from, int to);

        void Move(int to, int from);
    }

    /// <summary>What is done with two values, one at a time or as many as a vector has.</summary>
    interface ITogether<T> where T : struct
    {
        static abstract T Of(T one, T other);

        static abstract Vector<T> Of(Vector<T> one, Vector<T> other);
    }

    readonly struct Added<T> : ITogether<T> where T : struct, INumber<T>
    {
        public static T Of(T one, T other) => unchecked(one + other);

        public static Vector<T> Of(Vector<T> one, Vector<T> other) => one + other;
    }

    readonly struct Least<T> : ITogether<T> where T : struct, INumber<T>
    {
        public static T Of(T one, T other) => T.Min(one, other);

        public static Vector<T> Of(Vector<T> one, Vector<T> other) => Vector.Min(one, other);
    }

    readonly struct Most<T> : ITogether<T> where T : struct, INumber<T>
    {
        public static T Of(T one, T other) => T.Max(one, other);

        public static Vector<T> Of(Vector<T> one, Vector<T> other) => Vector.Max(one, other);
    }

    static void PutTogether<T, TTogether>(T[] column, int from, int to) where T : struct where TTogether : ITogether<T>
    {
        var values = column.AsSpan(from, to - from);
        var (all, i) = (column[from], 1);
        if (values.Length >= 2 * Vector<T>.Count)
        {
            var together = new Vector<T>(values);
            for (i = Vector<T>.Count; i <= values.Length - Vector<T>.Count; i += Vector<T>.Count) together = TTogether.Of(together, new Vector<T>(values[i..]));
            all = together[0];
            for (var j = 1; j < Vector<T>.Count; j++) all = TTogether.Of(all, together[j]);
        }

        for (; i < values.Length; i++) all = TTogether.Of(all, values[i]);
        values[0] = all;
    }

    static bool AreSame<T>(T[] column, int from, int to) where T : struct, IEquatable<T> => !column.AsSpan(from, to - from).ContainsAnyExcept(column[from]);

    readonly struct OneNarrowKey(int[] column) : IFoldedKey
    {
        public bool AreSame(int from, int to) => CpuRows.AreSame(column, from, to);

        public uint Hash(int row) => CpuColumns.Hash(0, column[row]);

        public bool Same(int one, int other) => column[one] == column[other];

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct OneWideKey(long[] column) : IFoldedKey
    {
        public bool AreSame(int from, int to) => CpuRows.AreSame(column, from, to);

        public uint Hash(int row) => CpuColumns.Hash(CpuColumns.Hash(0, (int)column[row]), (int)(column[row] >> 32));

        public bool Same(int one, int other) => column[one] == column[other];

        public void Move(int to, int from) => column[to] = column[from];
    }

    readonly struct TwoNarrowKeys(int[] first, int[] second) : IFoldedKey
    {
        public bool AreSame(int from, int to) => CpuRows.AreSame(first, from, to) && CpuRows.AreSame(second, from, to);

        public uint Hash(int row) => CpuColumns.Hash(CpuColumns.Hash(0, first[row]), second[row]);

        public bool Same(int one, int other) => first[one] == first[other] && second[one] == second[other];

        public void Move(int to, int from) => (first[to], second[to]) = (first[from], second[from]);
    }

    readonly struct AnyKeys(Array[] columns, int keys) : IFoldedKey
    {
        public bool AreSame(int from, int to)
        {
            for (var c = 0; c < keys; c++)
                if (!(columns[c] is int[] narrow ? CpuRows.AreSame(narrow, from, to) : CpuRows.AreSame((long[])columns[c], from, to))) return false;
            return true;
        }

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

        public void AddAll(int from, int to) { }

        public void Move(int to, int from) { }
    }

    /// <summary>The last column, of which rows with the same key become one.</summary>
    readonly struct LastColumn<T, TTogether>(T[] column) : IFoldedValue where T : struct where TTogether : ITogether<T>
    {
        public void AddAll(int from, int to) => PutTogether<T, TTogether>(column, from, to);

        public void Add(int into, int row) => column[into] = TTogether.Of(column[into], column[row]);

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
            // keys alike about s * (k + s / 2) / g meet a key that was there, if k were there before them. So as many as s * (2k + s) / All or fewer say that there are about half as many
            // keys as the core has rows, or more. Then a table puts little together. As many as s * (2k + s) / 2c say that there are more than the c for which a table stays in a cache. With
            // tables that did not, 10 M rows of 100,000 keys took 49 ms and not 22 on a processor with small caches, and stopping only after some time took 36 (2026-12-30). So rows whose keys stop repeating, as those in the
            // order of time may, cost one more growth at most. Rows whose keys begin to repeat after that are put together at the end
            // by Together, which looks at the rows of all cores.
            var isFirst = fed == 0;
            Fold();
            if (isFirst || Count > Size / 2)
            {
                var since = fed - decidedAt;
                // Where a row gives many, a core is given more than it was said to be: at least as many as it has had are still to come.
                if ((since - (Count - decidedKept)) * Math.Min(2 * MostInCache, Math.Max(All, 2 * fed)) <= since * (2 * decidedKept + since))
                {
                    // Others may have met what this core has not. While too few have shown their rows it goes on, which is not for long.
                    var keys = Seen?.Show(this) ?? long.MaxValue;
                    if (keys > MostToFold) EndFolding();
                }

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

    internal CpuBounds Bounds { get; init; } = CpuBounds.Usual;

    /// <summary>Asks a kernel that keeps a list for each row for the place of that list, and nothing else. A kernel that keeps none takes no notice.</summary>
    public KeptPlaces? Grouping { get; internal set; }

    /// <summary>The rows in the order in which the kernel at hand goes over them, if that is not their own.</summary>
    public int[]? Order { get; internal set; }

    /// <summary>The filters of lookups by their hash that can have one, by where their lists begin.</summary>
    internal Dictionary<int, KeyFilter> Filters { get; } = [];

    /// <summary>How many rows the kernel at hand goes over, on all cores.</summary>
    internal int Going { get; set; }

    /// <summary>Whether a filter would pay for a part of so many rows if they seldom find a key: making it costs a row of the lists about what it saves two that look.</summary>
    public bool MayFilter(int start, int rows) => rows >= Bounds.SampledRows && Filters.TryGetValue(start, out var filter) && Going >= 2L * filter.Rows;

    /// <summary>Whether so few of 256 rows that found a key are few enough for the filter, and it is there.</summary>
    public bool IsSeldom(int start, int found) => found < Bounds.SeldomFound && Filters[start].IsMade();

    /// <summary>
    /// Whether what looks read is more than the last cache holds. Only then is asking ahead for it worth the keys being computed twice: on a
    /// Ryzen 7 7800X3D, 10 M looks among 10 M keys took a fifth less so, and among 1 M keys no less.
    /// </summary>
    public bool IsFar(int[] starts, int[] members) => sizeof(int) * ((long)starts.Length + members.Length) > Bounds.NearBytes;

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

    /// <summary>Stores as many numbers below 256 as a vector has in bytes.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Narrow(Vector<int> numbers, byte[] column, int row)
    {
        if (Vector<int>.Count == 8)
        {
            var words = Vector256.Narrow(numbers.AsVector256().AsUInt32(), Vector256<uint>.Zero);
            BinaryPrimitives.WriteUInt64LittleEndian(column.AsSpan(row, 8), Vector256.Narrow(words, Vector256<ushort>.Zero).AsUInt64().ToScalar());
            return;
        }

        for (var i = 0; i < Vector<int>.Count; i++) column[row + i] = (byte)numbers[i];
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
        var other = new CpuColumns(columns.Length, counts) { Bounds = Bounds };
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

    /// <summary>How a row is marked as solved: with its state and two if that fits into a byte, and else with one.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte MarkOf(bool state) => state ? (byte)3 : (byte)2;

    /// <inheritdoc cref="MarkOf(bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte MarkOf(long state) => (ulong)state < 254 ? (byte)(state + 2) : (byte)1;

    /// <inheritdoc cref="MarkOf(bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static byte MarkOf(ulong state) => state < 254 ? (byte)(state + 2) : (byte)1;

    /// <inheritdoc cref="MarkOf(bool)"/>
    public static byte MarkOf(double state) => 1;

    /// <summary>Puts a state into its column.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Keep(ref int place, bool state) => place = state ? 1 : 0;

    /// <inheritdoc cref="Keep(ref int, bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Keep(ref int place, int state) => place = state;

    /// <inheritdoc cref="Keep(ref int, bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Keep(ref int place, uint state) => place = unchecked((int)state);

    /// <inheritdoc cref="Keep(ref int, bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Keep(ref int place, float state) => place = BitConverter.SingleToInt32Bits(state);

    /// <inheritdoc cref="Keep(ref int, bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Keep(ref long place, long state) => place = state;

    /// <inheritdoc cref="Keep(ref int, bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Keep(ref long place, ulong state) => place = unchecked((long)state);

    /// <inheritdoc cref="Keep(ref int, bool)"/>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void Keep(ref long place, double state) => place = BitConverter.DoubleToInt64Bits(state);

    /// <summary>
    /// What a column has at a place of a list that a loop goes along. The list itself says where such places begin and end, and the columns in its order have one for each, so there is nothing to check: with a check for each link, searches
    /// of a web graph took 8 % longer (2026-12-31).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static T InList<T>(T[] column, int at)
    {
        System.Diagnostics.Debug.Assert((uint)at < (uint)column.Length);
        return Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(column), at);
    }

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
    /// Where the rows of a place begin, which is the next number where they end. In a table a place is twice the slot of its key, or -1, so that
    /// the rows of a place are the slot itself or none, and nothing is read to know which.
    /// </summary>
    public int this[int at]
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => slots is null ? starts[at] : (at + 1) >> 1;
    }
}

/// <summary>A key of one word or of two, and how a slot of a table or a row of a list has it: its words come first, and the row is the last number.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IWords<T> where T : struct, IWords<T>
{
    /// <summary>How many numbers there are for each row: the words of its key and the row, and nothing between them, so that more rows fit in the caches.</summary>
    static abstract int Ints { get; }

    /// <summary>A key of two words, of which one that has only the first leaves out the other.</summary>
    static abstract T From(int word, int second);

    static abstract T Read(ref int first);

    uint Hash { get; }

    /// <summary>The hash by which a table has it.</summary>
    uint TableHash { get; }

    bool IsAt(ref int first);

    void Write(ref int first);
}

[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct OneWord(int word) : IWords<OneWord>
{
    public static int Ints => 2;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OneWord From(int word, int second) => new(word);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static OneWord Read(ref int first) => new(first);

    public uint Hash
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => CpuColumns.Hash(0, word);
    }

    public uint TableHash
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Hash;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAt(ref int first) => first == word;

    public void Write(ref int first) => first = word;
}

[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct TwoWords(int word, int second) : IWords<TwoWords>
{
    public static int Ints => 3;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TwoWords From(int word, int second) => new(word, second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static TwoWords Read(ref int first) => new(first, Unsafe.Add(ref first, 1));

    public uint Hash
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => CpuColumns.Hash(CpuColumns.Hash(0, word), second);
    }

    /// <summary>
    /// Both words at once, by the processor's own checksum where it has one, as Umbra and ClickHouse do. With slots of 12 bytes and not 16, 10 M looks among a million keys took 74 ms so and 85 with
    /// a product for each word.
    /// </summary>
    public uint TableHash
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => Sse42.X64.IsSupported ? (uint)Sse42.X64.Crc32(0x9E3779B9, KeyIndex.Pair(word, second)) * 0x9E3779B1u : (uint)(KeyIndex.Pair(word, second) * 0x9E3779B97F4A7C15 >> 32);
    }

    /// <summary>Both words are compared at once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsAt(ref int first) => KeyIndex.Pair(ref first) == KeyIndex.Pair(word, second);

    public void Write(ref int first) => (first, Unsafe.Add(ref first, 1)) = (word, second);
}

/// <summary>One way in which the rows with a key of one word or of two are found. A loop over rows that look for keys is compiled for each way.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public interface IKeys
{
    /// <summary>The place of a key. The rows with it are among those that begin there and end where those of the next place begin.</summary>
    int Place(int word);

    int Place(int word, int second);

    /// <summary>The same for the row that is so many after the first of a loop.</summary>
    int PlaceAt(int at, int word);

    int PlaceAt(int at, int word, int second);

    /// <summary>Whether no two rows have the same key.</summary>
    static abstract bool IsOne { get; }

    int Start(int place);

    /// <summary>The first to look at for a place, whose rows begin at start.</summary>
    int First(int place, int start);

    /// <summary>Whether there is still one to look at.</summary>
    bool IsBefore(int at, int end);

    int After(int at);

    /// <summary>Whether the one there has the key, and which row that is.</summary>
    bool Has(int at, int word);

    bool Has(int at, int word, int second);

    int Row(int at);

    /// <summary>Whether any row at the place of a key has it.</summary>
    bool HasAny(int place, int word);

    bool HasAny(int place, int word, int second);
}

/// <summary>Keys that are found by their hash: where the rows of each place begin, and then key and row of each.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly ref struct KeyLists<T> : IKeys where T : struct, IWords<T>
{
    public static bool IsOne => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word) => Place(word);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word, int second) => Place(word, second);

    readonly ref int starts;
    readonly ref int members;
    readonly uint places;

    internal KeyLists(int[] starts, int[] members, uint places)
    {
        this.starts = ref MemoryMarshal.GetArrayDataReference(starts);
        this.members = ref MemoryMarshal.GetArrayDataReference(members);
        this.places = places;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word) => Place(word, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word, int second) => (int)(KeyIndex.GroupOf(T.From(word, second), places) >> 32);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Start(int place) => Unsafe.Add(ref starts, (nint)(uint)place);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int First(int place, int start) => start;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBefore(int at, int end) => at < end;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int After(int at) => at + 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word) => Has(at, word, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word, int second) => T.From(word, second).IsAt(ref Unsafe.Add(ref members, (nint)(uint)at * T.Ints));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int at) => Unsafe.Add(ref members, ((nint)(uint)at + 1) * T.Ints - 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word) => HasAny(place, word, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word, int second)
    {
        for (var (at, end) = (Start(place), Start(place + 1)); at < end; at++)
            if (Has(at, word, second)) return true;
        return false;
    }
}

/// <summary>
/// The same with a filter, for rows that seldom find a key: 64 bits for each eight places, of which each key that is there sets two. So most keys that are not there cost one read of
/// little memory and no wrong guess. The bits say so apart from where rows begin, unlike those of Birler, Schmidt, Fent and Neumann (DaMoN 2024), so that lists without a filter stay as they are.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly ref struct KeyFiltered<T> : IKeys where T : struct, IWords<T>
{
    public static bool IsOne => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word) => Place(word);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word, int second) => Place(word, second);

    readonly ref int starts;
    readonly ref int members;
    readonly uint places;

    internal KeyFiltered(int[] starts, int[] members, uint places)
    {
        this.starts = ref MemoryMarshal.GetArrayDataReference(starts);
        this.members = ref MemoryMarshal.GetArrayDataReference(members);
        this.places = places;
    }

    /// <summary>How many numbers the lists of so many places have with the filter, which is behind key and row of each.</summary>
    internal static long NumbersFor(int places) => FilterAt(places) + 2 * ((places >> 3) + 1L);

    /// <summary>Where it begins: at a whole number of 64 bits.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static long FilterAt(long places) => places * T.Ints + 1 & ~1L;

    /// <summary>The two bits of a key, by what is left of its hash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static ulong BitsOf(ulong place) => 1UL << (int)((uint)place >> 26) | 1UL << (int)((uint)place >> 20 & 63);

    /// <summary>Writes the filter for the first so many rows of the lists.</summary>
    internal static void Make(int[] members, uint places, int rows)
    {
        var bits = MemoryMarshal.Cast<int, ulong>(members.AsSpan((int)FilterAt(places), 2 * (((int)places >> 3) + 1)));
        bits.Clear();
        for (var i = 0; i < rows; i++)
        {
            var place = KeyIndex.GroupOf(T.Read(ref members[i * T.Ints]), places);
            bits[(int)(place >> 35)] |= BitsOf(place);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word) => Place(word, 0);

    /// <summary>The place of a key, or -1 if it is surely not there.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word, int second)
    {
        var place = KeyIndex.GroupOf(T.From(word, second), places);
        var bits = BitsOf(place);
        var own = Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<int, byte>(ref Unsafe.Add(ref members, (nint)FilterAt(places) + 2 * (nint)(place >> 35))));
        return (own & bits) == bits ? (int)(place >> 32) : -1;
    }

    /// <summary>No rows are between the starts of -1 and of 0.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Start(int place) => Unsafe.Add(ref starts, (nint)(uint)(place & ~(place >> 31)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int First(int place, int start) => start;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBefore(int at, int end) => at < end;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int After(int at) => at + 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word) => Has(at, word, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word, int second) => T.From(word, second).IsAt(ref Unsafe.Add(ref members, (nint)(uint)at * T.Ints));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int at) => Unsafe.Add(ref members, ((nint)(uint)at + 1) * T.Ints - 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word) => HasAny(place, word, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word, int second)
    {
        for (var (at, end) = (Start(place), Start(place + 1)); at < end; at++)
            if (Has(at, word, second)) return true;
        return false;
    }
}

/// <summary>What a run asks a kernel that keeps a list for each row.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class KeptPlaces
{
    /// <summary>Where the place of the list of each row is written, or null if a run only wants to know whether the kernel keeps one.</summary>
    public int[]? Places { get; internal set; }

    /// <summary>Whether the kernel keeps one.</summary>
    public bool IsAsked { get; set; }
}

/// <summary>The filter of one lookup, which the first core makes that wants it. The others go on without it until it is there.</summary>
sealed class KeyFilter(int[] members, int places, int rows, bool isOfTwo)
{
    int state;

    public int Rows => rows;

    public bool IsMade()
    {
        if (Volatile.Read(ref state) == 2) return true;
        if (Interlocked.CompareExchange(ref state, 1, 0) != 0) return false;
        if (isOfTwo) KeyFiltered<TwoWords>.Make(members, (uint)places, rows);
        else KeyFiltered<OneWord>.Make(members, (uint)places, rows);
        Volatile.Write(ref state, 2);
        return true;
    }
}

/// <summary>Keys that each have a place of their own, by their number, or by their two numbers.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly ref struct KeyNumbers<T> : IKeys where T : struct, IWords<T>
{
    public static bool IsOne => false;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word) => Place(word);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word, int second) => Place(word, second);

    readonly ref int starts;
    readonly ref int members;

    // The smallest first word and how many places there are, and the smallest second word and how many numbers there are from that on.
    readonly ulong first, second;

    internal KeyNumbers(int[] starts, int[] members, ulong first, ulong second)
    {
        this.starts = ref MemoryMarshal.GetArrayDataReference(starts);
        this.members = ref MemoryMarshal.GetArrayDataReference(members);
        (this.first, this.second) = (first, second);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word) => Place(word, 0);

    /// <summary>One that no row has gets the place after all, which has no rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word, int second)
    {
        var (least, places) = ((uint)first, (uint)(first >> 32));
        if (T.Ints == 2) return (int)Math.Min((uint)word - least, places);
        var (last, seconds) = ((uint)second - (uint)this.second, (uint)(this.second >> 32));
        return last < seconds ? (int)Math.Min((ulong)((uint)word - least) * seconds + last, places) : (int)places;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Start(int place) => Unsafe.Add(ref starts, (nint)(uint)place);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int First(int place, int start) => start;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBefore(int at, int end) => at < end;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int After(int at) => at + 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word, int second) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int at) => Unsafe.Add(ref members, (nint)(uint)at);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word) => HasAny(place, word, 0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word, int second) => Start(place) < Start(place + 1);
}

/// <summary>
/// The places of the keys of so many rows in a <see cref="KeyTable{T}"/>, found before anything is done with them. A processor waits for more keys at once the less there is to do for each, but it guesses
/// twice for each row whether its key is there. So this pays where nearly all are: 10 M rows of which each finds one of a million took 55 ms so by hand and 70 in one loop, and 116 and 91 if only
/// every second does.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly ref struct KeysFound<T>(Span<int> places, KeyTable<T> table) : IKeys where T : struct, IWords<T>
{
    readonly ref int first = ref MemoryMarshal.GetReference(places);
    readonly ref int slots = ref table.Slots;

    public static bool IsOne => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word) => Unsafe.Add(ref first, at);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word, int second) => Unsafe.Add(ref first, at);

    public int Place(int word) => throw new NotSupportedException();

    public int Place(int word, int second) => throw new NotSupportedException();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Start(int place) => (place + 1) >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int First(int place, int start) => place >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBefore(int at, int end) => at >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int After(int at) => -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word, int second) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int at) => Unsafe.Add(ref slots, ((nint)(uint)at + 1) * T.Ints - 1);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word) => place >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word, int second) => place >= 0;
}

/// <summary>For how many rows places are found at once, and whether that pays.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class KeysFound
{
    /// <summary>What stays in the nearest cache.</summary>
    public const int Most = 1024;

    /// <summary>Whether at least 31 of 32 keys are there.</summary>
    public static bool IsOften(ReadOnlySpan<int> places)
    {
        var (left, i) = (0, 0);
        for (; i <= places.Length - Vector<int>.Count; i += Vector<int>.Count) left -= Vector.Sum(Vector.LessThan(new Vector<int>(places[i..]), Vector<int>.Zero));
        for (; i < places.Length; i++) left += places[i] >>> 31;
        return 32 * left <= places.Length;
    }
}

/// <summary>
/// The one table that keys are in when no two rows share one: groups of 16 slots with a byte for each, as Abseil's and Folly's tables have them. A loop has it in a local, and so
/// its two addresses in registers. The same loop that read them from arrays, tested each time whether there is a table and went over the rows found as a range
/// took 67 ms for 10 M rows among 100,000 keys on one core of a Ryzen 7 7800X3D, and 38 so, each written by hand.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly ref struct KeyTable<T> : IKeys where T : struct, IWords<T>
{
    public static bool IsOne => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word) => Place(word);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int PlaceAt(int at, int word, int second) => Place(word, second);

    readonly ref int first;
    readonly ref byte bytes;
    readonly uint groups;

    internal KeyTable(int[] slots, uint groups)
    {
        first = ref MemoryMarshal.GetArrayDataReference(slots);
        bytes = ref Unsafe.As<int, byte>(ref Unsafe.Add(ref first, (nint)groups * KeyIndex.GroupSlots * T.Ints));
        this.groups = groups;
    }

    /// <summary>The rows of a place begin at half of it, rounded up, so that none are there or one, which has the key and is the row. A loop takes that one without a range.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Start(int place) => (place + 1) >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int First(int place, int start) => place >> 1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsBefore(int at, int end) => at >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int After(int at) => -1;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int at, int word, int second) => true;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int at) => Unsafe.Add(ref first, ((nint)(uint)at + 1) * T.Ints - 1);

    /// <summary>The slots, for whoever has found places in them.</summary>
    internal ref int Slots => ref first;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word) => place >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool HasAny(int place, int word, int second) => place >= 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word) => Place(word, 0);

    /// <summary>
    /// Twice the slot of a key, or -1. What nearly every look needs is one look at a group, and at the first slot whose byte is the key's. That is short enough to be a part
    /// of each kernel's loop.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word, int second)
    {
        var key = T.From(word, second);
        var place = KeyIndex.SlotGroupOf(key, groups);
        var at = (nint)(place >> 32) * KeyIndex.GroupSlots;
        var own = Vector128.LoadUnsafe(ref bytes, (nuint)at);
        var alike = Vector128.Equals(own, Vector128.Create(KeyIndex.ByteOf(place))).ExtractMostSignificantBits();
        if (alike != 0)
        {
            var slot = at + BitOperations.TrailingZeroCount(alike);
            if (key.IsAt(ref Unsafe.Add(ref first, slot * T.Ints))) return (int)slot * 2;
        }
        else if (own.ExtractMostSignificantBits() != 0) return -1;
        return PlaceFurther(ref first, ref bytes, groups, word, second, place);
    }

    /// <summary>The same where another key has the same byte, or the group is full. It gets what it needs by value: a table whose address is taken stays in memory in each kernel's loop.</summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    static int PlaceFurther(ref int first, ref byte bytes, uint groups, int word, int second, ulong place)
    {
        var key = T.From(word, second);
        for (var group = (nint)(place >> 32); ; group = group + 1 == (nint)groups ? 0 : group + 1)
        {
            var own = Vector128.LoadUnsafe(ref bytes, (nuint)(group * KeyIndex.GroupSlots));
            for (var alike = Vector128.Equals(own, Vector128.Create(KeyIndex.ByteOf(place))).ExtractMostSignificantBits(); alike != 0; alike &= alike - 1)
            {
                var slot = group * KeyIndex.GroupSlots + BitOperations.TrailingZeroCount(alike);
                if (key.IsAt(ref Unsafe.Add(ref first, slot * T.Ints))) return (int)slot * 2;
            }

            if (own.ExtractMostSignificantBits() != 0) return -1;
        }
    }

    /// <summary>Asks the cache for the slot that a key may be in, whose group's bytes were asked for before.</summary>
    internal unsafe void Ask(T key)
    {
        var place = KeyIndex.SlotGroupOf(key, groups);
        var at = (nint)(place >> 32) * KeyIndex.GroupSlots;
        var alike = Vector128.Equals(Vector128.LoadUnsafe(ref bytes, (nuint)at), Vector128.Create(KeyIndex.ByteOf(place))).ExtractMostSignificantBits();
        if (alike != 0 && Sse.IsSupported) Sse.Prefetch0(Unsafe.AsPointer(ref Unsafe.Add(ref first, (at + BitOperations.TrailingZeroCount(alike)) * T.Ints)));
    }

    /// <summary>And before that for the bytes of its group.</summary>
    internal unsafe void AskGroup(T key)
    {
        if (Sse.IsSupported) Sse.Prefetch0(Unsafe.AsPointer(ref Unsafe.Add(ref bytes, (nint)(KeyIndex.SlotGroupOf(key, groups) >> 32) * KeyIndex.GroupSlots)));
    }

    /// <summary>How many numbers a table of so many groups has: those of each slot, and then a byte for each.</summary>
    internal static long NumbersFor(int groups) => ((long)KeyIndex.GroupSlots * T.Ints + KeyIndex.GroupSlots / 4) * groups;

    /// <summary>Puts rows into a table, or says that two of them share a key.</summary>
    /// <param name="slots">Room for so many groups.</param>
    /// <param name="left">Below zero for each row that is left out.</param>
    /// <param name="isAsked">Whether nobody needs more than to know that a key is there. Then one of the rows that share it is enough.</param>
    /// <param name="values">What is kept of each row in place of its number, or null.</param>
    internal static bool Fill(int[] slots, int groups, int[] word, int[]? second, int[]? left, int rows, bool isAsked, int[]? values, Workers workers)
    {
        // What the byte of a slot is while a core writes there.
        const byte Taken = 0xFF;
        const int GroupSlots = KeyIndex.GroupSlots;
        var (isShared, isAlone, ints) = (false, workers.PartsOf(rows) == 1, GroupSlots * T.Ints);
        workers.For(groups, (_, from, to) => slots.AsSpan(ints * groups + GroupSlots / 4 * from, GroupSlots / 4 * (to - from)).Fill(unchecked((int)0x80808080)));
        workers.For(rows, (_, from, to) =>
        {
            var table = new KeyTable<T>(slots, (uint)groups);
            for (var i = from; i < to && !Volatile.Read(ref isShared); i++)
            {
                if (left is not null && left[i] < 0) continue;
                var key = T.From(word[i], second is null ? 0 : second[i]);
                var place = KeyIndex.SlotGroupOf(key, (uint)groups);
                var (own, group) = (KeyIndex.ByteOf(place), (nint)(place >> 32));
                while (true)
                {
                    // Each row takes the first slot of a group that nobody has, and only after it has looked at all before that. So of two rows with the same key the second
                    // always finds the first, whichever cores they are on: a slot that another core has just taken says so until it is written, and then the group is looked at anew.
                    var there = Vector128.LoadUnsafe(ref table.bytes, (nuint)(group * GroupSlots));
                    if (!isAlone && Vector128.EqualsAny(there, Vector128.Create(Taken)))
                    {
                        Thread.SpinWait(1);
                        continue;
                    }

                    for (var alike = Vector128.Equals(there, Vector128.Create(own)).ExtractMostSignificantBits(); alike != 0; alike &= alike - 1)
                    {
                        if (!key.IsAt(ref Unsafe.Add(ref table.first, (group * GroupSlots + BitOperations.TrailingZeroCount(alike)) * T.Ints))) continue;
                        if (isAsked) goto Next;
                        Volatile.Write(ref isShared, true);
                    }

                    var free = there.ExtractMostSignificantBits();
                    if (free == 0)
                    {
                        group = group + 1 == groups ? 0 : group + 1;
                        continue;
                    }

                    var at = group * GroupSlots + BitOperations.TrailingZeroCount(free);
                    ref var taken = ref Unsafe.Add(ref table.bytes, at);
                    if (!isAlone && Interlocked.CompareExchange(ref taken, Taken, (byte)0x80) != 0x80) continue;
                    ref var slot = ref Unsafe.Add(ref table.first, at * T.Ints);
                    key.Write(ref slot);
                    Unsafe.Add(ref slot, T.Ints - 1) = values is null ? i : values[i];
                    Volatile.Write(ref taken, own);
                    break;
                }

                Next:;
            }
        });
        return !isShared;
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
    /// <param name="ints">
    /// How many numbers there are for each row. The last one is the row. If each key has a place of its own, there is no
    /// other. Otherwise keys are found by their hash, and the words of the row's key come first, so that other keys at the same place are
    /// passed over without looking anywhere else.
    /// </param>
    public KeyIndex(uint least, uint leastSecond, uint seconds, int places, int ints) =>
        (this.least, second, shape) = (least, leastSecond | (ulong)seconds << 32, (uint)places | (ulong)(uint)ints << 32);

    uint leastSecond => (uint)second;

    uint seconds => (uint)(second >> 32);

    int places => (int)shape;

    int ints => (int)(shape >> 32);

    // Keys of one word or two of which no two rows have the same are found in one table of keys and rows. It has groups of 16 slots, half of them empty, and a byte for each slot
    // with seven more bits of the hash, or 128 where it is empty. A look compares the 16 bytes of a group at once (Abseil's Swiss tables), so it mostly knows from one place of
    // memory that a key is not there, and otherwise where it is, and a processor that guesses ahead is rarely wrong: with keys as if by chance, slots that are looked at one after
    // another took up to three times as long. A key is in the first slot of its group that had none when it came, and in the next group if there was no such. The rows of a table are
    // not read again: the rows of a place are the numbers of rows themselves.
    readonly int[]? slots;

    internal int[]? Slots => slots;

    KeyIndex(int[] slots, int groups, int ints, bool hasValues) : this(hasValues ? 1u : 0, 0, 0, groups, ints) => this.slots = slots;

    /// <summary>Whether it is a table that has a value beside each key and not the row. Then finding places before anything is done with them does not pay, since nothing else is read.</summary>
    public bool HasValues => slots is not null && least != 0;

    /// <summary>How many slots there are for each group, and for how many rows there is one.</summary>
    internal const int GroupSlots = 16, GroupRows = 8;

    /// <summary>How many groups a table of so many rows has, and how many numbers.</summary>
    internal static int GroupsFor(int rows) => rows / GroupRows + 1;

    internal static long NumbersFor(int groups, int words) => words == 1 ? KeyTable<OneWord>.NumbersFor(groups) : KeyTable<TwoWords>.NumbersFor(groups);

    /// <summary>One table for keys of one word or two that no two rows share, in the members of a lookup, or null if two rows do.</summary>
    /// <param name="slots">Room for so many groups.</param>
    /// <param name="isAsked">Whether rows may share one, because it is only asked whether a key is there.</param>
    /// <param name="values">What is kept of each row in place of its number, or null.</param>
    internal static KeyIndex? Table(int[] slots, int groups, int[][] words, int[]? left, int rows, bool isAsked, int[]? values, Workers workers) =>
        words is [var word, var second]
            ? KeyTable<TwoWords>.Fill(slots, groups, word, second, left, rows, isAsked, values, workers) ? new KeyIndex(slots, groups, TwoWords.Ints, values is not null) : null
            : KeyTable<OneWord>.Fill(slots, groups, words[0], null, left, rows, isAsked, values, workers) ? new KeyIndex(slots, groups, OneWord.Ints, values is not null) : null;

    /// <summary>The group of a key in the upper half, and in the lower what is left of its hash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong GroupOf<T>(T key, uint groups) where T : struct, IWords<T> => (ulong)key.Hash * groups;

    /// <summary>The same for a table.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong SlotGroupOf<T>(T key, uint groups) where T : struct, IWords<T> => (ulong)key.TableHash * groups;

    /// <summary>The bits that come after those which say the group.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static byte ByteOf(ulong place) => (byte)((uint)place >> 25);

    /// <summary>Whether keys are found by their hash in lists.</summary>
    public bool IsHashed => slots is null && ints > 1;

    /// <summary>What finds keys that have no table.</summary>
    public KeyLists<T> AsLists<T>(int[] starts, int[] members) where T : struct, IWords<T> => new(starts, members, (uint)places);

    public KeyFiltered<T> AsFiltered<T>(int[] starts, int[] members) where T : struct, IWords<T> => new(starts, members, (uint)places);

    public KeyNumbers<T> AsNumbers<T>(int[] starts, int[] members) where T : struct, IWords<T> => new(starts, members, least | (ulong)(uint)places << 32, second);

    /// <summary>The table by itself, for a loop that has it in registers.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public KeyTable<T> AsTable<T>() where T : struct, IWords<T> => new(slots!, (uint)places);

    /// <summary>Whether any row has a key that is found by its hash in lists.</summary>
    public bool IsThere(int[] starts, int[] members, int word) => IsThere(starts, members, new OneWord(word));

    public bool IsThere(int[] starts, int[] members, int word, int second) => IsThere(starts, members, new TwoWords(word, second));

    bool IsThere<T>(int[] starts, int[] members, T key) where T : struct, IWords<T>
    {
        var place = PlaceOf(key.Hash);
        for (var at = starts[place]; at < starts[place + 1]; at++)
            if (key.IsAt(ref members[at * T.Ints])) return true;
        return false;
    }

    /// <summary>How many numbers a row has whose key of so many words is found by its hash.</summary>
    internal static int IntsFor(int words) => words + 1;

    /// <summary>The place of a hash.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int PlaceOf(uint hash) => (int)((ulong)hash * (uint)places >> 32);

    /// <summary>The place of a key. If each has its own, one that no row has gets the place after all, which has no rows.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word) => slots is not null ? AsTable<OneWord>().Place(word) : ints > 1 ? PlaceOf(CpuColumns.Hash(0, word)) : (int)Math.Min((uint)word - least, (uint)places);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Place(int word, int second)
    {
        if (slots is not null) return AsTable<TwoWords>().Place(word, second);
        if (ints > 1) return PlaceOf(CpuColumns.Hash(CpuColumns.Hash(0, word), second));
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
    /// Asks the cache for what a look for a key reads first: its slot of a table, or where the rows of its place begin. A kernel asks this for
    /// some rows ahead of those that it works on, so that the processor waits for memory for many rows at once (Chen, Ailamaki, Gibbons and
    /// Mowry, "Improving Hash Join Performance through Prefetching", ICDE 2004).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ask(int[] starts, int word)
    {
        if (slots is not null) AsTable<OneWord>().AskGroup(new(word));
        else Fetch(starts, Place(word));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ask(int[] starts, int word, int second)
    {
        if (slots is not null) AsTable<TwoWords>().AskGroup(new(word, second));
        else Fetch(starts, Place(word, second));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Ask(int[] starts, int word, int second, int third) => Fetch(starts, Place(word, second, third));

    public void Ask(int[] starts, params ReadOnlySpan<int> words) => Fetch(starts, Place(words));

    /// <summary>Asks for where the rows of a place are, by where they begin, which was asked for before, or for the slot of a table by the bytes of its group.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AskMembers(int[] starts, int[] members, int word)
    {
        if (slots is null) FetchMembers(members, starts[Place(word)]);
        else AsTable<OneWord>().Ask(new(word));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AskMembers(int[] starts, int[] members, int word, int second)
    {
        if (slots is null) FetchMembers(members, starts[Place(word, second)]);
        else AsTable<TwoWords>().Ask(new(word, second));
    }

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
    ref int At(int[] members, int at) => ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(members), (nint)(uint)at * ints);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Row(int[] members, int at) => Unsafe.Add(ref At(slots ?? members, at), ints - 1);

    /// <summary>Two numbers that are next to each other, read at once.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Pair(ref int first) => Unsafe.ReadUnaligned<ulong>(ref Unsafe.As<int, byte>(ref first));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static ulong Pair(int first, int second) => BitConverter.IsLittleEndian ? (uint)first | (ulong)(uint)second << 32 : (uint)second | (ulong)(uint)first << 32;

    /// <summary>Whether the row there has a key, if it is at the place of that key.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int[] members, int at, int word) => ints == 1 || slots is not null || At(members, at) == word;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int[] members, int at, int word, int second) => ints == 1 || slots is not null || Pair(ref At(members, at)) == Pair(word, second);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Has(int[] members, int at, int word, int second, int third) => Pair(ref At(members, at)) == Pair(word, second) && Unsafe.Add(ref At(members, at), 2) == third;

    public bool Has(int[] members, int at, params ReadOnlySpan<int> words) => members.AsSpan(at * ints, words.Length).SequenceEqual(words);

    /// <summary>Whether any row at the place of a key has it.</summary>
    public bool HasAny(KeyStarts starts, int[] members, int place, int word)
    {
        for (var (at, end) = (starts[place], starts[place + 1]); at < end; at++)
            if (Has(members, at, word)) return true;
        return false;
    }

    public bool HasAny(KeyStarts starts, int[] members, int place, int word, int second)
    {
        for (var (at, end) = (starts[place], starts[place + 1]); at < end; at++)
            if (Has(members, at, word, second)) return true;
        return false;
    }

    public bool HasAny(KeyStarts starts, int[] members, int place, int word, int second, int third)
    {
        for (var (at, end) = (starts[place], starts[place + 1]); at < end; at++)
            if (Has(members, at, word, second, third)) return true;
        return false;
    }

    public bool HasAny(KeyStarts starts, int[] members, int place, params ReadOnlySpan<int> words)
    {
        for (var (at, end) = (starts[place], starts[place + 1]); at < end; at++)
            if (Has(members, at, words)) return true;
        return false;
    }

    // Where each list is in the order of the words of keys, those of one key are next to each other.

    /// <summary>The first row from start to before end whose key is not before the one given.</summary>
    public int First(int[] members, int start, int end, params ReadOnlySpan<int> words) => ints == 1 ? start : Search(members, start, end, words, pastEqual: false);

    /// <summary>The first one whose key comes after it.</summary>
    public int After(int[] members, int start, int end, params ReadOnlySpan<int> words) => ints == 1 ? end : Search(members, start, end, words, pastEqual: true);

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
