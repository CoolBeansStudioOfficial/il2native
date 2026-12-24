namespace Canopy.Cuda;

/// <summary>
/// The commands for closures, whose facts say which places can be reached from which starts: for each place a row of bits, one for each start. A
/// place can be reached from where those before it can. So once strong groups are one place each, and places are gone through in the order of their
/// links, each row is computed once, and a link costs one operation for 32 starts at a time (Purdom, "A transitive closure algorithm", BIT 1970; Warren, "A
/// modification of Warshall's algorithm", CACM 1975, for the rows of bits). Facts one by one cost a look into a table for each way to find one.
/// </summary>
static class CudaClosing
{
    /// <summary>How many words all links together may cost. Larger closures are often sparse, and then most of these words would be empty.</summary>
    const uint MostWork = 1u << 26;

    /// <summary>From how many links that lead to a place on each place before it puts in its own bits. Otherwise one warp collects them.</summary>
    const uint Many = 32;

    /// <summary>Rows, values, a table of twice as many places. Puts in each value once.</summary>
    public static readonly string Enter = CudaLibrary.ForEach("""
        var value = words(1u)[row];
        var slots = wides(2u);
        var places = (uint)(state[arg(2u) + 1u] / 8ul);
        var key = (1ul << 32) | (ulong)value;
        var place = hash_word(0u, value) % places;
        while (true) {
            var other = read(&slots[place]);
            if (other == 0ul) { other = atomicCas(&slots[place], 0ul, key); }
            if (other == 0ul || other == key) { return; }
            place += 1u;
            if (place == places) { place = 0u; }
        }
        """);

    /// <summary>Its part of an epoch, places, the table, a number for each place, the value of each number, how many. Gives each value a number.</summary>
    public static readonly string Number = CudaLibrary.Chain(
        "at(1u)", "return wides(2u)[row] != 0ul ? 1u : 0u;",
        "if (value != 0u) { words(3u)[row] = place; words(4u)[place] = (uint)wides(2u)[row]; }", "state[arg(5u)] = total;", isFlag: true);

    /// <summary>Rows, values, the table, the number of each of its places, result.</summary>
    public static readonly string Find = CudaLibrary.ForEach("""
        var value = words(1u)[row];
        var slots = wides(2u);
        var places = (uint)(state[arg(2u) + 1u] / 8ul);
        var place = hash_word(0u, value) % places;
        while ((uint)slots[place] != value || slots[place] == 0ul) {
            place += 1u;
            if (place == places) { place = 0u; }
        }
        words(4u)[row] = words(3u)[place];
        """);

    /// <summary>Its part of an epoch, places, the first of the group of each, a number for each such first one, how many.</summary>
    public static readonly string NumberGroups = CudaLibrary.Chain(
        "at(1u)", "return words(2u)[row] == row ? 1u : 0u;", "if (value != 0u) { words(3u)[row] = place; }", "state[arg(4u)] = total;", isFlag: true);

    /// <summary>Rows, places, what each place has, result.</summary>
    public static readonly string Through = CudaLibrary.ForEach("words(3u)[row] = words(2u)[words(1u)[row]];");

    /// <summary>
    /// Free bytes, groups, starts, places, links, what was found before. Then results: words for each group, words of all groups, groups, what was found before, places times
    /// warps that a row of bits takes, and whether bits are used. All are 0 if it would take too much memory or work.
    /// </summary>
    public static readonly string Plan = """
        kernel(256) {
            if (is_idle() || block + tid != 0u) { return; }
            var words_ = (at(2u) + 31ul) / 32ul;
            var all_ = words_ * at(1u);
            var is_used = all_ != 0ul && all_ * 4ul <= at(0u) / 4ul && words_ * (at(1u) + at(4u)) <= WORK;
            state[arg(6u)] = words_;
            state[arg(7u)] = is_used ? all_ : 0ul;
            state[arg(8u)] = is_used ? at(1u) : 0ul;
            state[arg(9u)] = is_used ? at(5u) : 0ul;
            state[arg(10u)] = is_used ? at(3u) * ((words_ + 31ul) / 32ul) : 0ul;
            state[arg(11u)] = is_used ? 1ul : 0ul;
        }
        """.Replace("WORK", $"{MostWork}ul");

    /// <summary>What was found before, the start of each, the group of the place of each, words for each group, bits.</summary>
    public static readonly string Begin = CudaLibrary.ForEach("""
        var start = words(1u)[row];
        atomicOr(&words(4u)[words(2u)[row] * (uint)at(3u) + start / 32u], 1u << (start & 31u));
        """);

    /// <summary>Groups, where the links into each begin, a queue, two counters. Groups that nothing leads to are ready.</summary>
    public static readonly string Ready = CudaLibrary.ForEach("""
        if (words(1u)[row] == words(1u)[row + 1u]) { words(2u)[atomicAdd(&words(3u)[1], 1u)] = row; }
        """);

    /// <summary>
    /// Groups, words for each, where the links out of each begin and where they lead, the same for those into each, how many of these are done, the queue, two counters, bits.
    /// Each warp takes the next place of the queue and waits until a group is there. There are as many as groups, and all get in, because nothing leads in a circle.
    /// </summary>
    public static readonly string Close = $$"""
        kernel(256) {
            if (is_idle()) { return; }
            var groups = (uint)at(0u);
            var each_ = (uint)at(1u);
            var out_start = words(2u);
            var out_to = words(3u);
            var in_start = words(4u);
            var in_from = words(5u);
            var gone = words(6u);
            var queue = words(7u);
            var counters = words(8u);
            var bits = words(9u);
            while (true) {
                uint turn = 0u;
                if (lane == 0u) { turn = atomicAdd(&counters[0], 1u); }
                turn = shuffle(turn, 0u);
                if (turn >= groups) { break; }
                uint group = none;
                while (true) {
                    if (lane == 0u) { group = acquire(&queue[turn]); }
                    group = shuffle(group, 0u);
                    if (group != none) { break; }
                    pause(128u);
                }
                fence();
                var own_ = bits + group * each_;
                var begin = in_start[group];
                var count = in_start[group + 1u] - begin;
                if (count <= {{Many}}u && count != 0u) {
                    for (uint w = lane; w < each_; w += 32u) {
                        var all_ = own_[w];
                        for (uint i = 0u; i < count; i++) { all_ = all_ | read(bits + in_from[begin + i] * each_ + w); }
                        write(own_ + w, all_);
                    }
                }
                fence();

                // Every lane has written its words before one says so. There is no group without words.
                if (any(each_ == 0u)) { return; }

                // Whoever is the last before another group says that it is ready.
                var end = out_start[group + 1u];
                for (uint from = out_start[group]; from < end; from += 32u) {
                    var other = from + lane < end ? out_to[from + lane] : none;
                    var waits = other != none ? in_start[other + 1u] - in_start[other] : 0u;
                    var many = ballot(waits > {{Many}}u);
                    while (many != 0u) {
                        var to = shuffle(other, ctz(many));
                        many = many & (many - 1u);
                        for (uint w = lane; w < each_; w += 32u) {
                            var some = read(own_ + w);
                            if (some != 0u) { atomicOr(bits + to * each_ + w, some); }
                        }
                    }
                    fence();
                    if (any(each_ == 0u)) { return; }
                    if (other != none) {
                        if (atomicAddOrdered(&gone[other], 1u) + 1u == waits) { release(&queue[atomicAdd(&counters[1], 1u)], other); }
                    }
                }
            }
        }
        """;

    /// <summary>Places times warps, warps for each, words for each group, the group of each place, bits, result. How many starts each warp finds.</summary>
    public static readonly string Count = CudaLibrary.ForEach("""
        var each_ = (uint)at(2u);
        var warps = (each_ + 31u) / 32u;
        var from = words(3u)[row / warps] * each_;
        var word = row % warps * 32u;
        uint number = 0u;
        for (uint w = word; w < min(word + 32u, each_); w++) { number += popc(words(4u)[from + w]); }
        words(5u)[row] = number;
        """);

    /// <summary>Places times warps, words for each group, the group of each place, bits, where the facts of each warp begin, the values of starts, those of places, results: starts and places.</summary>
    public static readonly string Give = """
        kernel(256) {
            var rows = (uint)at(0u);
            if (is_idle()) { rows = 0u; }
            var each_ = (uint)at(1u);
            var warps = (each_ + 31u) / 32u;
            var bits = words(3u);
            var starts = words(5u);
            var from_to = words(7u);
            var to_to = words(8u);
            while (true) {
                var share = next_share((ulong)rows / 4ul + 1ul) * 4ul;
                if (share >= (ulong)rows) { break; }
                for (uint row = (uint)share; row < min((uint)share + 4u, rows); row++) {
                    var place = row / warps;
                    var word = row % warps * 32u + lane;
                    uint some = 0u;
                    if (word < each_) { some = bits[words(2u)[place] * each_ + word]; }
                    var number = (uint)popc(some);
                    var at_ = words(4u)[row] + warp_sum(number) - number;
                    var to = words(6u)[place];
                    while (some != 0u) {
                        from_to[at_] = starts[word * 32u + ctz(some)];
                        to_to[at_] = to;
                        at_ += 1u;
                        some = some & (some - 1u);
                    }
                }
            }
        }
        """;

    public static IReadOnlyList<string> All { get; } = [Enter, Number, Find, NumberGroups, Through, Plan, Begin, Ready, Close, Count, Give];
}
