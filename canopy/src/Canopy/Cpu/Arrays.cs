using System.Numerics;
using System.Runtime.CompilerServices;

namespace Canopy.Cpu;

/// <summary>
/// The memory of a run. An array that no later command needs is used again for the next one of about its size, and in the next
/// run. Fresh memory costs more than most commands do with it, because the system gives it out page by page and one core at a
/// time. Small ones are used again as well, because a run that goes over few rows many times would otherwise spend much of its time
/// in the garbage collector. What a used large array holds has no meaning.
/// </summary>
sealed class Arrays
{
    /// <summary>The fewest entries of a large array. A smaller one is used again only for exactly as many entries.</summary>
    public const int Large = 1 << 12;

    Dictionary<(int, int), Stack<Array>> free = [];

    /// <summary>What the run before used and this one has not yet.</summary>
    Dictionary<(int, int), Stack<Array>> old = [];

    /// <summary>The small arrays that are free, by their length and how many bytes an entry has, and those of the run before.</summary>
    Dictionary<(int, int), Stack<Array>> small = [];

    Dictionary<(int, int), Stack<Array>> oldSmall = [];

    /// <summary>How many bytes of an array the runtime zeroes when it makes one, so that a small one is zeroed again here.</summary>
    const int Zeroed = 2048;

    /// <summary>How many arrays have been made. It says how much longer than asked the next one is.</summary>
    int count;

    /// <summary>How many rows each kernel made for each one it went over, in the run before. Room for so many saves copying them.</summary>
    readonly Dictionary<Made, double> made = [];

    /// <summary>One result of a kernel. Kernels are the same if they are one object: delegates to static methods all have the same hash code.</summary>
    readonly struct Made(CpuKernel kernel, int result) : IEquatable<Made>
    {
        readonly CpuKernel kernel = kernel;
        readonly int result = result;

        public bool Equals(Made other) => ReferenceEquals(kernel, other.kernel) && result == other.result;

        public override bool Equals(object? other) => other is Made made && Equals(made);

        public override int GetHashCode() => 31 * RuntimeHelpers.GetHashCode(kernel) + result;
    }

    /// <summary>For how many rows there should be room, if a kernel does about what it did before.</summary>
    public int RoomFor(CpuKernel kernel, int result, long rows)
    {
        if (rows == 0) return 0;
        lock (made) return made.TryGetValue(new(kernel, result), out var each) ? (int)Math.Min(1.05 * each * rows + 16, Array.MaxLength / 2) : 0;
    }

    public void Learn(CpuKernel kernel, int result, long rows, long count)
    {
        if (rows == 0) return;
        lock (made) made[new(kernel, result)] = (double)count / rows;
    }

    /// <summary>Ends a run. Only what it used is kept for the next one.</summary>
    public void EndRun()
    {
        (old, free) = (free, old);
        foreach (var stack in free.Values) stack.Clear();
        (oldSmall, small) = (small, oldSmall);
        foreach (var stack in small.Values) stack.Clear();
    }

    /// <summary>An array with at least so many entries, and at most an eighth more.</summary>
    public T[] Rent<T>(int entries) where T : struct
    {
        // Only arrays of these three kinds are used again. One of another kind must not be taken for one of them.
        if (typeof(T) != typeof(int) && typeof(T) != typeof(long) && typeof(T) != typeof(byte)) return GC.AllocateUninitializedArray<T>(entries);
        if (entries < Large) return Small<T>(entries);
        var size = SizeOf(entries, isUp: true);
        lock (free)
            for (var i = 0; i < 2; i++)
            {
                var key = (size + i, Unsafe.SizeOf<T>());
                if ((free.TryGetValue(key, out var known) && known.TryPop(out var array)) || (old.TryGetValue(key, out known) && known.TryPop(out array)))
                    return (T[])array;
            }

        // Large arrays are one after another, so where each begins within its page follows from the lengths of those before it.
        // Columns that begin at the same place of their pages take each other's places in the first cache when a loop goes along
        // many of them, so each is up to 63 lines longer than asked.
        var more = (long)(Interlocked.Increment(ref count) * 7 % 63 + 1) * 64 / Unsafe.SizeOf<T>();
        return GC.AllocateUninitializedArray<T>((int)Math.Min(EntriesOf(size) + more, Array.MaxLength));
    }

    T[] Small<T>(int entries) where T : struct
    {
        if (entries == 0) return [];
        var key = (entries, Unsafe.SizeOf<T>());
        Array? array;
        lock (free)
            if (!(small.TryGetValue(key, out var known) && known.TryPop(out array)) && !(oldSmall.TryGetValue(key, out known) && known.TryPop(out array)))
                return GC.AllocateUninitializedArray<T>(entries);
        var again = (T[])array;
        if ((long)entries * Unsafe.SizeOf<T>() < Zeroed) Array.Clear(again);
        return again;
    }

    public void Return(Array array)
    {
        if (array.Length == 0 || array is not (int[] or long[] or byte[])) return;
        if (array.Length < Large)
        {
            var length = (array.Length, SizeOf(array));
            lock (free)
            {
                if (!small.TryGetValue(length, out var same)) small.Add(length, same = []);
                same.Push(array);
            }

            return;
        }

        var key = (SizeOf(array.Length, isUp: false), SizeOf(array));
        lock (free)
        {
            if (!free.TryGetValue(key, out var known)) free.Add(key, known = []);
            known.Push(array);
        }
    }

    static int SizeOf(Array array) => array switch { long[] => 8, int[] => 4, _ => 1 };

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

/// <summary>
/// The arrays that a device keeps between runs, as a graphics card keeps its memory. They go when the garbage collector has
/// looked at all memory twice without a run between, so a program that is done with Canopy gets them back.
/// </summary>
sealed class KeptArrays
{
    Arrays? held;
    int age;

    public KeptArrays() => _ = new Watcher(new(this));

    /// <summary>The arrays of the last run, or none if another run has them.</summary>
    public Arrays Take()
    {
        Volatile.Write(ref age, 0);
        return Interlocked.Exchange(ref held, null) ?? new();
    }

    public void GiveBack(Arrays arrays)
    {
        arrays.EndRun();
        Volatile.Write(ref held, arrays);
    }

    /// <summary>Takes an array of a finished run, unless a run is on its way that has the others.</summary>
    public void Return(Array array)
    {
        if (array.Length >= Arrays.Large) Volatile.Read(ref held)?.Return(array);
    }

    void GrowOld()
    {
        if (Interlocked.Increment(ref age) > 2) Interlocked.Exchange(ref held, null);
    }

    /// <summary>Nothing refers to it, so the garbage collector finishes it each time it looks at all memory.</summary>
    sealed class Watcher(WeakReference<KeptArrays> of)
    {
        ~Watcher()
        {
            if (!of.TryGetTarget(out var arrays) || Environment.HasShutdownStarted) return;
            if (GC.GetGeneration(this) == GC.MaxGeneration) arrays.GrowOld();
            GC.ReRegisterForFinalize(this);
        }
    }
}
