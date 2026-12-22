using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Canopy.Cpu;

/// <summary>
/// Adds to the sums of many places. A core collects what it has for a few of them, because several cores that add to one
/// place all the time would spend their time waiting for each other.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public readonly struct Sums(long[] totals, bool isShared)
{
    const int Places = 64;

    readonly (int Row, long Amount)[] held = isShared ? new (int, long)[Places] : [];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Add(int row, long amount)
    {
        if (!isShared)
        {
            totals[row] = unchecked(totals[row] + amount);
            return;
        }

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
        foreach (var (row, amount) in held)
            if (amount != 0)
                Interlocked.Add(ref totals[row], amount);
    }
}
