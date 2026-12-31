using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>
/// What one core still has to go on with while facts spread. A fact is one bit for each row that could have it. A core
/// that sets a bit goes on with whatever waits for it, so each fact is gone on with once.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CpuSpread
{
    int[] waiting = [];

    int count;

    // Whether what is found goes somewhere else than to what waits here, or more is asked of it, and whether what is gone on with comes from elsewhere. Every row that spreads asks
    // for this, a million times in a run of a millisecond, so it is one question each and not one for each of the ways.
    bool goesElsewhere, comesFromElsewhere;

    /// <summary>How many facts are waiting, each as two numbers: which fact it is, and the row.</summary>
    internal int Count => count;

    internal Span<int> Waiting => waiting.AsSpan(0, 2 * count);

    /// <summary>Whether other cores set bits at the same time.</summary>
    internal bool IsShared { get; set; }

    /// <summary>Whether rows only get their bit, and nobody goes on with them from here.</summary>
    internal bool OnlyMarks { get; init => (field, goesElsewhere) = (value, goesElsewhere | value); }

    /// <summary>How many rows to look at before giving the rest to others.</summary>
    public int Left { get; set; }

    internal void Add(ReadOnlySpan<int> facts)
    {
        var needed = 2 * count + facts.Length;
        if (needed > waiting.Length) Array.Resize(ref waiting, Math.Max(needed, 2 * waiting.Length));
        facts.CopyTo(waiting.AsSpan(2 * count));
        count += facts.Length / 2;
    }

    /// <summary>What to go on with, in place of what is found. That then waits for the next round.</summary>
    internal ArraySegment<int> Given { get; set => (field, comesFromElsewhere) = (value, comesFromElsewhere | value.Array is not null); }

    /// <summary>Gives it something else to go on with.</summary>
    internal void Give(ArraySegment<int> facts) => (Given, taken) = (facts, 0);

    /// <summary>For searches from many starts: what each begins with, by its parameter and the row in it, and the word of its value.</summary>
    internal List<(long Key, uint Word)> Starts { get; } = [];

    /// <summary>Says that the search of a parameter begins with a row.</summary>
    public void Start(int parameter, int row, uint word) => Starts.Add(((long)parameter << 32 | (uint)row, word));

    /// <summary>Where the rows are noted that get a bit, if anyone wants to know.</summary>
    internal List<int>? Touched { get; init => (field, goesElsewhere) = (value, goesElsewhere | value is not null); }

    /// <summary>For facts with values that several cores go on with at once: what this one still has to, the best first.</summary>
    internal BestTogether.Core? Order { get; init => (field, goesElsewhere, comesFromElsewhere) = (value, goesElsewhere | value is not null, comesFromElsewhere | value is not null); }

    /// <summary>For facts with values that one core goes on with in order: what waits.</summary>
    internal MonotoneQueue? Queue { get; init => (field, goesElsewhere, comesFromElsewhere) = (value, goesElsewhere | value is not null, comesFromElsewhere | value is not null); }

    /// <summary>Says, before the first is taken, where the lists of what waits for a fact begin, and that a column is read in their order.</summary>
    public void GoesAlong(int fact, int[] starts, int[] column) => (Queue?.Next ?? Order?.Next)?.GoesAlong(fact, starts, column);

    /// <summary>The same for columns of other kinds, which are not asked for ahead.</summary>
    public void GoesAlong(int fact, int[] starts, Array column)
    {
    }

    int taken;

    /// <summary>Takes the next of what was given, or the fact that was found last.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool Take(out int fact, out int row)
    {
        if (comesFromElsewhere) return TakeElsewhere(out fact, out row);
        var (at, held) = (2 * count - 2, waiting);
        if ((uint)(at + 1) >= (uint)held.Length)
        {
            fact = row = 0;
            return false;
        }

        (fact, row, count) = (held[at], held[at + 1], count - 1);
        return true;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    bool TakeElsewhere(out int fact, out int row)
    {
        if (Order is { } order)
        {
            order.Looked = int.MaxValue - Left;
            return order.Take(out fact, out row);
        }

        if (Queue is not null) return Queue.Take(out fact, out row);

        var isLeft = taken < Given.Count;
        (fact, row) = isLeft ? (Given.Array![Given.Offset + taken], Given.Array[Given.Offset + taken + 1]) : (0, 0);
        taken += 2;
        return isLeft;
    }

    /// <summary>Says that a row has a fact.</summary>
    /// <param name="fact">The number of the fact, or -1 if nothing waits for it.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Reach(int[] bits, int rows, int fact, int row)
    {
        if ((uint)row >= (uint)rows) return;
        ref var word = ref bits[row >> 5];
        var bit = 1 << row;
        if ((Volatile.Read(ref word) & bit) != 0) return;
        if (!IsShared) word |= bit;
        else if ((Interlocked.Or(ref word, bit) & bit) != 0) return;
        var (at, held) = (2 * count, waiting);
        if (goesElsewhere || fact < 0 || (uint)(at + 1) >= (uint)held.Length)
        {
            NoteElse(fact, row);
            return;
        }

        (held[at], held[at + 1], count) = (fact, row, count + 1);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void NoteElse(int fact, int row)
    {
        Touched?.Add(row);
        if (!OnlyMarks) Wait(fact, row, 0);
    }

    /// <summary>Gives a row a value if it is smaller than what the row has. Most are not, so nothing else is asked where this is called.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Lower(int[] bits, int rows, int fact, int row, int[] words, uint word)
    {
        if ((uint)row >= (uint)rows) return;
        System.Diagnostics.Debug.Assert(row < words.Length);
        var held = (uint)Volatile.Read(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(words), row));
        if (word < held && isPlain && fact >= 0) Better(fact, row, words, word, held, isSmallest: true);
        else if (word < held || held == uint.MaxValue) Smaller(bits, fact, row, words, word);
    }

    /// <summary>The same if it is larger.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Raise(int[] bits, int rows, int fact, int row, int[] words, uint word)
    {
        if ((uint)row >= (uint)rows) return;
        System.Diagnostics.Debug.Assert(row < words.Length);
        var held = (uint)Volatile.Read(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(words), row));
        if (word > held && isPlain && fact >= 0) Better(fact, row, words, word, held, isSmallest: false);
        else if (word > held || held == 0) Larger(bits, fact, row, words, word);
    }

    // Whether a better value is only written and waits in order, as rows get no bits. That is nearly all that a search does, a few million times in some milliseconds. With the
    // questions that Smaller asks for all other cases, searches on 16 threads took 8 to 10 % longer (2026-12-31).
    bool isPlain;

    [MethodImpl(MethodImplOptions.NoInlining)]
    void Better(int fact, int row, int[] words, uint word, uint held, bool isSmallest)
    {
        ref var place = ref words[row];
        if (Order is not { } order)
        {
            place = (int)word;
            Queue!.Add(fact, BestFirst.Entry(row, word));
            return;
        }

        do
        {
            var now = (uint)Interlocked.CompareExchange(ref place, (int)word, (int)held);
            if (now == held)
            {
                order.Add(fact, row, word);
                return;
            }

            held = now;
        }
        while (isSmallest ? word < held : word > held);
    }

    // Only whoever finds no value there gives the row its bit, so that a better value reads and writes nothing else. A row may also have just the value that says
    // that there is none, so then its bit says whether it has one. Another core may have put something still better there before the row had its bit. Whoever took the row
    // then may have asked for the bit and passed it by, so whoever gave the bit looks at the value once more, and lets the row wait with that.

    [MethodImpl(MethodImplOptions.NoInlining)]
    void Smaller(int[] bits, int fact, int row, int[] words, uint word)
    {
        ref var place = ref words[row];
        var held = (uint)Volatile.Read(ref place);
        if (!IsShared && word < held) place = (int)word;
        else
            while (word < held && (uint)Interlocked.CompareExchange(ref place, (int)word, (int)held) is var now && now != held) held = now;
        if (word < held)
        {
            if (held == uint.MaxValue) Set(bits, row);
        }
        else if (held != uint.MaxValue || !IsFirst(bits, row)) return;

        if (IsShared && held == uint.MaxValue) word = (uint)Volatile.Read(ref place);
        if (fact < 0) return;
        if (Order is { } order) order.Add(fact, row, word);
        else if (Queue is { } queue) queue.Add(fact, BestFirst.Entry(row, word));
        else Wait(fact, row, word);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void Larger(int[] bits, int fact, int row, int[] words, uint word)
    {
        ref var place = ref words[row];
        var held = (uint)Volatile.Read(ref place);
        if (!IsShared && word > held) place = (int)word;
        else
            while (word > held && (uint)Interlocked.CompareExchange(ref place, (int)word, (int)held) is var now && now != held) held = now;
        if (word > held)
        {
            if (held == 0) Set(bits, row);
        }
        else if (held != 0 || !IsFirst(bits, row)) return;

        if (IsShared && held == 0) word = (uint)Volatile.Read(ref place);
        if (fact < 0) return;
        if (Order is { } order) order.Add(fact, row, word);
        else if (Queue is { } queue) queue.Add(fact, BestFirst.Entry(row, word));
        else Wait(fact, row, word);
    }

    /// <summary>
    /// Sets the bit of a row that got its first value here. No other core can have done that, so nobody asks. Several cores write to each line of the bits, and one that reads a line before
    /// it writes there has it fetched twice.
    /// </summary>
    void Set(int[] bits, int row)
    {
        if (IsUnmarked) return;
        if (IsShared) Interlocked.Or(ref bits[row >> 5], 1 << row);
        else IsFirst(bits, row);
    }

    /// <summary>Whether rows get no bits for the values that they get, because nobody asks for them before the end. Then all get them at once, see <see cref="MarkAll"/>.</summary>
    internal bool IsUnmarked { get; init => (field, isPlain) = (value, value); }

    /// <summary>Gives a bit to each row that has a value other than the one which says that there is none.</summary>
    internal static void MarkAll(int[] bits, int[] words, int rows, bool isSmallest, Workers workers)
    {
        var none = isSmallest ? -1 : 0;
        workers.For((rows + 31) / 32, (_, from, to) =>
        {
            for (var w = from; w < to; w++)
            {
                var (at, set) = (32 * w, 0u);
                if (System.Runtime.Intrinsics.Vector256.IsHardwareAccelerated && at + 32 <= rows)
                {
                    var without = System.Runtime.Intrinsics.Vector256.Create(none);
                    for (var i = 0; i < 4; i++)
                        set |= (~System.Runtime.Intrinsics.Vector256.ExtractMostSignificantBits(System.Runtime.Intrinsics.Vector256.Equals(System.Runtime.Intrinsics.Vector256.LoadUnsafe(ref words[at + 8 * i]), without)) & 255u) << 8 * i;
                }
                else
                {
                    for (var i = at; i < Math.Min(at + 32, rows); i++) set |= words[i] != none ? 1u << i : 0;
                }

                bits[w] |= (int)set;
            }
        });
    }

    /// <summary>Sets a row's bit, and says whether it had none.</summary>
    bool IsFirst(int[] bits, int row)
    {
        ref var word = ref bits[row >> 5];
        var bit = 1 << row;
        if ((Volatile.Read(ref word) & bit) != 0) return false;
        if (IsShared) return (Interlocked.Or(ref word, bit) & bit) == 0;
        word |= bit;
        Touched?.Add(row);
        return true;
    }

    /// <summary>For facts with values: what was found of each, as <see cref="BestFirst"/> takes it.</summary>
    internal List<long>[] Found { get; init => (field, goesElsewhere) = (value, goesElsewhere | value.Length > 0); } = [];

    void Wait(int fact, int row, uint word)
    {
        if (fact < 0) return;
        if (Order is not null)
        {
            Order.Add(fact, row, word);
            return;
        }

        if (Queue is not null)
        {
            Queue.Add(fact, BestFirst.Entry(row, word));
            return;
        }

        if (Found.Length > 0)
        {
            Found[fact].Add(BestFirst.Entry(row, word));
            return;
        }

        Wait(fact, row);
    }

    void Wait(int fact, int row)
    {
        if (2 * count == waiting.Length) Array.Resize(ref waiting, Math.Max(256, 2 * waiting.Length));
        (waiting[2 * count], waiting[2 * count + 1]) = (fact, row);
        count++;
    }
}
