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
