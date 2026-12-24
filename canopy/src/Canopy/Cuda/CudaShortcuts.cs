namespace Canopy.Cuda;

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
static class CudaShortcuts
{
    /// <summary>One of so many links is picked. Between two of those values go on step by step, which takes longer than doubling once more over twice as many.</summary>
    const int OneOf = 8;

    /// <summary>How one way of values follows another.</summary>
    static readonly string Common = $$"""
        const uint BEGINS = 0xfffffffeu;
        const uint TURNS = 0xfffffffdu;
        uint changed_by(uint* way, uint word) {
            var further = word > way[0] ? word - way[0] : 0u;
            return further >= way[2] - way[1] ? way[2] : way[1] + further;
        }
        struct Way { uint first; uint least; uint most; };
        uint changed(Way way, uint word) {
            var further = word > way.first ? word - way.first : 0u;
            return further >= way.most - way.least ? way.most : way.least + further;
        }
        Way way_of(uint* words_) {
            Way way;
            way.first = words_[0];
            way.least = words_[1];
            way.most = words_[2];
            return way;
        }
        Way after(Way before, Way way) {
            Way both;
            both.least = changed(way, before.least);
            both.most = changed(way, before.most);
            both.first = both.least == both.most ? 0u : before.first + (way.first > before.least ? way.first - before.least : 0u);
            return both;
        }
        bool is_picked(uint link) {
            var mixed = (link ^ (link >> 15)) * 0x85EBCA6Bu;
            return ((mixed ^ (mixed >> 13)) * 0xC2B2AE35u) >> 24 < {{256 / OneOf}}u;
        }
        bool is_post(uint before, uint had, uint link) { return before != none && (had == 0u || (before < TURNS && is_picked(link))); }

        """;

    /// <summary>
    /// For the kernels that write the links of a rule. Their script: links, where all links are, how many are before these, the numbers of the
    /// first rows of the fact that it waits for and of the one it gives, and how many rows those have.
    /// </summary>
    public const string StoreLink = """
        void store_link(uint row, uint from, uint to, uint first, uint least, uint most) {
            var link = words(1u) + 5ul * (at(2u) + row);
            var is_link = from < (uint)at(5u) && to < (uint)at(6u) && from + (uint)at(3u) != to + (uint)at(4u);
            link[0] = from + (uint)at(3u);
            link[1] = is_link ? to + (uint)at(4u) : none;
            link[2] = first;
            link[3] = least;
            link[4] = most;
        }

        """;

    /// <summary>For the kernel in which values spread: goes along the shortcuts of a row.</summary>
    /// <param name="script">Where in its script are the first shortcut of each row, all of them, each with where it leads and three words, how many there are, and the numbers of the facts' first rows.</param>
    /// <param name="arrive">What to do with a <c>word</c> that comes <c>to</c> a row of any fact.</param>
    public static string Along(string script, string arrive) => $$"""
        own uint* shortcut_starts;
        own uint* shortcuts;
        own bool has_shortcuts;
        void find_shortcuts() {
            has_shortcuts = state[arg({{script}} + 2u)] != 0ul;
            shortcut_starts = (uint*)state[arg({{script}})];
            shortcuts = (uint*)state[arg({{script}} + 1u)];
        }
        uint shortcuts_of(uint part, uint row) {
            if (!has_shortcuts) { return 0u; }
            var place = (uint)state[arg({{script}} + 3u + part)] + row;
            return shortcut_starts[place + 1u] - shortcut_starts[place];
        }
        void arrive(uint to, uint word) {
        {{arrive}}
        }
        void go_far(uint part, uint row, uint number, uint word) {
            var shortcut = shortcuts + 4ul * (shortcut_starts[(uint)state[arg({{script}} + 3u + part)] + row] + number);
            var further = word > shortcut[1] ? word - shortcut[1] : 0u;
            arrive(shortcut[0], further >= shortcut[3] - shortcut[2] ? shortcut[3] : shortcut[2] + further);
        }

        """;

    /// <summary>For the same kernel: whether of some rows that something waits for, at least half have no more than two such links.</summary>
    /// <param name="rows">Gives the number of <c>rows</c> of a <c>part</c>.</param>
    public static string HasChains(string parts, string rows) => $$"""
        bool has_chains() {
            uint few = 0u;
            uint many = 0u;
            for (uint i = 0u; i < 8u; i++) {
                var number = i * 32u + lane;
                var part = number % {{parts}}u;
                uint rows = 0u;
                {{rows}}
                if (rows == 0u) { continue; }
                var degree = waiting(part, (number * 0x9E3779B1u) % rows);
                if (degree > 2u) { many += 1u; } else if (degree != 0u) { few += 1u; }
            }
            return shuffle(warp_sum(few), 31u) >= shuffle(warp_sum(many), 31u);
        }
        """;

    /// <summary>Rows, what is known of them, their words or 0, what turns those round, the number of the first, the best words of all rows.</summary>
    public static readonly string Begin = CudaLibrary.ForEach("""
        var is_known = (words(1u)[row >> 5] >> (row & 31u) & 1u) != 0u;
        words(5u)[(uint)at(4u) + row] = !is_known ? none : arg(2u) == 0u ? 0u : words(2u)[row] ^ arg(3u);
        """);

    /// <summary>
    /// Links, where they are, which of them count or nothing if all do, what comes before each, whether anything comes after it, what leads to each row. Every
    /// link that counts begins as the first of its chain.
    /// </summary>
    public static readonly string Clear = CudaLibrary.ForEach("""
        var link = words(1u) + 5ul * row;
        var counts = link[1] != none;
        if (at(2u) != 0ul) { if (words(2u)[row] == 0u) { counts = false; } }
        words(3u)[row] = counts ? BEGINS : none;
        words(4u)[row] = 0u;
        if (!counts) { return; }
        for (uint i = 0u; i < 2u; i++) {
            var into = words(5u) + 3ul * link[i];
            into[0] = 0u;
            into[1] = none;
            into[2] = 0u;
        }
        """, Common);

    /// <summary>The same. For each row how many links lead to it, and the first and the last of them.</summary>
    public static readonly string Arrive = CudaLibrary.ForEach("""
        if (words(3u)[row] == none) { return; }
        var into = words(5u) + 3ul * words(1u)[5ul * row + 1ul];
        atomicAdd(into, 1u);
        atomicMin(into + 1, row);
        atomicMax(into + 2, row);
        """);

    /// <summary>The same. Finds the one link before each, if there is only one but for a way back.</summary>
    public static readonly string Connect = CudaLibrary.ForEach("""
        if (words(3u)[row] == none) { return; }
        var links = words(1u);
        var from = links[5ul * row];
        var to = links[5ul * row + 1ul];
        var into = words(5u) + 3ul * from;
        var count = into[0];
        if (count == 0u || count > 2u) { return; }
        var one = into[1];
        var other = into[2];
        var returns = links[5ul * one] == to;
        var before = BEGINS;
        if (count == 1u) { before = returns ? TURNS : one; }
        else {
            var also = links[5ul * other] == to;
            if (returns && also) { before = TURNS; }
            else if (returns) { before = other; }
            else if (also) { before = one; }
        }
        words(3u)[row] = before;
        if (before < TURNS) { write(words(4u) + before, 1u); }
        """, Common);

    /// <summary>The same, and where the state counts all links, those that end a chain, and those that are picked or do.</summary>
    public static readonly string Tally = "own uint all_links; own uint ends; own uint posts;\n" + CudaLibrary.ForEach(
        """
        var before = words(3u)[row];
        var had = words(4u)[row];
        if (before != none) {
            all_links += 1u;
            if (had == 0u) { ends += 1u; }
        }
        if (is_post(before, had, row)) { posts += 1u; }
        """, Common, after: """
        all_links = shuffle(warp_sum(all_links), 31u);
        ends = shuffle(warp_sum(ends), 31u);
        posts = shuffle(warp_sum(posts), 31u);
        if (lane == 0u && all_links != 0u) {
            atomicAdd(&state[arg(6u)], (ulong)all_links);
            atomicAdd(&state[arg(7u)], (ulong)ends);
            atomicAdd(&state[arg(8u)], (ulong)posts);
        }
        """);

    /// <summary>Its part of an epoch, links, what comes before each, whether anything comes after it, posts. Lists them, with the highest bit for ends.</summary>
    public static readonly string List = CudaLibrary.Chain(
        "at(1u)", "return is_post(words(2u)[row], words(3u)[row], row) ? 1u : 0u;",
        """
        if (value != 0u) {
            words(4u)[place] = words(3u)[row] == 0u ? row | 0x80000000u : row;
            words(3u)[row] = place + 2u;
        }
        """, "", isFlag: true, helpers: Common);

    /// <summary>
    /// Posts, the list of them, links, what comes before each, which post it is, the best words, ways. Goes back to the last post. A way is that post or, with the highest bit, the
    /// row where the chain begins, or all ones if that is of no use. Then come its three words, and the best that comes from any row between.
    /// </summary>
    public static readonly string Walk = CudaLibrary.ForEach("""
        var link = words(1u)[row] & 0x7fffffffu;
        var links = words(2u);
        var best = words(5u);
        var way = way_of(links + 5ul * link + 2);
        var word = best[links[5ul * link]];
        var comes = word == none ? none : changed(way, word);
        var end = none;
        for (uint step = 0u; step < 1024u; step++) {
            var before = words(3u)[link];
            if (before >= TURNS) {
                if (before == BEGINS) { end = links[5ul * link] | 0x80000000u; }
                break;
            }
            var post = words(4u)[before];
            if (post >= 2u) {
                end = post - 2u;
                break;
            }
            link = before;
            way = after(way_of(links + 5ul * link + 2), way);
            word = best[links[5ul * link]];
            if (word != none) { comes = min(comes, changed(way, word)); }
        }
        var result = words(6u) + 5ul * row;
        result[0] = end;
        result[1] = way.first;
        result[2] = way.least;
        result[3] = way.most;
        result[4] = comes;
        """, Common);

    /// <summary>Posts, ways, the next ways, whether any of those still leads to a post.</summary>
    public static readonly string Double = CudaLibrary.ForEach("""
        var mine = words(1u) + 5ul * row;
        var next = words(2u) + 5ul * row;
        var end = mine[0];
        var way = way_of(mine + 1);
        var comes = mine[4];
        if (end >> 31 == 0u) {
            var other = words(1u) + 5ul * end;
            if (other[4] != none) { comes = min(comes, changed(way, other[4])); }
            end = other[0];
            way = after(way_of(other + 1), way);
            if (end >> 31 == 0u) { if (read(words(3u)) == 0u) { write(words(3u), 1u); } }
        }
        next[0] = end;
        next[1] = way.first;
        next[2] = way.least;
        next[3] = way.most;
        next[4] = comes;
        """, Common);

    /// <summary>Posts, the list of them, links, ways, the best words. Gives each the best that comes from its chain.</summary>
    public static readonly string Give = CudaLibrary.ForEach("""
        var comes = words(3u)[5ul * row + 4ul];
        if (comes != none) { atomicMin(words(4u) + words(2u)[5ul * (words(1u)[row] & 0x7fffffffu) + 1ul], comes); }
        """);

    /// <summary>Its part of an epoch, posts, the list of them, links, ways, shortcuts, which of those are ends, how many there are before these, how many these are.</summary>
    public static readonly string Shorten = CudaLibrary.Chain(
        "at(1u)",
        """
        var end = words(4u)[5ul * row];
        return end >> 31 != 0u && end != none && (end & 0x7fffffffu) != words(3u)[5ul * (words(2u)[row] & 0x7fffffffu) + 1ul] ? 1u : 0u;
        """,
        """
        if (value != 0u) {
            var way = words(4u) + 5ul * row;
            var post = words(2u)[row];
            var to = words(5u) + 5ul * (at(7u) + place);
            to[0] = way[0] & 0x7fffffffu;
            to[1] = words(3u)[5ul * (post & 0x7fffffffu) + 1ul];
            to[2] = way[1];
            to[3] = way[2];
            to[4] = way[3];
            words(6u)[at(7u) + place] = post >> 31;
        }
        """, "state[arg(8u)] = total;", isFlag: true);

    /// <summary>Shortcuts, where they are, how many each row has.</summary>
    public static readonly string Count = CudaLibrary.ForEach("atomicAdd(words(2u) + words(1u)[5ul * row], 1u);");

    /// <summary>The same, where those of each row begin, all of them in that order. The counts are zero afterwards.</summary>
    public static readonly string Order = CudaLibrary.ForEach("""
        var from = words(1u) + 5ul * row;
        var to = words(4u) + 4ul * (words(3u)[from[0]] + atomicAdd(words(2u) + from[0], none) - 1u);
        for (uint i = 0u; i < 4u; i++) { to[i] = from[i + 1u]; }
        """);

    /// <summary>
    /// Words of bits, rows, what is known, what is new, what waits because it is far, the number of the first row, the best words, their words or 0,
    /// what turns those round, a place that has no bytes if nothing was found. Everything that is known is new again, because whoever stopped may have left any of it.
    /// </summary>
    public static readonly string End = CudaLibrary.ForEach("""
        var bits = words(2u)[row];
        if (state[arg(9u) + 1u] != 0ul) {
            for (uint i = 0u; i < 32u && row * 32u + i < (uint)at(1u); i++) {
                var word = words(6u)[(uint)at(5u) + row * 32u + i];
                if (word == none) { continue; }
                bits = bits | (1u << i);
                if (arg(7u) != 0u) { words(7u)[row * 32u + i] = word ^ arg(8u); }
            }
        }
        words(2u)[row] = bits;
        words(3u)[row] = bits;
        words(4u)[row] = 0u;
        """);

    public static IReadOnlyList<string> All { get; } = [Begin, Clear, Arrive, Connect, Tally, List, Walk, Double, Give, Shorten, Count, Order, End];
}
