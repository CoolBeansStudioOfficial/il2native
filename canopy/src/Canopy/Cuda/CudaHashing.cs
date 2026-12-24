using Canopy.Parallel;

namespace Canopy.Cuda;

/// <summary>
/// Sorting rows to combine what each group of equal ones has, as one command. The recording finds it where nobody asks for the order of
/// the rows, and so it need not be by sorting.
/// </summary>
/// <param name="Body">The commands that do it by sorting: a sort, the division into groups, and then what is wanted of each group.</param>
sealed record Grouping(Sort Sort, Divide Divide, Command[] Body) : Command
{
    /// <summary>Puts together what belongs together among commands, wherever nothing between needs some of it and is needed for the rest.</summary>
    public static IReadOnlyList<Command> FoundIn(IReadOnlyList<Command> commands)
    {
        IReadOnlyList<Command> result = commands;
        foreach (var sort in commands.OfType<Sort>()) result = Joined(result, sort) ?? result;
        return result;
    }

    static List<Command>? Joined(IReadOnlyList<Command> commands, Sort sort)
    {
        if (commands.OfType<Divide>().Where(d => d.Order == sort.Order).ToList() is not [var divide] || divide.Rows != sort.Rows || !divide.Words.AsSpan().SequenceEqual(sort.Words)) return null;
        var parts = commands.Where(c => Of(c) == (sort.Order, divide.Start)).ToList();
        var others = commands.Where(c => c != sort && c != divide && !parts.Contains(c));
        if (parts.Count == 0 || others.SelectMany(Liveness.ColumnsOf).Any(c => c == sort.Order || c == divide.Start)) return null;

        // Whatever comes between and needs what comes of it goes after all of it.
        var whole = new Grouping(sort, divide, [sort, divide, .. parts]) { Rule = parts[0].Rule };
        var (first, last) = (0, commands.Count - 1);
        while (commands[first] != sort) first++;
        while (commands[last] != parts[^1]) last--;
        var (before, after, made) = (new List<Command>(), new List<Command>(), new HashSet<int>(Levels.Needs(whole).Writes));
        for (var i = first; i <= last; i++)
        {
            var command = commands[i];
            if (command == sort || command == divide || parts.Contains(command)) continue;
            if (Levels.IsBoundary(command)) return null;
            var (reads, writes) = Levels.Needs(command);
            if (reads.Overlaps(made) || writes.Overlaps(made))
            {
                after.Add(command);
                made.UnionWith(writes);
            }
            else if (after.Any(a => Levels.Needs(a).Reads.Overlaps(writes)))
            {
                return null;
            }
            else
            {
                before.Add(command);
            }
        }

        // What is wanted of groups may itself come of them.
        if (after.Any(a => Levels.Needs(a).Writes.Overlaps(Levels.Needs(whole).Reads))) return null;
        return [.. commands.Take(first), .. before, whole, .. after, .. commands.Skip(last + 1)];

        // The last row of a group is no use to anybody yet, so a table does not find it.
        static (int Order, int Start)? Of(Command command) => command switch
        {
            Pick { Last: false } c => (c.Order, c.Start),
            GroupTotal c => (c.Order, c.Start),
            PickBest c => (c.Order, c.Start),
            _ => null,
        };
    }
}

/// <summary>
/// The kernels that group many rows by a hash table. Only the groups are sorted then, which saves most of the work if there are far fewer of
/// them (Wu, Koutsoukos and Alonso, "Efficiently Processing Joins and Grouped Aggregations on GPUs", SIGMOD 2025).
/// </summary>
static class CudaHashing
{
    /// <summary>
    /// From how many rows on a graph has these kernels too, as a power of two. Below, a table is hardly faster, and the kernels that then have nothing
    /// to do would take longer than it saves.
    /// </summary>
    public const int LeastRows = 22;

    /// <summary>The fewest and the most groups for which a table is faster. Many rows would wait for each other at fewer, and more do not fit in the card's cache.</summary>
    const int LeastGroups = 64, MostGroups = 1 << 20;

    /// <summary>The most places a table has. If more than half of them are taken it is given up.</summary>
    public const int MostPlaces = 2 * MostGroups;

    const int RowsInSample = 4096, PlacesInSample = 5632;

    /// <summary>
    /// Rows, how many there are to group by a table, how many places that has, how many words, words. One block looks at some rows, and decides whether
    /// the loop that follows, which is the table's way, runs.
    /// </summary>
    /// <remarks>
    /// If all groups have about as many rows, how many are seen once and twice says how many there are: the rows looked at, times those seen once, by
    /// twice those seen twice. The same number then comes of adding, to the groups seen, the square of those seen once by twice those seen twice. In general that
    /// is only the fewest there can be (Pan, Chao and Foissner, "A Nonparametric Lower Bound for the Number of Species Shared by Multiple Communities", 2009,
    /// for Chao's bound of 1984). So if it is much less, some groups have most rows. The others can be very many then, and are counted as one for each two rows
    /// that belong to groups seen once.
    /// </remarks>
    public static readonly string Sample = $$"""
        shared uint seen[{{PlacesInSample}}];
        shared uint times[{{PlacesInSample}}];
        shared uint summed[8];
        uint sum_of(uint mine) {
            var sum = shuffle(warp_sum(mine), 31u);
            if (lane == 0u) { summed[warp] = sum; }
            sync();
            uint all_ = 0u;
            for (uint i = 0u; i < 8u; i++) { all_ += summed[i]; }
            sync();
            return all_;
        }
        kernel(256) {
            if (is_idle()) {
                if (tid == 0u) { goes_on(false); }
                return;
            }
            var rows = (uint)at(0u);
            if (tid == 0u) {
                note();
                state[arg(1u)] = 0ul;
                state[arg(2u)] = 0ul;
            }
            if (rows < {{1u << LeastRows}}u) {
                if (tid == 0u) { goes_on(false); }
                return;
            }
            for (uint i = tid; i < {{PlacesInSample}}u; i += 256u) {
                seen[i] = none;
                times[i] = 0u;
            }
            sync();
            for (uint i = tid; i < {{RowsInSample}}u; i += 256u) {
                var row = (uint)((ulong)i * rows / {{RowsInSample}}ul);
                uint hash = 0u;
                for (uint w = 0u; w < arg(3u); w++) { hash = hash_word(hash, words(4u + w)[row]); }
                if (hash == none) { hash = 0u; }
                var place = hash % {{PlacesInSample}}u;
                while (true) {
                    var other = seen[place];
                    if (other == none) { other = atomicCas(&seen[place], none, hash); }
                    if (other == none || other == hash) { break; }
                    place += 1u;
                    if (place == {{PlacesInSample}}u) { place = 0u; }
                }
                atomicAdd(&times[place], 1u);
            }
            sync();
            uint any_ = 0u;
            uint one = 0u;
            uint two = 0u;
            for (uint i = tid; i < {{PlacesInSample}}u; i += 256u) {
                if (times[i] != 0u) { any_ += 1u; }
                if (times[i] == 1u) { one += 1u; }
                if (times[i] == 2u) { two += 1u; }
            }
            var groups = (ulong)sum_of(any_);
            var once = (ulong)sum_of(one);
            var twice = (ulong)sum_of(two);
            if (tid == 0u) {
                // Without any seen twice nothing is known of how many are seen once.
                var about = once == 0ul ? groups : twice == 0ul ? (ulong)rows : {{RowsInSample}}ul * once / (2ul * twice);
                if (once != 0ul && twice != 0ul && {{RowsInSample}}ul * once * 4ul > 5ul * (2ul * twice * groups + once * once)) { about = max(groups, once * rows / {{2 * RowsInSample}}ul); }
                var uses = groups >= {{LeastGroups}}ul && about <= min({{MostGroups}}ul, (ulong)rows / 8ul);
                if (uses) {
                    ulong places = 4096ul;
                    while (places < about * 4ul && places < {{MostPlaces}}ul) { places = places * 2ul; }
                    state[arg(1u)] = rows;
                    state[arg(2u)] = places;
                }
                goes_on(uses);
            }
        }
        """;

    /// <summary>What a warp needs to go over rows together, 32 at a time.</summary>
    /// <param name="body">What to do for <c>row</c>, which <c>is_there</c> or not.</param>
    /// <param name="before">What each thread does first.</param>
    /// <param name="ends">What a warp does before some of its rows. It may <c>return</c>.</param>
    static string EachWarp(string body, string before = "", string ends = "") => $$"""
        kernel(256) {
            var rows = (uint)at(0u);
            if (is_idle()) { rows = 0u; }
            var size = share_size(rows);
            {{before}}
            while (true) {
                var begin = next_share((ulong)rows / size + 1ul) * size;
                if (begin >= (ulong)rows) { break; }
                var end = (uint)min(begin + size, (ulong)rows);
                for (uint row = (uint)begin + lane; row - lane < end; row += 32u) {
                    {{ends}}
                    var is_there = row < end;
                    {{body}}
                }
            }
        }
        """;

    /// <summary>
    /// Rows, slots, places, the place of each row, the first row of each place, where the state says how many places are taken and after that whether
    /// those are too many, how many words, words. Before it, all bits of the slots are set, and first rows are zero. A slot has the hash and one row of
    /// its group. First rows are turned around, so that the first is the largest and zero means none.
    /// </summary>
    /// <remarks>
    /// If few groups have most rows, a sample does not show how many others there are. So places are counted while they are taken, and once half of them
    /// are, nobody goes on. The fewer groups the sample promised, the sooner that is.
    /// </remarks>
    public static readonly string Find = EachWarp("""
        var place = none;
        if (is_there) {
            uint hash = 0u;
            for (uint i = 0u; i < arg(6u); i++) { hash = hash_word(hash, words(7u + i)[row]); }
            var slots = wides(1u);
            var mask = (uint)at(2u) - 1u;
            place = hash & mask;
            var mine = ((ulong)hash << 32) | row;
            uint steps = 0u;
            while (true) {
                var other = read(&slots[place]);
                if (other == 0xfffffffffffffffful) { other = atomicCas(&slots[place], 0xfffffffffffffffful, mine); }
                if (other == 0xfffffffffffffffful) {
                    news += 1u;
                    break;
                }
                if ((uint)(other >> 32) == hash) {
                    var is_same = true;
                    for (uint i = 0u; i < arg(6u) && is_same; i++) { is_same = words(7u + i)[row] == words(7u + i)[(uint)other]; }
                    if (is_same) { break; }
                }
                place = (place + 1u) & mask;
                steps += 1u;
                if (steps > 256u) {
                    // So many are only taken in a row if there are too many. What is found is not used then.
                    write(&state[arg(5u) + 1u], 1ul);
                    break;
                }
            }
            words(3u)[row] = place;
        }
        if (lane == ctz(match(place)) && is_there) {
            var turned = none - row;
            if (read(words(4u) + place) < turned) { atomicMax(&words(4u)[place], turned); }
        }
        """, "uint news = 0u; uint times = 0u;", """
        times += 1u;
        if ((times & 7u) == 0u) {
            var all_news = shuffle(warp_sum(news), 31u);
            news = 0u;
            if (lane == 0u && all_news != 0u) {
                if (atomicAdd(&state[arg(5u)], (ulong)all_news) + all_news > at(2u) / 2ul) { write(&state[arg(5u) + 1u], 1ul); }
            }
            if (any(lane == 0u && read(&state[arg(5u) + 1u]) != 0ul)) { return; }
        }
        """);

    /// <summary>Rows, the place of each row, values, totals. Each lane adds what the next one with the same place has, which doubles how many it stands for.</summary>
    public static readonly string Total = EachWarp("""
        var place = none;
        ulong value = 0ul;
        if (is_there) {
            place = words(1u)[row];
            value = wides(2u)[row];
        }
        var same = match(place);
        var rest = same & ~((2u << lane) - 1u);
        while (any(rest != 0u)) {
            var next = rest != 0u ? ctz(rest) : lane;
            var more = shuffle(value, next);
            var after = shuffle(rest, next);
            if (rest != 0u) {
                value += more;
                rest = after;
            }
        }
        if (is_there && lane == ctz(same)) { atomicAdd(&wides(3u)[place], value); }
        """);

    /// <summary>Rows, the place of each row, best rows, how many words, whether to take the last, words. Before it, all bits of the best rows are set.</summary>
    public static readonly string Best = CudaLibrary.ForEach("""
        var best = words(2u) + words(1u)[row];
        var held = read(best);
        while (held == none || is_better(row, held)) {
            var other = atomicCas(best, held, row);
            if (other == held) { break; }
            held = other;
        }
        """, """
        bool is_better(uint a, uint b) {
            for (uint i = 0u; i < arg(3u); i++) {
                var x = words(5u + i)[a];
                var y = words(5u + i)[b];
                if (x != y) { return (x < y) == (arg(4u) == 0u); }
            }
            return a != b && (a < b) == (arg(4u) == 0u);
        }

        """);

    /// <summary>Groups, places of groups, first rows of places, columns, and for each where it is and where it goes. Looks up the words that groups are sorted by.</summary>
    public static readonly string Words = CudaLibrary.ForEach("""
        var first = none - words(2u)[words(1u)[row]];
        for (uint i = 0u; i < arg(3u); i++) { words(5u + 2u * i)[row] = words(4u + 2u * i)[first]; }
        """);

    /// <summary>Groups, order, places of groups, columns, and for each where it is, where it goes, and its bytes, or 0 for first rows.</summary>
    public static readonly string Give = CudaLibrary.ForEach("""
        var place = words(2u)[words(1u)[row]];
        for (uint i = 0u; i < arg(3u); i++) {
            var bytes_ = arg(6u + 3u * i);
            if (bytes_ == 8u) { wides(5u + 3u * i)[row] = wides(4u + 3u * i)[place]; }
            else if (bytes_ == 4u) { words(5u + 3u * i)[row] = words(4u + 3u * i)[place]; }
            else { words(5u + 3u * i)[row] = none - words(4u + 3u * i)[place]; }
        }
        """);

    public static IReadOnlyList<string> All { get; } = [Sample, Find, Total, Best, Words, Give];
}
