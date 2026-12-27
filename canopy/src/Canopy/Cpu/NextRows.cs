using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;

namespace Canopy.Cpu;

/// <summary>
/// Asks the cache for what a search reads of the rows that it takes next: first their values and where the lists of what waits for them begin, and
/// closer to their turn the lists. The processor would only begin with that when it is almost at the row, and then wait for one row after another (Chen, Ailamaki,
/// Gibbons and Mowry, "Improving Hash Join Performance through Prefetching", ICDE 2004, for lookups).
/// </summary>
sealed class NextRows
{
    /// <summary>How many rows ahead each of the two is asked for.</summary>
    public const int Far = 8, Near = 4;

    /// <summary>With fewer rows, all that is asked for would be in the caches of a core already.</summary>
    const int Few = 1 << 14;

    // What waits for a fact may be in several lists. Only one is asked for, and the first two columns that are laid out in its order.
    (int[]? Starts, int[]? One, int[]? Two)[] lists = new (int[]?, int[]?, int[]?)[1];

    /// <summary>Whether there is anything to ask for.</summary>
    public bool IsAsking { get; private set; }

    /// <summary>Says where the lists of the rows that have a fact begin.</summary>
    public void GoesAlong(int fact, int[] starts)
    {
        if (starts.Length < Few) return;
        if (fact >= lists.Length) Array.Resize(ref lists, fact + 1);
        lists[fact] = (starts, null, null);
        IsAsking = true;
    }

    /// <summary>Says which column is read in the order of the lists.</summary>
    public void GoesAlong(int fact, int[] starts, int[] column)
    {
        if (starts.Length < Few || fact >= lists.Length) return;
        ref var list = ref lists[fact];
        if (list.One is null) list.One = column;
        else list.Two ??= column;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AskFar(int fact, int row, int[] words)
    {
        if (words.Length > 0) Fetch(words, row);
        if ((uint)fact < (uint)lists.Length && lists[fact].Starts is { } starts) Fetch(starts, row);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void AskNear(int fact, int row)
    {
        if ((uint)fact >= (uint)lists.Length) return;
        ref var list = ref lists[fact];
        if (list.Starts is not { } starts) return;
        var first = starts[row];
        if (list.One is { } one) Fetch(one, first);
        if (list.Two is { } two) Fetch(two, first);
    }

    // What is asked for may be past the end, which asking does not mind.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static unsafe void Fetch(int[] numbers, int at)
    {
        if (Sse.IsSupported) Sse.Prefetch0(Unsafe.AsPointer(ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(numbers), at)));
    }
}
