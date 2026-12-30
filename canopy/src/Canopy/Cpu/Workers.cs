namespace Canopy.Cpu;

/// <summary>Divides rows among processor cores. How it divides them never changes a result.</summary>
/// <param name="Count">How many cores work at once. With one, everything happens on the calling thread.</param>
/// <param name="Grain">The fewest rows worth giving to another core.</param>
sealed record Workers(int Count, int Grain)
{
    /// <summary>From how many rows on what these cores do goes another way.</summary>
    public CpuBounds Bounds { get; init; } = CpuBounds.Usual;

    /// <summary>How many parts a number of rows is divided into.</summary>
    public int PartsOf(int rows) => Count == 1 ? 1 : (int)Math.Clamp(((long)rows + Grain - 1) / Grain, 1, Count * 4L);

    /// <summary>These workers, or one alone.</summary>
    public Workers In(bool isDivided) => isDivided ? this : this with { Count = 1, Grain = int.MaxValue };

    /// <summary>Runs a body for each part of the rows. The same number of rows always has the same parts.</summary>
    public void For(int rows, Action<int, int, int> body)
    {
        var parts = PartsOf(rows);
        if (parts == 1) body(0, 0, rows);
        else if (Count == 1)
            for (var part = 0; part < parts; part++) body(part, FirstOf(part, parts, rows), FirstOf(part + 1, parts, rows));
        else System.Threading.Tasks.Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = Count }, part => body(part, FirstOf(part, parts, rows), FirstOf(part + 1, parts, rows)));
    }

    /// <summary>
    /// Goes over rows with as few parts as there are cores, for work whose parts cost something of their own: where rows are folded, each part has a table, and leaves a row for each of its keys.
    /// Each core has a part, and takes a few of its rows at a time. Whoever has none left makes a new part of the last half of what the core with the most has not begun. So slow cores, and
    /// rows that take longer, hold nobody up, and where all are as fast there are no more parts than cores. With one part for each core, 1 M rows with 10,000 keys took 1.11 ms and not 1.64, which they
    /// took with four, on a Ryzen 7 7800X3D of 16 threads (2026-12-30).
    /// </summary>
    /// <param name="least">The fewest rows worth taking at once.</param>
    /// <param name="begin">Makes what a part has.</param>
    /// <param name="run">Goes over some rows of a part, which come after those that it had before.</param>
    /// <param name="end">What is done with a part that gets no more rows.</param>
    /// <returns>The parts in the order of their rows.</returns>
    public T[] Share<T>(int rows, int least, Func<T> begin, Action<T, int, int> run, Action<T> end)
    {
        var cores = Math.Min(PartsOf(rows), Count);
        if (cores == 1)
        {
            var only = begin();
            run(only, 0, rows);
            end(only);
            return [only];
        }

        // The rows that nobody has begun of each core's part: the first one in the high half, and in the low half where they end. Each is in lines of the cache of its own. No row is
        // left twice, so a word that is still the same says the same.
        const int Apart = 16;
        var left = new long[cores * Apart];
        for (var core = 0; core < cores; core++) left[core * Apart] = Rows(FirstOf(core, cores, rows), FirstOf(core + 1, cores, rows));
        var made = new List<(int First, T Part)>(2 * cores);
        Each(cores, core =>
        {
            ref var own = ref left[core * Apart];
            do
            {
                var (first, part) = (FirstIn(Volatile.Read(ref own)), begin());
                for (var (from, to) = Take(ref own); from < to; (from, to) = Take(ref own)) run(part, from, to);
                end(part);
                lock (made) made.Add((first, part));
            }
            while (TakeHalf(ref own));
        });
        return [.. made.OrderBy(m => m.First).Select(m => m.Part)];

        static long Rows(int first, int end) => (long)first << 32 | (uint)end;

        static int FirstIn(long rows) => (int)(rows >> 32);

        // A quarter of what is left at a time: a kernel is called few times, and towards the end there is always something to take.
        (int From, int To) Take(ref long own)
        {
            while (true)
            {
                var seen = Volatile.Read(ref own);
                var (from, end) = (FirstIn(seen), (int)seen);
                if (from >= end) return (0, 0);
                var to = end - from <= least ? end : from + Math.Max(least, (end - from) / 4);
                if (Interlocked.CompareExchange(ref own, Rows(to, end), seen) == seen) return (from, to);
            }
        }

        bool TakeHalf(ref long own)
        {
            while (true)
            {
                var (most, at, seen) = (2L * least - 1, -1, 0L);
                for (var core = 0; core < cores; core++)
                {
                    var one = Volatile.Read(ref left[core * Apart]);
                    if ((int)one - FirstIn(one) > most) (most, at, seen) = ((int)one - FirstIn(one), core, one);
                }

                if (at < 0) return false;
                var middle = (int)seen - (int)(most / 2);
                if (Interlocked.CompareExchange(ref left[at * Apart], Rows(FirstIn(seen), middle), seen) != seen) continue;
                Volatile.Write(ref own, Rows(middle, (int)seen));
                return true;
            }
        }
    }

    /// <summary>The first row of a part.</summary>
    public static int FirstOf(int part, int parts, int rows) => (int)((long)rows * part / parts);

    /// <summary>Runs a body once for each of a few large parts.</summary>
    public void Each(int parts, Action<int> body)
    {
        if (Count == 1 || parts == 1)
            for (var i = 0; i < parts; i++) body(i);
        else
            try
            {
                System.Threading.Tasks.Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = Count }, body);
            }
            catch (AggregateException several)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(several.InnerExceptions[0]);
            }
    }

    /// <summary>Turns a number for each part into the total of the parts before it, and returns the whole.</summary>
    public static long Accumulate(long[] parts)
    {
        var total = 0L;
        for (var i = 0; i < parts.Length; i++) (parts[i], total) = (total, unchecked(total + parts[i]));
        return total;
    }
}
