namespace Canopy.Cuda;

/// <summary>
/// What the kernel for repeats without rounds and whoever starts it have to agree on, and the commands for what is between two runs of it: when a
/// table is full, all blocks put down what they have not done yet and end, tables get larger, and the kernel goes on.
/// </summary>
static class CudaFlowing
{
    /// <summary>How many words each counter that all blocks change is from the next one. So none of them slows down others.</summary>
    public const int Line = 32;

    /// <summary>
    /// The first lines of the column in which blocks count: why to stop, how much is done, how much was put into jobs and lists, how many jobs there are
    /// and the first that may have something left, and how many tasks were put down and picked up.
    /// </summary>
    public const int Stop = 0, Done = 1, Extra = 2, Jobs = 3, FirstJob = 4, PutDown = 5, PickedUp = 6;

    /// <summary>
    /// Then there are lines for each source of work. The rows of facts come first: how many wait, how many were taken, how many there are, and what is wrong
    /// with them. Then rows that are there from the beginning: how many were taken is all of that.
    /// </summary>
    public const int Sources = 8, Each = 4, Waiting = 0, Taken = 1, Made = 2, Wrong = 3;

    /// <summary>How many jobs can be shared at a time, and how many words each has.</summary>
    public const int MostJobs = 512, JobWords = 32;

    public static int LineOf(int source, int which) => Sources + Each * source + which;

    /// <summary>How many words the column has, with one for each of some numbers at the end.</summary>
    public static int WordsOf(int sources, int numbers) => NumbersAt(sources) + numbers;

    public static int NumbersAt(int sources) => LineOf(sources, 0) * Line;

    /// <summary>
    /// The column of counters, whether to go on, how many tasks were put down, facts, and for each how many rows its table has room for, how many it has,
    /// and for how many it needs room next. Tables become much larger while they are small, because nothing is as slow as ending.
    /// </summary>
    public static readonly string Mend = $$"""
        kernel(256) {
            if (is_idle() || block != 0u) { return; }
            var counts = words(0u);
            if (tid == 0u) {
                state[arg(1u)] = (ulong)(counts[{{Stop * Line}}u] & 1u);
                state[arg(2u)] = (ulong)counts[{{PutDown * Line}}u];
                counts[{{Stop * Line}}u] = 0u;
                counts[{{PutDown * Line}}u] = 0u;
                counts[{{PickedUp * Line}}u] = 0u;
            }
            if (tid < arg(3u)) {
                var made = &counts[{{Sources * Line}}u + {{Each * Line}}u * tid + {{Made * Line}}u];
                var room = (uint)state[arg(4u + 3u * tid)];
                var next = (ulong)room;
                if (*made > room - room / 4u) { next = next * (room < 1048576u ? 8ul : 2ul); }
                *made = min(*made, room);
                state[arg(5u + 3u * tid)] = (ulong)*made;
                state[arg(6u + 3u * tid)] = next;
            }
        }
        """;

    /// <summary>Rows, heads, next, how many words, words. Puts rows into lists by the hash of their words, as whoever makes them does.</summary>
    public static readonly string Link = CudaLibrary.ForEach("""
        uint hash = 0u;
        for (uint i = 0u; i < arg(3u); i++) { hash = hash_word(hash, words(4u + i)[row]); }
        words(2u)[row] = atomicExchange(&words(1u)[hash % (uint)(state[arg(1u) + 1u] / 4ul)], row);
        """);

    public static IReadOnlyList<string> All { get; } = [Mend, Link];
}
