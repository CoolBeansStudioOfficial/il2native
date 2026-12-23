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
    /// A kernel of one block, in which one thread does something with the bytes that are <c>left</c>: the most that are free next to each other. All that is
    /// free may be in many small places.
    /// </summary>
    static string Alone(string body) => $$"""
        shared ulong largest_;
        kernel(256) {
            if (is_idle() || block != 0u) { return; }
            var places_ = (uint)state[8];
            var count_ = (uint)state[5];
            if (tid == 0u) { largest_ = 0ul; }
            sync();
            for (uint i = tid; i <= count_; i += 256u) {
                var start = state[7];
                if (i > 0u) {
                    var before = (uint)state[places_ + i - 1u];
                    start = state[before] + ((state[before + 1u] + 15ul) & ~15ul);
                }
                var end = i < count_ ? state[(uint)state[places_ + i]] : state[7] + state[4];
                atomicMax(&largest_, end - start);
            }
            sync();
            if (tid != 0u) { return; }
            var left = largest_ / 16ul * 15ul;
            {{body}}
        }
        """;

    /// <summary>
    /// How many facts, and for each how many rows others found, for how many it needs room, and how many bytes a row has.
    /// Small tables become larger so seldom that it matters little how they begin, but if there is not much memory they begin smaller.
    /// </summary>
    public static readonly string Begin = Alone("""
        ulong each = 0ul;
        for (uint i = 0u; i < arg(0u); i++) { each += (ulong)arg(3u + 3u * i); }
        var first = max(min(left / 4ul / each, 4096ul), 64ul);
        for (uint i = 0u; i < arg(0u); i++) { state[arg(2u + 3u * i)] = state[arg(1u + 3u * i)] * 2ul + first; }
        """);

    /// <summary>How many blocks take part, how many the card has, bytes. All of them do, unless there is no memory for what so many could have to put down.</summary>
    public static readonly string Team = Alone("state[arg(0u)] = max(min(left / 4ul / (ulong)arg(2u), state[arg(1u)]), 1ul);");

    /// <summary>
    /// The column of counters, whether to go on, how many tasks were put down, facts, and for each how many rows its table has room for, how many it has,
    /// for how many it needs room next, and how many bytes a row has in columns that are copied and in what is made again.
    /// </summary>
    /// <remarks>
    /// Tables become much larger while they are small, because nothing is as slow as ending. Large ones double, or take what is left if that is less.
    /// Lists that find rows only ever double, so small tables grow by whole times their size.
    /// </remarks>
    public static readonly string Mend = Alone($$"""
        var counts = words(0u);
        state[arg(1u)] = (ulong)(counts[{{Stop * Line}}u] & 1u);
        state[arg(2u)] = (ulong)counts[{{PutDown * Line}}u];
        counts[{{Stop * Line}}u] = 0u;
        counts[{{PutDown * Line}}u] = 0u;
        counts[{{PickedUp * Line}}u] = 0u;
        for (uint i = 0u; i < arg(3u); i++) {
            var made = &counts[{{LineOf(0, Made) * Line}}u + {{Each * Line}}u * i];
            var fact = 4u + 5u * i;
            var room = state[arg(fact)];
            var next = room;
            if ((ulong)*made > room - room / 4ul) {
                var copied = (ulong)arg(fact + 3u);
                var renewed = (ulong)arg(fact + 4u);
                next = room * (room < 1048576ul ? 8ul : 2ul);
                if (next * (copied + renewed) - room * renewed > left) {
                    next = (left + room * renewed) / (copied + renewed);
                    if (next >= room * 2ul) { next = next / room * room; }
                    next = max(next, room + room / 4ul);
                }
                var needs = next * (copied + renewed) - room * renewed;
                left = needs < left ? left - needs : 0ul;
            }
            *made = min(*made, (uint)room);
            state[arg(fact + 1u)] = (ulong)*made;
            state[arg(fact + 2u)] = next;
        }
        """);

    /// <summary>
    /// Places, old, new, where the state says how many places are old. Makes more lists of rows with the same hash. There are a number of times as many as
    /// before, so each new one begins where the old one did that has its rows. No row moves, and who was in the middle of a list goes on in it.
    /// </summary>
    public static readonly string Split = CudaLibrary.ForEach("""
        var old = (uint)state[arg(3u)];
        words(2u)[row] = old == 0u ? none : words(1u)[row % old];
        """);

    /// <summary>What a table of keys has where a fact found its place but no room for its row, and the two keys that look like that or like nothing.</summary>
    public const string Keys = """
        const ulong gone = 0xfffffffffffffffeul;
        """;

    /// <summary>
    /// Places, old, new. Gives all keys of a table their places in a larger one. What had no room for its row is left out, because whoever found it comes
    /// again. The last two places are only for the keys that say something else.
    /// </summary>
    public static readonly string MoveKeys = CudaLibrary.ForEach("""
        var key = wides(1u)[row];
        var slots = wides(2u);
        var places = (uint)(state[arg(2u) + 1u] / 8ul) - 2u;
        if (key >= gone) { return; }
        if (row + 2u >= (uint)at(0u)) {
            slots[places + row + 2u - (uint)at(0u)] = key;
            return;
        }
        var place = place_of_key(key, places);
        while (atomicCas(&slots[place], 0xfffffffffffffffful, key) != 0xfffffffffffffffful) {
            place += 1u;
            if (place == places) { place = 0u; }
        }
        """, Keys);

    public static IReadOnlyList<string> All { get; } = [Begin, Team, Mend, Split, MoveKeys];
}
