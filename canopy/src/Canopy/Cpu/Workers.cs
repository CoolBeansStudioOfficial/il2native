namespace Canopy.Cpu;

/// <summary>Divides rows among processor cores. How it divides them never changes a result.</summary>
/// <param name="Count">How many cores work at once. With one, everything happens on the calling thread.</param>
/// <param name="Grain">The fewest rows worth giving to another core.</param>
sealed record Workers(int Count, int Grain)
{
    /// <summary>How many parts a number of rows is divided into.</summary>
    public int PartsOf(int rows) => Count == 1 ? 1 : (int)Math.Clamp(((long)rows + Grain - 1) / Grain, 1, Count * 4L);

    static readonly Workers One = new(1, int.MaxValue);

    /// <summary>These workers, or one alone.</summary>
    public Workers In(bool isDivided) => isDivided ? this : One;

    /// <summary>Runs a body for each part of the rows. The same number of rows always has the same parts.</summary>
    public void For(int rows, Action<int, int, int> body)
    {
        var parts = PartsOf(rows);
        if (parts == 1) body(0, 0, rows);
        else System.Threading.Tasks.Parallel.For(0, parts, new ParallelOptions { MaxDegreeOfParallelism = Count }, part => body(part, FirstOf(part, parts, rows), FirstOf(part + 1, parts, rows)));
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

    /// <summary>
    /// Goes over rows of which each needs to know what those before it come to. Every core takes the next few rows, finds what they
    /// come to by themselves, waits until that is known of all before them, and then goes on with the same few while they are near. So all
    /// rows come from memory once.
    /// </summary>
    /// <param name="few">How many rows are taken at a time.</param>
    /// <param name="measure">What some rows come to by themselves.</param>
    /// <param name="add">What those before some rows and those rows come to together.</param>
    /// <param name="go">Goes over some rows, with what those before them come to.</param>
    public void InTurn<TOwn, TBefore>(int rows, int few, TBefore first, Func<int, int, TOwn> measure, Func<TBefore, TOwn, TBefore> add, Action<int, int, TBefore, TOwn> go)
    {
        var turns = TurnsOf(rows, few);
        var (before, isKnown) = (new TBefore[turns + 1], new bool[turns + 1]);
        (before[0], isKnown[0]) = (first, true);
        var (next, hasFailed) = (0, false);

        // Rows are taken in order, so whoever has those before is at work on them.
        Each(Math.Min(Count, turns), _ =>
        {
            try
            {
                while (Interlocked.Increment(ref next) - 1 is var turn && turn < turns)
                {
                    var (from, to) = (turn * few, (int)Math.Min((turn + 1L) * few, rows));
                    var own = measure(from, to);
                    var spin = new SpinWait();
                    while (!Volatile.Read(ref isKnown[turn]))
                    {
                        if (Volatile.Read(ref hasFailed)) return;
                        spin.SpinOnce(sleep1Threshold: -1);
                    }

                    before[turn + 1] = add(before[turn], own);
                    Volatile.Write(ref isKnown[turn + 1], true);
                    go(from, to, before[turn], own);
                }
            }
            catch
            {
                Volatile.Write(ref hasFailed, true);
                throw;
            }
        });
    }

    /// <summary>How many times a few rows are taken until there are no more.</summary>
    public static int TurnsOf(int rows, int few) => (int)(((long)rows + few - 1) / few);

    /// <summary>Turns a number for each part into the total of the parts before it, and returns the whole.</summary>
    public static long Accumulate(long[] parts)
    {
        var total = 0L;
        for (var i = 0; i < parts.Length; i++) (parts[i], total) = (total, unchecked(total + parts[i]));
        return total;
    }
}
