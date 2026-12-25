using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Canopy.Cpu;

/// <summary>
/// Meets lists that are each in the order of one value of their rows: gives, one after another, every value that all of them have, and where in
/// each list the rows with it are. Each list is gone along from its beginning and skips what the others do not have by steps that get twice as
/// long, so what it does is at most about as long as the shortest of the lists, times the logarithms of how much longer the others are: the
/// leapfrog join of Veldhuizen (2014), which is worst-case optimal. Values are compared without a sign, as the words that order them are.
/// </summary>
public sealed class Meeting(int sides)
{
    /// <summary>One list: what its rows have, where the rows with the value at hand are, and where the list ends.</summary>
    struct List
    {
        public int[] Values;
        public int From, To, End;
    }

    readonly List[] lists = new List[sides];

    /// <summary>Gives a list: what the rows from start to before end have, in that order.</summary>
    public void Side(int side, int[] values, int start, int end)
    {
        ref var list = ref lists[side];
        (list.Values, list.From, list.To, list.End) = (values, start, start, end);
    }

    /// <summary>Where the rows of a list with the value found are.</summary>
    public int From(int side) => lists[side].From;

    /// <summary>After the last of them.</summary>
    public int To(int side) => lists[side].To;

    /// <summary>Goes to the next value that all lists have. There is none left if this is false.</summary>
    public bool Next() => lists.Length == 2 ? NextOfTwo() : NextOfAll();

    bool NextOfTwo()
    {
        ref var one = ref lists[0];
        ref var other = ref lists[1];
        var (first, second) = (one.Values, other.Values);
        var (i, ends, j, secondEnds) = (one.To, one.End, other.To, other.End);
        while (i < ends && j < secondEnds)
        {
            var (a, b) = (At(first, i), At(second, j));
            if (a < b) i = Skip(first, i, ends, b);
            else if (b < a) j = Skip(second, j, secondEnds, a);
            else
            {
                (one.From, other.From) = (i, j);
                while (++i < ends && At(first, i) == a)
                {
                }

                while (++j < secondEnds && At(second, j) == a)
                {
                }

                (one.To, other.To) = (i, j);
                return true;
            }
        }

        return false;
    }

    bool NextOfAll()
    {
        var target = 0u;
        for (var i = 0; i < lists.Length; i++)
        {
            ref var list = ref lists[i];
            if ((list.From = list.To) >= list.End) return false;
            target = Math.Max(target, At(list.Values, list.From));
        }

        // Each list in turn goes to the first value that is not below the largest so far, until all are at one.
        for (var (i, agreed) = (0, 0); agreed < lists.Length; i = i + 1 == lists.Length ? 0 : i + 1)
        {
            ref var list = ref lists[i];
            if (At(list.Values, list.From) < target && (list.From = Skip(list.Values, list.From, list.End, target)) >= list.End) return false;
            var found = At(list.Values, list.From);
            agreed = found == target ? agreed + 1 : 1;
            target = found;
        }

        for (var i = 0; i < lists.Length; i++)
        {
            ref var list = ref lists[i];
            var to = list.From;
            while (++to < list.End && At(list.Values, to) == target)
            {
            }

            list.To = to;
        }

        return true;
    }

    /// <summary>What a list has at a place that is inside it, which the ends of the lists see to.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint At(int[] list, int at) => (uint)Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(list), at);

    /// <summary>The first place after one, whose value is below the target, that has a value which is not, or the end.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Skip(int[] list, int at, int end, uint target) => ++at >= end || At(list, at) >= target ? at : Leap(list, at, end, target);

    static int Leap(int[] list, int at, int end, uint target)
    {
        var step = 1;
        while (step < end - at && At(list, at + step) < target)
        {
            at += step;
            step <<= 1;
        }

        var (low, high) = (at + 1, step < end - at ? at + step : end);
        while (low < high)
        {
            var middle = (int)((uint)(low + high) >> 1);
            if (At(list, middle) < target) low = middle + 1;
            else high = middle;
        }

        return low;
    }
}
