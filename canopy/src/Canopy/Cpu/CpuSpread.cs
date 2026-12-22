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
    int[] waiting = new int[256];

    /// <summary>How many facts are waiting, each as two numbers: which fact it is, and the row.</summary>
    internal int Count { get; private set; }

    internal Span<int> Waiting => waiting.AsSpan(0, 2 * Count);

    /// <summary>Whether other cores set bits at the same time.</summary>
    internal bool IsShared { get; set; }

    /// <summary>How many rows to look at before giving the rest to others.</summary>
    public int Left { get; set; }

    internal void Add(ReadOnlySpan<int> facts)
    {
        var needed = 2 * Count + facts.Length;
        if (needed > waiting.Length) Array.Resize(ref waiting, Math.Max(needed, 2 * waiting.Length));
        facts.CopyTo(waiting.AsSpan(2 * Count));
        Count += facts.Length / 2;
    }

    internal void Clear() => Count = 0;

    /// <summary>Takes the fact that was found last.</summary>
    public bool Take(out int fact, out int row)
    {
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
        if (fact < 0) return;
        if (2 * Count == waiting.Length) Array.Resize(ref waiting, 2 * waiting.Length);
        (waiting[2 * Count], waiting[2 * Count + 1]) = (fact, row);
        Count++;
    }
}
