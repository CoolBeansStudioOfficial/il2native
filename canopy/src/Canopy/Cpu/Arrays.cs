using System.Numerics;

namespace Canopy.Cpu;

/// <summary>
/// The memory of one run. An array that no later command needs is used again for the next one of about its size. Fresh
/// memory costs more than most commands do with it, because the system gives it out page by page and one core at a time.
/// What a used array holds has no meaning.
/// </summary>
sealed class Arrays
{
    /// <summary>The fewest entries for which it matters.</summary>
    const int Large = 1 << 12;

    readonly Dictionary<(int, bool), Stack<Array>> free = [];

    /// <summary>An array with at least so many entries, and at most an eighth more.</summary>
    public T[] Rent<T>(int entries) where T : struct
    {
        if (entries < Large) return GC.AllocateUninitializedArray<T>(entries);
        var size = SizeOf(entries, isUp: true);
        lock (free)
            for (var i = 0; i < 2; i++)
                if (free.TryGetValue((size + i, typeof(T) == typeof(long)), out var known) && known.TryPop(out var array))
                    return (T[])array;
        return GC.AllocateUninitializedArray<T>((int)Math.Min(EntriesOf(size), Array.MaxLength));
    }

    public void Return(Array array)
    {
        if (array.Length < Large || array is byte[]) return;
        var key = (SizeOf(array.Length, isUp: false), array is long[]);
        lock (free)
        {
            if (!free.TryGetValue(key, out var known)) free.Add(key, known = []);
            known.Push(array);
        }
    }

    /// <summary>Sizes are the powers of two, with seven more between each and the next.</summary>
    static int SizeOf(int entries, bool isUp)
    {
        var power = BitOperations.Log2((uint)entries);
        var rest = entries - (1L << power);
        var step = 1L << (power - 3);
        return 8 * power + (int)((isUp ? rest + step - 1 : rest) / step);
    }

    static long EntriesOf(int size) => (1L << (size / 8)) + (size % 8) * (1L << (size / 8 - 3));
}
