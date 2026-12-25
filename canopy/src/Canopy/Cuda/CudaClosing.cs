namespace Canopy.Cuda;

/// <summary>
/// The commands for closures, whose facts say from which starts places can be reached: a row of bits for each value of the first column, one bit for each of the
/// second. What a place can be reached from is what those before it can, and where it leads is where those after it do. So once strong groups are one node each, and
/// nodes are gone through in the order of their links, each row is computed once, and a link costs one operation for 32 facts at a time. Facts one by one cost a
/// look into a table for each way to find one, and must be put in order at the end. These come in order.
/// </summary>
static class CudaClosing
{
    /// <summary>
    /// The least links, links for each place, and facts that there could be, for which rows of bits are taken. A graph with several links for each place leads from
    /// most places to most, so its lists get about as many facts as there are starts times places, each of at least 16 bytes against a bit. Setting up the rows costs about
    /// 1 ms here, which the lists of smaller graphs do not take. Measured on an RTX 4070 SUPER, 2026-12-25, in ms, lists and then bits: 8 links for each of 300 places
    /// 1.54 and 1.33, but clusters of 6 places that each need the other five, 600 places, 0.60 and 1.39, and looking at a tree of 3,200 links that then takes lists
    /// 0.79 and 0.90. So the bounds on links and facts are above where dense random graphs cross. Clusters over these bounds still lose: 9,600 places 0.80 and 1.89.
    /// </summary>
    public const int FewestLinks = 1 << 12, LinksForPlace = 4, FewestFacts = 1 << 20;

    /// <summary>How many words all links together may cost. Larger closures are often sparse, and then most of these words would be empty.</summary>
    const uint MostWork = 1u << 27;

    /// <summary>From how many links on that a node needs each other node puts in its own bits. Otherwise one block collects them.</summary>
    const uint Many = 64;

    /// <summary>
    /// Rows, values, whether they have a sign, two words that are 0: finds the least and the most among values as numbers without a sign that have the same order. The
    /// first word gets the most of their complements, which is the complement of the least.
    /// </summary>
    public static readonly string Range = CudaLibrary.ForEach("""
        var value = words(1u)[row] ^ (arg(2u) << 31);
        atomicMax(&words(3u)[0], ~value);
        atomicMax(&words(3u)[1], value);
        """);

    /// <summary>
    /// Those two words, how many numbers there may be, results: whether the distance to the least is a number for each value, which it is if the values are in a range
    /// of at most so many, how many numbers there are then, and the least.
    /// </summary>
    public static readonly string Decide = """
        kernel(256) {
            if (is_idle() || block + tid != 0u) { return; }
            var low = ~words(0u)[0];
            var high = words(0u)[1];
            var is_direct = 1ul;
            var count = 0ul;
            if (low <= high) {
                is_direct = (ulong)(high - low) < at(1u) ? 1ul : 0ul;
                count = is_direct != 0ul ? (ulong)(high - low) + 1ul : 0ul;
            }
            state[arg(2u)] = is_direct;
            state[arg(3u)] = count;
            state[arg(4u)] = (ulong)low;
        }
        """;

    /// <summary>Rows, values, whether they have a sign, the least, numbers.</summary>
    public static readonly string Direct = CudaLibrary.ForEach("words(4u)[row] = (words(1u)[row] ^ (arg(2u) << 31)) - (uint)at(3u);");

    /// <summary>Numbers, the least, whether they have a sign, values.</summary>
    public static readonly string DirectValues = CudaLibrary.ForEach("words(3u)[row] = ((uint)at(1u) + row) ^ (arg(2u) << 31);");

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

    /// <summary>Rows, the values of numbers, whether they have a sign, result: the same as numbers without one that have the same order.</summary>
    public static readonly string Turned = CudaLibrary.ForEach("words(3u)[row] = words(1u)[row] ^ (arg(2u) << 31);");

    /// <summary>Rows, their order, values, results: the values in order, and the place of each in that.</summary>
    public static readonly string Ordered = CudaLibrary.ForEach("""
        var from = words(1u)[row];
        words(3u)[row] = words(2u)[from];
        words(4u)[from] = row;
        """);

    /// <summary>Rows, what each has a number of, results of these, where the rows begin in that, how much to add. A place in one list for some of them.</summary>
    public static readonly string PutBehind = CudaLibrary.ForEach("words(2u)[(uint)at(3u) + row] = words(1u)[row] + (uint)at(4u);");

    /// <summary>Rows, how much to add, result.</summary>
    public static readonly string Count = CudaLibrary.ForEach("words(2u)[row] = (uint)at(1u) + row;");

    /// <summary>
    /// The most bytes that a run may use, places, starts, links, what was found before, result, and whether the start is the column that is kept. The result is 1 if
    /// rows of bits are taken: the graph calls for them, and they take no more than an eighth of the memory and no more work than is allowed, whatever the groups are.
    /// </summary>
    public static readonly string Choose = """
        kernel(256) {
            if (is_idle() || block + tid != 0u) { return; }
            var places = at(1u);
            var starts = at(2u);
            var links = at(3u);
            var is_first = arg(6u) != 0u;
            var words_ = ((is_first ? places : starts) + 31ul) / 32ul;
            var nodes = places + (is_first ? starts : 0ul);
            var items = is_first ? starts : places;
            var is_used = links >= FOR_PLACE * places && starts * places >= arg(7u) && words_ * nodes * 4ul <= at(0u) / 8ul && words_ * (nodes + links + at(4u) + items) <= WORK;
            state[arg(5u)] = is_used ? 1ul : 0ul;
        }
        """.Replace("FOR_PLACE", $"{LinksForPlace}ul").Replace("WORK", $"{MostWork}ul");

    /// <summary>
    /// The most bytes that a run may use, nodes, bits, links, how many rows of bits give facts, how many bits are there at first. Then results: words for each node, words of
    /// all nodes, nodes, bits that are there, links, rows times warps that one takes, and whether bits are used. All are 0 if it would take too much memory or work.
    /// </summary>
    public static readonly string Plan = """
        kernel(256) {
            if (is_idle() || block + tid != 0u) { return; }
            var words_ = (at(2u) + 31ul) / 32ul;
            var all_ = words_ * at(1u);
            var is_used = all_ != 0ul && all_ * 4ul <= at(0u) / 8ul && words_ * (at(1u) + at(3u)) <= WORK;
            state[arg(6u)] = words_;
            state[arg(7u)] = is_used ? all_ : 0ul;
            state[arg(8u)] = is_used ? at(1u) : 0ul;
            state[arg(9u)] = is_used ? at(5u) : 0ul;
            state[arg(10u)] = is_used ? at(3u) : 0ul;
            state[arg(11u)] = is_used ? at(4u) * ((words_ + 31ul) / 32ul) : 0ul;
            state[arg(12u)] = is_used ? 1ul : 0ul;
        }
        """.Replace("WORK", $"{MostWork}ul");

    /// <summary>Bits that are there at first, the node of each and which one it is, words for each node, bits.</summary>
    public static readonly string Begin = CudaLibrary.ForEach("""
        var bit = words(2u)[row];
        atomicOr(&words(4u)[words(1u)[row] * (uint)at(3u) + bit / 32u], 1u << (bit & 31u));
        """);

    /// <summary>Nodes, where the links that each needs begin, a queue, two counters. Nodes that need nothing are ready.</summary>
    public static readonly string Ready = CudaLibrary.ForEach("""
        if (words(1u)[row] == words(1u)[row + 1u]) { words(2u)[atomicAdd(&words(3u)[1], 1u)] = row; }
        """);

    /// <summary>
    /// Nodes, words for each, where the links begin of those that need each and where they lead, the same for those that each needs, how many of these are done, the queue, two
    /// counters, bits. Each block takes the next place of the queue and waits until a node is there. There are as many as nodes, and all get in, because nothing needs itself.
    /// </summary>
    public static readonly string Close = $$"""
        shared uint told_[2];
        kernel(256) {
            if (is_idle()) { return; }
            var nodes = (uint)at(0u);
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
                if (tid == 0u) {
                    var turn = atomicAdd(&counters[0], 1u);
                    uint next = none;
                    while (turn < nodes) {
                        next = acquire(&queue[turn]);
                        if (next != none) { break; }
                        pause(64u);
                    }
                    told_[0] = next;
                }
                sync();
                var node = told_[0];
                if (node == none) { break; }
                fence();
                var own_ = bits + node * each_;
                var begin = in_start[node];
                var count = in_start[node + 1u] - begin;
                if (count <= {{Many}}u && count != 0u) {
                    for (uint w = tid; w < each_; w += 256u) {
                        var all_ = own_[w];
                        for (uint i = 0u; i < count; i++) { all_ = all_ | read(bits + in_from[begin + i] * each_ + w); }
                        write(own_ + w, all_);
                    }
                }
                fence();
                sync();

                // Whoever is the last that a node needs says that it is ready.
                var end = out_start[node + 1u];
                for (uint from = out_start[node]; from < end; from += 256u) {
                    var other = from + tid < end ? out_to[from + tid] : none;
                    var needs = other != none ? in_start[other + 1u] - in_start[other] : 0u;
                    for (uint group = 0u; group < 8u; group++) {
                        var many = warp == group ? ballot(needs > {{Many}}u) : 0u;
                        if (tid == group * 32u) { told_[1] = many; }
                        sync();
                        many = told_[1];
                        sync();
                        while (many != 0u) {
                            var to = out_to[from + group * 32u + ctz(many)];
                            many = many & (many - 1u);
                            for (uint w = tid; w < each_; w += 256u) {
                                var some = read(own_ + w);
                                if (some != 0u) { atomicOr(bits + to * each_ + w, some); }
                            }
                        }
                    }
                    fence();
                    sync();
                    if (other != none) {
                        if (atomicAddOrdered(&gone[other], 1u) + 1u == needs) { release(&queue[atomicAdd(&counters[1], 1u)], other); }
                    }
                }
                sync();
            }
        }
        """;

    /// <summary>Rows times warps, words for each node, the node of each row, bits, result. How many facts each warp gives.</summary>
    public static readonly string CountBits = CudaLibrary.ForEach("""
        var each_ = (uint)at(1u);
        var warps = (each_ + 31u) / 32u;
        var from = words(2u)[row / warps] * each_;
        var word = row % warps * 32u;
        uint number = 0u;
        for (uint w = word; w < min(word + 32u, each_); w++) { number += popc(words(3u)[from + w]); }
        words(4u)[row] = number;
        """);

    /// <summary>Rows times warps, words for each node, the node of each row, bits, where the facts of each warp begin, the values of rows, those of bits, results: both columns.</summary>
    public static readonly string Give = """
        kernel(256) {
            var rows = (uint)at(0u);
            if (is_idle()) { rows = 0u; }
            var each_ = (uint)at(1u);
            var warps = (each_ + 31u) / 32u;
            var bits = words(3u);
            var values = words(6u);
            var first_to = words(7u);
            var second_to = words(8u);
            while (true) {
                var share = next_share((ulong)rows / 4ul + 1ul) * 4ul;
                if (share >= (ulong)rows) { break; }
                for (uint row = (uint)share; row < min((uint)share + 4u, rows); row++) {
                    var item = row / warps;
                    var word = row % warps * 32u + lane;
                    uint some = 0u;
                    if (word < each_) { some = bits[words(2u)[item] * each_ + word]; }
                    var number = (uint)popc(some);
                    var at_ = words(4u)[row] + warp_sum(number) - number;
                    var first = words(5u)[item];
                    while (some != 0u) {
                        first_to[at_] = first;
                        second_to[at_] = values[word * 32u + ctz(some)];
                        at_ += 1u;
                        some = some & (some - 1u);
                    }
                }
            }
        }
        """;

    public static IReadOnlyList<string> All { get; } = [Enter, Number, Find, NumberGroups, Through, Turned, Ordered, PutBehind, Count, Plan, Begin, Ready, Close, CountBits, Give, Choose, Range, Decide, Direct, DirectValues];
}
