namespace Canopy.WebGpu;

/// <summary>
/// Kernels that find shortcuts for values that spread along long chains. Wherever only one way leads to a link, or two of which one comes
/// from where the link goes, whatever comes along the link came that way. So such links form chains. Some links are picked, and those that end a
/// chain. Each goes back to the last one before it, and then all of them go on from there at once, so the distance doubles (Helman
/// and JaJa, 1999, for lists). Then each knows where its chain begins and what becomes of a value on the whole way, which is a
/// shortcut. The ends of chains are the links of a smaller graph, for which the same is done again as long as it gets much smaller, so branches
/// disappear too (rake and compress, as in Miller and Reif, 1985).
/// </summary>
/// <remarks>
/// Shortcuts only add to the links there are, so nothing depends on them but the time. What a way does to a value is three words: the
/// least that it gives, which it gives for every word up to the first of them, and the most. Every link and every shortcut has five words: from, to, and those three. The rows
/// of all facts have numbers one after another. Of all values the smallest is the best here.
/// </remarks>
static class GpuShortcuts
{
    /// <summary>One of so many links is picked. Between two of those values go on by one row in each round.</summary>
    const int OneOf = 8;

    /// <summary>The numbers that have a meaning in what comes before a link: that it is the first of its chain, or that only its way back comes before it.</summary>
    const string Declarations = """
        @group(0) @binding(0) var<storage, read_write> heap: array<atomic<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        const none = 0xffffffffu;
        const begins = 0xfffffffeu;
        const turns = 0xfffffffdu;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn load(place: u32) -> u32 { return atomicLoad(&heap[place]); }

        """;

    /// <summary>How one way of values follows another.</summary>
    const string Ways = """
        struct Way { first: u32, least: u32, most: u32 }
        fn changed(way: Way, word: u32) -> u32 {
            let further = select(0u, word - way.first, word > way.first);
            return select(way.least + further, way.most, further >= way.most - way.least);
        }
        fn way_at(place: u32) -> Way { return Way(load(place), load(place + 1u), load(place + 2u)); }
        fn after(before: Way, way: Way) -> Way {
            let least = changed(way, before.least);
            let most = changed(way, before.most);
            return Way(select(before.first + select(0u, way.first - before.least, way.first > before.least), 0u, least == most), least, most);
        }

        """;

    static string ForEach(string body, string helpers = "", string before = "", string after = "") => Declarations + helpers + $$"""

        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            {{before}}
            if (row < at(0u)) { each(row); }
            {{after}}
        }

        fn each(row: u32) {
            {{body}}
        }
        """;

    /// <summary>For the kernel in which values spread: goes along the shortcuts of a row. Its function <c>come(to_, word)</c> takes what comes to a row of any fact.</summary>
    /// <remarks>Its script: the phase, the two lists of hubs, the first shortcut of each row, all of them, each with where it leads and three words, how many there are, and the numbers of the facts' first rows.</remarks>
    public const string Along = """
        var<private> shortcut_starts: u32;
        var<private> shortcuts: u32;
        fn shortcuts_of(part: u32, row: u32) -> u32 {
            if (shortcut_starts == 0u) { return 0u; }
            let place = shortcut_starts - 1u + state[script[6u + part]] + row;
            return atomicLoad(&heap[place + 1u]) - atomicLoad(&heap[place]);
        }
        fn go_far(part: u32, row: u32, number: u32, word: u32) {
            let shortcut = shortcuts + 4u * (atomicLoad(&heap[shortcut_starts - 1u + state[script[6u + part]] + row]) + number);
            let first = atomicLoad(&heap[shortcut + 1u]);
            let least = atomicLoad(&heap[shortcut + 2u]);
            let most = atomicLoad(&heap[shortcut + 3u]);
            let further = select(0u, word - first, word > first);
            come(atomicLoad(&heap[shortcut]), select(least + further, most, further >= most - least));
        }

        """;

    /// <summary>What the kernel in which values spread does first.</summary>
    public const string FindShortcuts = "    shortcut_starts = select(0u, state[script[3]] + 1u, state[script[5]] != 0u);\n    shortcuts = state[script[4]];\n";

    /// <summary>
    /// How many threads look at four rows each, which are one group, a word that counts, then the lists of links: the rows of the fact that they are for, and where the links of
    /// each begin or 0 if each has one. Says whether of rows that something waits for, at least half have no more than two such links.
    /// </summary>
    public static readonly string Look = ForEach("""
        var few = 0;
        for (var i = 3u; i < 3u + 2u * script[2]; i += 2u) {
            let rows = at(i);
            if (rows == 0u) { continue; }
            for (var number = row; number < 256u; number += 64u) {
                var degree = 0u;
                for (var j = 3u; j < 3u + 2u * script[2]; j += 2u) {
                    if (script[j] != script[i]) { continue; }
                    if (script[j + 1u] == 0u) { degree++; continue; }
                    let place = at(j + 1u) + (number * 0x9E3779B1u) % rows;
                    degree += load(place + 1u) - load(place);
                }
                if (degree > 2u) { few--; } else if (degree != 0u) { few++; }
            }
        }
        atomicAdd(&sum, few);
        """, "var<workgroup> sum: atomic<i32>;", after: """
        workgroupBarrier();
        if (member == 0u && atomicLoad(&sum) >= 0) { atomicStore(&heap[at(1u)], 1u); }
        """);

    /// <summary>Rows, what is known of them, their words or 0, what turns those round, the number of the first, the best words of all rows.</summary>
    public static readonly string Begin = ForEach("""
        let is_known = ((load(at(1u) + (row >> 5u)) >> (row & 31u)) & 1u) != 0u;
        var word = 0u;
        if (script[2] != 0u) { word = load(at(2u) + row) ^ script[3]; }
        atomicStore(&heap[at(5u) + at(4u) + row], select(none, word, is_known));
        """);

    /// <summary>
    /// Links, where they are, which of them count, whether those are only some, what comes before each, whether anything comes after it, what leads
    /// to each row. Every link that counts begins as the first of its chain.
    /// </summary>
    public static readonly string Clear = ForEach("""
        let link = at(1u) + 5u * row;
        var counts = load(link + 1u) != none;
        if (at(3u) != 0u) { if (load(at(2u) + row) == 0u) { counts = false; } }
        atomicStore(&heap[at(4u) + row], select(none, begins, counts));
        atomicStore(&heap[at(5u) + row], 0u);
        if (!counts) { return; }
        for (var i = 0u; i < 2u; i++) {
            let into = at(6u) + 3u * load(link + i);
            atomicStore(&heap[into], 0u);
            atomicStore(&heap[into + 1u], none);
            atomicStore(&heap[into + 2u], 0u);
        }
        """);

    /// <summary>The same. For each row how many links lead to it, and the first and the last of them.</summary>
    public static readonly string Arrive = ForEach("""
        if (load(at(4u) + row) == none) { return; }
        let into = at(6u) + 3u * load(at(1u) + 5u * row + 1u);
        atomicAdd(&heap[into], 1u);
        atomicMin(&heap[into + 1u], row);
        atomicMax(&heap[into + 2u], row);
        """);

    /// <summary>The same. Finds the one link before each, if there is only one but for a way back.</summary>
    public static readonly string Connect = ForEach("""
        if (load(at(4u) + row) == none) { return; }
        let links = at(1u);
        let to_ = load(links + 5u * row + 1u);
        let into = at(6u) + 3u * load(links + 5u * row);
        let count = load(into);
        if (count == 0u || count > 2u) { return; }
        let one = load(into + 1u);
        let other = load(into + 2u);
        let returns = load(links + 5u * one) == to_;
        var before = begins;
        if (count == 1u) {
            before = select(one, turns, returns);
        } else {
            let also = load(links + 5u * other) == to_;
            if (returns && also) { before = turns; } else if (returns) { before = other; } else if (also) { before = one; }
        }
        atomicStore(&heap[at(4u) + row], before);
        if (before < turns) { atomicOr(&heap[at(5u) + before], 1u); }
        """);

    /// <summary>
    /// The same, and three words that count: all links, those that end a chain, and those that are picked or do, which are posts. Such a one gets a second bit.
    /// </summary>
    public static readonly string Tally = ForEach("""
        let before = load(at(4u) + row);
        let had = load(at(5u) + row);
        if (before == none) { return; }
        atomicAdd(&all_links, 1u);
        if (had == 0u) { atomicAdd(&ends, 1u); }
        var mixed = (row ^ (row >> 15u)) * 0x85EBCA6Bu;
        mixed = ((mixed ^ (mixed >> 13u)) * 0xC2B2AE35u) >> 24u;
        if (had == 0u || (before < turns && mixed < PICKED)) {
            atomicAdd(&posts, 1u);
            atomicStore(&heap[at(5u) + row], had | 2u);
        }
        """.Replace("PICKED", $"{256 / OneOf}u"), "var<workgroup> all_links: atomic<u32>;\nvar<workgroup> ends: atomic<u32>;\nvar<workgroup> posts: atomic<u32>;", after: """
        workgroupBarrier();
        if (member == 0u && atomicLoad(&all_links) != 0u) {
            atomicAdd(&heap[at(7u)], atomicLoad(&all_links));
            atomicAdd(&heap[at(7u) + 1u], atomicLoad(&ends));
            atomicAdd(&heap[at(7u) + 2u], atomicLoad(&posts));
        }
        """);

    const string IsPost = "(heap[at(1u) + row] >> 1u) & 1u";

    public static readonly string ReducePosts = GpuCommands.ReduceOf("(heap[place + row] >> 1u) & 1u");

    /// <summary>Links, whether anything comes after each and whether it is a post, places, posts. Lists them, with the highest bit for ends, and says of each which it is.</summary>
    public static readonly string List = GpuCommands.Placed("""
        heap[at(3u) + place] = select(row, row | 0x80000000u, (heap[at(1u) + row] & 1u) == 0u);
        heap[at(1u) + row] = place + 4u;
        """, IsPost);

    /// <summary>
    /// Posts, the list of them, links, what comes before each, which post it is, the best words, ways. Goes back to the last post. A way is that post or, with the highest bit, the
    /// row where the chain begins, or all ones if that is of no use. Then come its three words, and the best that comes from any row between.
    /// </summary>
    public static readonly string Walk = ForEach("""
        var link = load(at(1u) + row) & 0x7fffffffu;
        let links = at(2u);
        let best = at(5u);
        var way = way_at(links + 5u * link + 2u);
        var word = load(best + load(links + 5u * link));
        var comes = none;
        if (word != none) { comes = changed(way, word); }
        var end = none;
        for (var step = 0u; step < 1024u; step++) {
            let before = load(at(3u) + link);
            if (before >= turns) {
                if (before == begins) { end = load(links + 5u * link) | 0x80000000u; }
                break;
            }
            let post = load(at(4u) + before);
            if (post >= 4u) {
                end = post - 4u;
                break;
            }
            link = before;
            way = after(way_at(links + 5u * link + 2u), way);
            word = load(best + load(links + 5u * link));
            if (word != none) { comes = min(comes, changed(way, word)); }
        }
        let result = at(6u) + 5u * row;
        atomicStore(&heap[result], end);
        atomicStore(&heap[result + 1u], way.first);
        atomicStore(&heap[result + 2u], way.least);
        atomicStore(&heap[result + 3u], way.most);
        atomicStore(&heap[result + 4u], comes);
        """, Ways);

    /// <summary>Posts, ways, the next ways.</summary>
    public static readonly string Double = ForEach("""
        let mine = at(1u) + 5u * row;
        let next = at(2u) + 5u * row;
        var end = load(mine);
        var way = way_at(mine + 1u);
        var comes = load(mine + 4u);
        if (end >> 31u == 0u) {
            let other = at(1u) + 5u * end;
            let word = load(other + 4u);
            if (word != none) { comes = min(comes, changed(way, word)); }
            end = load(other);
            way = after(way_at(other + 1u), way);
        }
        atomicStore(&heap[next], end);
        atomicStore(&heap[next + 1u], way.first);
        atomicStore(&heap[next + 2u], way.least);
        atomicStore(&heap[next + 3u], way.most);
        atomicStore(&heap[next + 4u], comes);
        """, Ways);

    /// <summary>Posts, the list of them, links, ways, the best words, flags. Gives each the best that comes from its chain, and says which are shortcuts.</summary>
    public static readonly string Give = ForEach("""
        let way = at(3u) + 5u * row;
        let to_ = load(at(2u) + 5u * (load(at(1u) + row) & 0x7fffffffu) + 1u);
        let end = load(way);
        let comes = load(way + 4u);
        if (comes != none) { atomicMin(&heap[at(4u) + to_], comes); }
        atomicStore(&heap[at(5u) + row], select(0u, 1u, end >> 31u != 0u && end != none && (end & 0x7fffffffu) != to_));
        """);

    /// <summary>Posts, flags, places, the list of them, links, ways, shortcuts, which of those are ends, how many there are before these.</summary>
    public static readonly string Shorten = GpuCommands.Placed("""
        let way = at(5u) + 5u * row;
        let post = heap[at(3u) + row];
        let to_ = at(6u) + 5u * (at(8u) + place);
        heap[to_] = heap[way] & 0x7fffffffu;
        heap[to_ + 1u] = heap[at(4u) + 5u * (post & 0x7fffffffu) + 1u];
        heap[to_ + 2u] = heap[way + 1u];
        heap[to_ + 3u] = heap[way + 2u];
        heap[to_ + 4u] = heap[way + 3u];
        heap[at(7u) + at(8u) + place] = post >> 31u;
        """);

    /// <summary>Shortcuts, where they are, how many each row has.</summary>
    public static readonly string Count = ForEach("atomicAdd(&heap[at(2u) + load(at(1u) + 5u * row)], 1u);");

    /// <summary>The same, where those of each row begin, all of them in that order. The counts are zero afterwards.</summary>
    public static readonly string Order = ForEach("""
        let from_ = at(1u) + 5u * row;
        let owner = load(from_);
        let to_ = at(4u) + 4u * (load(at(3u) + owner) + atomicSub(&heap[at(2u) + owner], 1u) - 1u);
        for (var i = 0u; i < 4u; i++) { atomicStore(&heap[to_ + i], load(from_ + i + 1u)); }
        """);

    /// <summary>
    /// Words of bits, rows, what is known, what is new, the number of the first row, the best words, their words or 0, what turns those round. What became known or
    /// better is new, and so is everything that is known, because shortcuts wait for it.
    /// </summary>
    public static readonly string End = ForEach("""
        var bits = load(at(2u) + row);
        for (var i = 0u; i < 32u && row * 32u + i < at(1u); i++) {
            let word = load(at(5u) + at(4u) + row * 32u + i);
            if (word == none) { continue; }
            bits |= 1u << i;
            if (script[6] != 0u) { atomicStore(&heap[at(6u) + row * 32u + i], word ^ script[7]); }
        }
        atomicStore(&heap[at(2u) + row], bits);
        atomicStore(&heap[at(3u) + row], bits);
        """);

    public static IReadOnlyList<string> All { get; } = [Look, Begin, Clear, Arrive, Connect, Tally, ReducePosts, List, Walk, Double, Give, Shorten, Count, Order, End];
}
