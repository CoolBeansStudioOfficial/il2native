namespace Canopy.Parallel;

/// <summary>Counts how many threads were doing something at the same time, at the most.</summary>
sealed class Simultaneous
{
    int now, most;

    public int Most => Volatile.Read(ref most);

    public T Do<T>(Func<T> what)
    {
        var those = Interlocked.Increment(ref now);
        for (var had = Most; had < those; had = Most) Interlocked.CompareExchange(ref most, those, had);
        try
        {
            return what();
        }
        finally
        {
            Interlocked.Decrement(ref now);
        }
    }
}
