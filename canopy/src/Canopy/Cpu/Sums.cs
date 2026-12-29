using System.Buffers;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Canopy.Cpu;

/// <summary>
/// Adds to the sums of many places. Several cores that add to one place all the time would spend their time waiting for each other. So where
/// there are fewer places than a core has rows, it has sums of its own, which are added to those of all in the end. Otherwise it collects what it has for a few places.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct Sums
{
    const int Places = 64;

    /// <summary>With more places than these, sums of its own would not stay near a core. Then it is also seldom that two cores add to one at once.</summary>
    const int MostOwn = 1 << 16;

    readonly long[] totals;

    /// <summary>What is added to without asking others: the sums of all where no other core adds, or those of this core.</summary>
    readonly long[]? own;

    readonly (int Row, long Amount)[] held;

    /// <param name="rows">How many rows this core adds.</param>
    public Sums(long[] totals, bool isShared, int rows)
    {
        (this.totals, held) = (totals, []);
        if (!isShared) own = totals;
        else if (totals.Length <= Math.Min(rows, MostOwn))
        {
            own = ArrayPool<long>.Shared.Rent(totals.Length);
            Array.Clear(own, 0, totals.Length);
        }
        else held = new (int, long)[Places];
    }

    /// <summary>As the seed writes it, which does not say how many rows there are.</summary>
    public Sums(long[] totals, bool isShared) : this(totals, isShared, 0)
    {
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int row, long amount)
    {
        if (own is { } mine) mine[row] = unchecked(mine[row] + amount);
        else Hold(row, amount);
    }

    void Hold(int row, long amount)
    {
        ref var place = ref held[row & (Places - 1)];
        if (place.Row != row)
        {
            if (place.Amount != 0) Interlocked.Add(ref totals[place.Row], place.Amount);
            place = (row, 0);
        }

        place.Amount = unchecked(place.Amount + amount);
    }

    public void Finish()
    {
        if (own is not null && own != totals)
        {
            for (var row = 0; row < totals.Length; row++)
                if (own[row] != 0)
                    Interlocked.Add(ref totals[row], own[row]);
            ArrayPool<long>.Shared.Return(own);
            return;
        }

        foreach (var (row, amount) in held)
            if (amount != 0)
                Interlocked.Add(ref totals[row], amount);
    }
}
