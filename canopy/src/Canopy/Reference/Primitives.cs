namespace Canopy.Reference;

/// <summary>
/// All that a new back end needs. Every command has a version made of these three, in <see cref="ReferenceRun"/>, so it can run
/// everything correctly before it has any command of its own.
/// </summary>
abstract class Primitives
{
    /// <summary>
    /// Does something for each row, in any order or all at once. Rows may see what others change meanwhile, and may change the same
    /// number if they do it in one step.
    /// </summary>
    public abstract void Apply(int rows, Action<int> body);

    /// <summary>The total of a number of each row. It wraps.</summary>
    public abstract long Total(int rows, Func<int, long> value);

    /// <summary>The total of the rows before each row, and after the last row that of all. It wraps.</summary>
    public abstract long[] RunningTotal(int rows, Func<int, long> value);
}

/// <summary>
/// The three on one core. Rows are gone over in an order that looks random and is another one each time, so whatever relies on
/// an order gives a wrong result.
/// </summary>
sealed class ShuffledPrimitives(int seed) : Primitives
{
    // Any multiplier without a factor in common with the number of rows visits each of them once.
    static readonly int[] Primes = [7919, 104_729, 1_299_709, 15_485_863, 179_424_673];

    int times = seed;

    public override void Apply(int rows, Action<int> body)
    {
        if (rows == 0) return;
        var by = Primes[(uint)times++ % (uint)Primes.Length];
        var first = (uint)times * 2_654_435_761u % (uint)rows;
        for (var i = 0; i < rows; i++) body((int)(((long)i * by + first) % rows));
    }

    public override long Total(int rows, Func<int, long> value)
    {
        var total = 0L;
        Apply(rows, i => total = unchecked(total + value(i)));
        return total;
    }

    public override long[] RunningTotal(int rows, Func<int, long> value)
    {
        var before = new long[rows + 1];
        for (var i = 0; i < rows; i++) before[i + 1] = unchecked(before[i] + value(i));
        return before;
    }
}
