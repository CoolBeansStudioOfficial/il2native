using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Canopy.Cpu;

/// <summary>
/// What one core still has to go on with while facts spread. A fact is one bit for each row that could have it. A core
/// that sets a bit goes on with whatever waits for it, so each fact is gone on with once.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class CpuSpread
{
    int[] waiting = [];

    /// <summary>How many facts are waiting, each as two numbers: which fact it is, and the row.</summary>
    internal int Count { get; private set; }

    internal Span<int> Waiting => waiting.AsSpan(0, 2 * Count);

    /// <summary>Whether other cores set bits at the same time.</summary>
    internal bool IsShared { get; set; }

    /// <summary>Whether rows only get their bit, and nobody goes on with them from here.</summary>
    internal bool OnlyMarks { private get; init; }

    /// <summary>How many rows to look at before giving the rest to others.</summary>
    public int Left { get; set; }

    internal void Add(ReadOnlySpan<int> facts)
    {
        var needed = 2 * Count + facts.Length;
        if (needed > waiting.Length) Array.Resize(ref waiting, Math.Max(needed, 2 * waiting.Length));
        facts.CopyTo(waiting.AsSpan(2 * Count));
        Count += facts.Length / 2;
    }

    /// <summary>What to go on with, in place of what is found. That then waits for the next round.</summary>
    internal ArraySegment<int> Given { get; set; }

    /// <summary>Gives it something else to go on with.</summary>
    internal void Give(ArraySegment<int> facts) => (Given, taken) = (facts, 0);

    /// <summary>For searches from many starts: what each begins with, by its parameter and the row in it, and the word of its value.</summary>
    internal List<(long Key, uint Word)> Starts { get; } = [];

    /// <summary>Says that the search of a parameter begins with a row.</summary>
    public void Start(int parameter, int row, uint word) => Starts.Add(((long)parameter << 32 | (uint)row, word));

    /// <summary>Where the rows are noted that get a bit, if anyone wants to know.</summary>
    internal List<int>? Touched { get; init; }

    /// <summary>For facts with values that several cores go on with at once: what this one still has to, the best first.</summary>
    internal BestTogether.Core? Order { get; init; }

    /// <summary>For facts with values that one core goes on with in order: what waits.</summary>
    internal MonotoneQueue? Queue { get; init; }

    /// <summary>Says where the lists of what waits for a fact begin, before the first is taken.</summary>
    public void GoesAlong(int fact, int[] starts) => (Queue?.Next ?? Order?.Next)?.GoesAlong(fact, starts);

    /// <summary>Says that a column is read in the order of these lists.</summary>
    public void GoesAlong(int fact, int[] starts, int[] column) => (Queue?.Next ?? Order?.Next)?.GoesAlong(fact, starts, column);

    /// <summary>The same for columns of other kinds, which are not asked for ahead.</summary>
    public void GoesAlong(int fact, int[] starts, Array column)
    {
    }

    int taken;

    /// <summary>Takes the next of what was given, or the fact that was found last.</summary>
    public bool Take(out int fact, out int row)
    {
        if (Queue is not null) return Queue.Take(out fact, out row);
        if (Order is not null)
        {
            Order.Looked = int.MaxValue - Left;
            return Order.Take(out fact, out row);
        }

        if (Given.Array is { } given)
        {
            var isLeft = taken < Given.Count;
            (fact, row) = isLeft ? (given[Given.Offset + taken], given[Given.Offset + taken + 1]) : (0, 0);
            taken += 2;
            return isLeft;
        }

        if (Count == 0)
        {
            fact = row = 0;
            return false;
        }

        Count--;
        (fact, row) = (waiting[2 * Count], waiting[2 * Count + 1]);
        return true;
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
        Touched?.Add(row);
        if (!OnlyMarks) Wait(fact, row, 0);
    }

    /// <summary>Gives a row a value if it is smaller than what the row has. Most are not, so nothing else is asked where this is called.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Lower(int[] bits, int rows, int fact, int row, int[] words, uint word)
    {
        if ((uint)row >= (uint)rows) return;
        var held = (uint)Volatile.Read(ref words[row]);
        if (word < held || held == uint.MaxValue) Smaller(bits, fact, row, words, word);
    }

    /// <summary>The same if it is larger.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Raise(int[] bits, int rows, int fact, int row, int[] words, uint word)
    {
        if ((uint)row >= (uint)rows) return;
        var held = (uint)Volatile.Read(ref words[row]);
        if (word > held || held == 0) Larger(bits, fact, row, words, word);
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
        if (held == uint.MaxValue ? !IsFirst(bits, row) && !(word < held) : !(word < held)) return;
        if (IsShared && held == uint.MaxValue) word = (uint)Volatile.Read(ref place);
        Wait(fact, row, word);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    void Larger(int[] bits, int fact, int row, int[] words, uint word)
    {
        ref var place = ref words[row];
        var held = (uint)Volatile.Read(ref place);
        if (!IsShared && word > held) place = (int)word;
        else
            while (word > held && (uint)Interlocked.CompareExchange(ref place, (int)word, (int)held) is var now && now != held) held = now;
        if (held == 0 ? !IsFirst(bits, row) && !(word > held) : !(word > held)) return;
        if (IsShared && held == 0) word = (uint)Volatile.Read(ref place);
        Wait(fact, row, word);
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
    internal List<long>[] Found { get; init; } = [];

    void Wait(int fact, int row, uint word)
    {
        if (fact < 0) return;
        if (Queue is not null)
        {
            Queue.Add(fact, BestFirst.Entry(row, word));
            return;
        }

        if (Order is not null)
        {
            Order.Add(fact, row, word);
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
        if (2 * Count == waiting.Length) Array.Resize(ref waiting, Math.Max(256, 2 * waiting.Length));
        (waiting[2 * Count], waiting[2 * Count + 1]) = (fact, row);
        Count++;
    }
}
