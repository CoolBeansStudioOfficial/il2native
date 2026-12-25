namespace Canopy.WebGpu;

/// <summary>
/// The kernels for closures as rows of bits, as <c>CudaClosing</c> describes them. Threads of WebGPU may not wait for each other, so the condensed graph is gone through
/// level by level: each dispatch takes the nodes whose needs are all done, and a workgroup goes on with what it makes ready itself. Numbers in the order of values come
/// from their distance to the least of them if they are few against what names them, and otherwise from a sort.
/// </summary>
static class GpuClosing
{
    /// <summary>
    /// The least links, links for each place, and facts that there could be, for which rows of bits are taken. Each has its reason, and random programs vary all three.
    /// Links: numbering the places goes over every end of every link, and by a sort if they are far apart, and there are kernels and a loop of their own. That cost 0.2 to
    /// 0.6 ms on sparse graphs that were then left to lists, which fewer links take no longer than. For each place: lists take one step for each fact that a link passes
    /// on, a row of bits one for each 32 starts whether they are there or not, so with few links the rows are mostly empty words and the lists short. The number is
    /// CUDA's; where the two cross on WebGPU is not measured. Facts: on an RTX 4070 SUPER, 2026-12-25, rows of bits took 4.9 ms against the lists' 14 for 360,000 facts from
    /// 60,000 links, and 4.6 against 8.2 for 640,000 from 4,100, fewer than on CUDA, whose lists need no rounds.
    /// </summary>
    public const int FewestLinks = 1 << 12, LinksForPlace = 4, FewestFacts = 1 << 18;

    /// <summary>
    /// How many words all links together may cost: each is one operation, and a row of each node is as many words as there are 32 starts. Larger closures are often sparse,
    /// and then most of these words would be empty. Which number is best is not measured.
    /// </summary>
    const uint MostWork = 1u << 27;

    /// <summary>How many nodes a workgroup takes in a row at most, so that no dispatch takes too long.</summary>
    const int NodesInDispatch = 256;

    const string Common = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }

        """;

    const string Shared = """
        @group(0) @binding(0) var<storage, read_write> heap: array<atomic<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }

        """;

    static string ForEach(string body, string head = Common, string helpers = "") => head + helpers + $$"""
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row >= at(0u)) { return; }
            {{body}}
        }
        """;

    /// <summary>A kernel with one thread. The first number of its script says how much there is to do, which is one.</summary>
    static string Once(string body, string helpers = "") => Common + helpers + $$"""
        @compute @workgroup_size(1)
        fn main() {
            if (at(0u) == 0u) { return; }
            {{body}}
        }
        """;

    /// <summary>
    /// Rows, values, whether they have a sign, two words that are 0: finds the least and the most among values as numbers without a sign that have the same order. The
    /// first word gets the most of their complements, which is the complement of the least.
    /// </summary>
    public static readonly string Range = ForEach("""
        let value = atomicLoad(&heap[at(1u) + row]) ^ (script[2] << 31u);
        atomicMax(&heap[at(3u)], ~value);
        atomicMax(&heap[at(3u) + 1u], value);
        """, Shared);

    /// <summary>One, those two words, how many numbers there may be, results: whether the distance to the least is a number for each, how many there are then, and the least.</summary>
    public static readonly string Decide = Once("""
        let low = ~heap[at(1u)];
        let high = heap[at(1u) + 1u];
        var is_direct = 1u;
        var count = 0u;
        if (low <= high) {
            is_direct = select(0u, 1u, high - low < at(2u));
            count = select(0u, high - low + 1u, is_direct != 0u);
        }
        heap[at(3u)] = is_direct;
        heap[at(3u) + 1u] = count;
        heap[at(3u) + 2u] = low;
        """);

    /// <summary>Rows, values, whether they have a sign, what <see cref="Decide"/> found, numbers.</summary>
    public static readonly string Direct = ForEach("""
        heap[at(4u) + row] = (heap[at(1u) + row] ^ (script[2] << 31u)) - heap[at(3u) + 2u];
        """);

    /// <summary>Numbers, what <see cref="Decide"/> found, whether they have a sign, values.</summary>
    public static readonly string DirectValues = ForEach("""
        heap[at(3u) + row] = (heap[at(1u) + 2u] + row) ^ (script[2] << 31u);
        """);

    /// <summary>Rows, values, where they go in all of them, all of them, whether they have a sign. Turned so that their order is that of numbers without a sign.</summary>
    public static readonly string Turned = ForEach("""
        heap[at(3u) + at(2u) + row] = heap[at(1u) + row] ^ (script[4] << 31u);
        """);

    /// <summary>Rows, values, their order, flags: whether the value at this place is another one than the one before.</summary>
    public static readonly string Heads = ForEach("""
        var is_head = 1u;
        if (row != 0u) { is_head = select(0u, 1u, heap[at(1u) + heap[at(2u) + row]] != heap[at(1u) + heap[at(2u) + row - 1u]]); }
        heap[at(3u) + row] = is_head;
        """);

    /// <summary>Rows, values, their order, flags, how many flags come before each, numbers, the values of numbers, whether they have a sign.</summary>
    public static readonly string Number = ForEach("""
        let from_ = heap[at(2u) + row];
        let is_head = heap[at(3u) + row];
        let number = heap[at(4u) + row] + is_head - 1u;
        heap[at(5u) + from_] = number;
        if (is_head != 0u) { heap[at(6u) + number] = heap[at(1u) + from_] ^ (script[7] << 31u); }
        """);

    /// <summary>Rows, source, where to begin in it, target, where to begin in that, how much to add.</summary>
    public static readonly string Copy = ForEach("heap[at(3u) + at(4u) + row] = heap[at(1u) + at(2u) + row] + at(5u);");

    /// <summary>Rows, how much to add, result.</summary>
    public static readonly string Count = ForEach("heap[at(2u) + row] = at(1u) + row;");

    const string Saturating = """
        fn plus(a: u32, b: u32) -> u32 { return select(a + b, 0xffffffffu, a + b < a); }

        """;

    /// <summary>
    /// One, places, starts, links, what was found before, the most words that a run may use, whether the start is the column that is kept, the fewest facts, result, the least links for each place. The result is 1 if
    /// rows of bits are taken: the graph calls for them, and they take no more than an eighth of the memory and no more work than is allowed, whatever the groups are.
    /// </summary>
    public static readonly string Choose = Once("""
        let places = at(1u);
        let starts = at(2u);
        let links = at(3u);
        let is_first = script[6] != 0u;
        let words = (select(starts, places, is_first) + 31u) / 32u;
        let nodes = plus(places, select(0u, starts, is_first));
        let items = select(places, starts, is_first);
        let fewest = script[7];
        var is_used = script[9] == 0u || places <= links / max(script[9], 1u);
        is_used = is_used && (fewest == 0u || (places > 0u && starts >= (fewest - 1u) / places + 1u));
        is_used = is_used && (nodes == 0u || words <= at(5u) / 8u / nodes);
        let work = plus(plus(nodes, links), plus(at(4u), items));
        is_used = is_used && words <= MOST_WORK / max(work, 1u);
        heap[at(8u)] = select(0u, 1u, is_used);
        """.Replace("MOST_WORK", $"{MostWork}u"), Saturating);

    /// <summary>Rows, the first of the group of each, flags: whether a row is that first one.</summary>
    public static readonly string Firsts = ForEach("heap[at(2u) + row] = select(0u, 1u, heap[at(1u) + row] == row);");

    /// <summary>
    /// One, nodes, bits, links, how many rows of bits give facts, how many bits are there at first, the most words that a run may use, results: words for each node, words of all nodes,
    /// nodes, bits that are there, links, rows times parts of 32 words that give facts, and whether bits are used. All after the first are 0 if it would take too much memory or work.
    /// </summary>
    public static readonly string Plan = Once("""
        let nodes = at(1u);
        let words = (at(2u) + 31u) / 32u;
        let all_ = at(3u);
        let is_used = nodes != 0u && words != 0u && words <= at(6u) / 8u / nodes && words <= MOST_WORK / max(plus(nodes, all_), 1u);
        let out_ = at(7u);
        heap[out_] = words;
        heap[out_ + 1u] = select(0u, words * nodes, is_used);
        heap[out_ + 2u] = select(0u, nodes, is_used);
        heap[out_ + 3u] = select(0u, at(5u), is_used);
        heap[out_ + 4u] = select(0u, all_, is_used);
        heap[out_ + 5u] = select(0u, at(4u) * ((words + 31u) / 32u), is_used);
        heap[out_ + 6u] = select(0u, 1u, is_used);
        """.Replace("MOST_WORK", $"{MostWork}u"), Saturating);

    /// <summary>Bits that are there at first, the node of each and which one it is, words for each node, bits.</summary>
    public static readonly string Begin = ForEach("""
        let bit = atomicLoad(&heap[at(2u) + row]);
        atomicOr(&heap[at(4u) + atomicLoad(&heap[at(1u) + row]) * at(3u) + bit / 32u], 1u << (bit & 31u));
        """, Shared);

    /// <summary>Nodes, where the links that each needs begin, a queue, how many are in it. Nodes that need nothing are ready.</summary>
    public static readonly string Ready = ForEach("""
        if (atomicLoad(&heap[at(1u) + row]) == atomicLoad(&heap[at(1u) + row + 1u])) { atomicStore(&heap[at(2u) + atomicAdd(&heap[at(3u)], 1u)], row); }
        """, Shared);

    /// <summary>
    /// Nodes of this level, the queue, where the level begins in it, words for each node, where the links begin of those that each needs and where they lead, the same for those that need each,
    /// how many of these are done, how many are in the queue, bits, when and by whom each node was done, and the round, nodes in all. A workgroup takes one node of the level, adds the rows of
    /// all that it needs to its own, and says of each that needs it that one more is done. Whoever is the last is ready. The workgroup goes on with one of those, if all that it needs was done
    /// before this dispatch or by the group itself, which alone it sees. The others wait in the queue.
    /// </summary>
    public static readonly string Walk = Shared + $$"""
        const none = 0xffffffffu;
        var<workgroup> pick: atomic<u32>;
        var<workgroup> bad: atomic<u32>;
        var<workgroup> next_: u32;

        fn enter(node: u32) { atomicStore(&heap[at(9u) + atomicAdd(&heap[at(10u)], 1u)], node); }

        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let index = group.y * 32768u + group.x;
            let words = at(3u);
            let in_start = at(4u);
            let in_from = at(5u);
            let out_start = at(6u);
            let out_to = at(7u);
            let gone = at(8u);
            let queue = at(1u);
            let bits = at(11u);
            let stamps = at(12u);
            let round = at(13u);
            let nodes = at(14u);
            if (member == 0u) {
                next_ = none;
                if (index < at(0u)) { next_ = atomicLoad(&heap[queue + at(2u) + index]); }
            }
            var node = workgroupUniformLoad(&next_);
            var steps = 0u;
            while (node != none) {
                if (member == 0u) {
                    atomicStore(&heap[stamps + node], round);
                    atomicStore(&heap[stamps + nodes + node], index + 1u);
                    atomicStore(&pick, none);
                    atomicStore(&bad, 0u);
                }
                workgroupBarrier();
                let own = bits + node * words;
                let begin = atomicLoad(&heap[in_start + node]);
                let end = atomicLoad(&heap[in_start + node + 1u]);
                for (var i = begin; i < end; i++) {
                    let from_ = bits + atomicLoad(&heap[in_from + i]) * words;
                    for (var w = member; w < words; w += 64u) {
                        let some = atomicLoad(&heap[from_ + w]);
                        if (some != 0u) { atomicStore(&heap[own + w], atomicLoad(&heap[own + w]) | some); }
                    }
                }
                storageBarrier();

                let last = atomicLoad(&heap[out_start + node + 1u]);
                for (var i = atomicLoad(&heap[out_start + node]) + member; i < last; i += 64u) {
                    let other = atomicLoad(&heap[out_to + i]);
                    let needs = atomicLoad(&heap[in_start + other + 1u]) - atomicLoad(&heap[in_start + other]);
                    if (atomicAdd(&heap[gone + other], 1u) + 1u == needs) {
                        let had = atomicExchange(&pick, other);
                        if (had != none) { enter(had); }
                    }
                }
                workgroupBarrier();

                let chosen = atomicLoad(&pick);
                if (chosen != none) {
                    let until = atomicLoad(&heap[in_start + chosen + 1u]);
                    for (var i = atomicLoad(&heap[in_start + chosen]) + member; i < until; i += 64u) {
                        let needed = atomicLoad(&heap[in_from + i]);
                        let when_ = atomicLoad(&heap[stamps + needed]);
                        if (!(when_ != 0u && when_ < round) && !(when_ == round && atomicLoad(&heap[stamps + nodes + needed]) == index + 1u)) { atomicStore(&bad, 1u); }
                    }
                }
                workgroupBarrier();
                steps++;
                if (member == 0u) {
                    next_ = none;
                    if (chosen != none) {
                        if (atomicLoad(&bad) == 0u && steps < {{NodesInDispatch}}u) { next_ = chosen; }
                        else { enter(chosen); }
                    }
                }
                node = workgroupUniformLoad(&next_);
            }
        }
        """;

    /// <summary>Rows times parts, words for each node, the node of each row, bits, result. How many facts each part of 32 words of a row gives.</summary>
    public static readonly string CountBits = ForEach("""
        let words = at(1u);
        let parts = (words + 31u) / 32u;
        let from_ = at(3u) + heap[at(2u) + row / parts] * words;
        let first = row % parts * 32u;
        var number = 0u;
        for (var w = first; w < min(first + 32u, words); w++) { number += countOneBits(heap[from_ + w]); }
        heap[at(4u) + row] = number;
        """);

    /// <summary>Rows times parts, words for each node, the node of each row, bits, where the facts of each part begin, the values of rows, those of bits, results: both columns.</summary>
    public static readonly string Give = ForEach("""
        let words = at(1u);
        let parts = (words + 31u) / 32u;
        let item = row / parts;
        let from_ = at(3u) + heap[at(2u) + item] * words;
        let first = row % parts * 32u;
        var place = heap[at(4u) + row];
        let value = heap[at(5u) + item];
        for (var w = first; w < min(first + 32u, words); w++) {
            var some = heap[from_ + w];
            while (some != 0u) {
                heap[at(7u) + place] = value;
                heap[at(8u) + place] = heap[at(6u) + w * 32u + countTrailingZeros(some)];
                place++;
                some &= some - 1u;
            }
        }
        """);

    public static IReadOnlyList<string> All { get; } = [Range, Decide, Direct, DirectValues, Turned, Heads, Number, Copy, Count, Choose, Firsts, Plan, Begin, Ready, Walk, CountBits, Give];
}
