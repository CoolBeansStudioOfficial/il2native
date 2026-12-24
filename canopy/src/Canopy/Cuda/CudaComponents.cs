namespace Canopy.Cuda;

/// <summary>
/// The kernels that find rows which lead to each other. First rows that nothing leads to, or that lead nowhere, are peeled off
/// until there are none. Then everything that a well connected row leads to and that leads to it is found, which takes out the one
/// large group that most graphs have (Slota, Rajamanickam and Madduri, "BFS and Coloring-based Parallel Algorithms for Strongly
/// Connected Components", IPDPS 2014). Neither has rounds, because both go through a queue. Along long chains few rows are ready at a
/// time. Then either stops, and what comes after it does the rest.
///
/// What is left is done after ECL-SCC (Alabandi, Sands, Biros and Burtscher, SC 2023). Every row learns the highest row that leads to it and the highest one it leads to. If both are the same, it is in the
/// group of that one. A link whose ends learned different things is in no group and is dropped. Then what is left begins
/// again. What a row learned is learned from too, so long chains take few rounds.
/// </summary>
/// <remarks>
/// Both things that a row learned lie next to each other, first who leads here and then where this leads, so that they are
/// compared as one number.
/// </remarks>
static class CudaComponents
{
    const string Common = """
        // Rows compete by a number that looks random, so that no order of them is a bad one. Zero is no row.
        uint height(uint row) { return (row + 1u) * 0x9E3779B1u; }
        uint row_of(uint height_) { return height_ * 0xE8B2F51u - 1u; }

        """;

    const string FirstOf = """
        uint first_of(uint* group, uint start) {
            var row = start;
            var before = read(group + row);
            while (before != row) {
                var further = read(group + before);
                if (further != before) { write(group + row, further); }
                row = before;
                before = further;
            }
            return row;
        }

        """;

    static string ForEach(string body, string helpers = "") => CudaLibrary.ForEach(body, Common + helpers);

    /// <summary>Puts two rows and all that are with them in one group.</summary>
    public const string UniteRows = FirstOf + """
        void unite(uint* group, uint one, uint other) {
            var a = one;
            var b = other;
            while (true) {
                a = first_of(group, a);
                b = first_of(group, b);
                if (a == b) { return; }
                var high = max(a, b);
                if (atomicCas(group + high, high, min(a, b)) == high) { return; }
            }
        }

        """;

    /// <summary>
    /// Links, from, to, rows, group. Where each link leads both ways: every row knows one before it that is in its group, or that it is the first. Each link has
    /// the first of one end come after that of the other, and whoever looks for the first of a row halves the way there (Jaiganesh and Burtscher, "A High-Performance Connected
    /// Components Implementation for GPUs", HPDC 2018). No thread waits for another.
    /// </summary>
    public static readonly string Unite = CudaLibrary.ForEach("""
        var a = words(1u)[row];
        var b = words(2u)[row];
        var rows = (uint)at(3u);
        if (a < rows && b < rows) { unite(words(4u), a, b); }
        """, UniteRows);

    /// <summary>Rows, group. Brings each row near the first, so that a long way is not gone again by every row behind it.</summary>
    public static readonly string Shorten = CudaLibrary.ForEach("write(words(1u) + row, first_of(words(1u), row));", FirstOf);

    /// <summary>Rows, group. Then each row only has to look for the first. It changes no other, because that one may have found its first already.</summary>
    public static readonly string United = CudaLibrary.ForEach("""
        var group = words(1u);
        var first = read(group + row);
        while (true) {
            var before = read(group + first);
            if (before == first) { break; }
            first = before;
        }
        write(group + row, first);
        """);

    /// <summary>Rows, group.</summary>
    public static readonly string Alone = CudaLibrary.ForEach("words(1u)[row] = row;");

    /// <summary>Its part of an epoch, links, from, to, rows, links left, how many. Lists the links between different rows.</summary>
    public static readonly string Exists = CudaLibrary.Chain(
        "at(1u)",
        """
        var a = words(2u)[row];
        var b = words(3u)[row];
        var rows = (uint)at(4u);
        return a < rows && b < rows && a != b ? 1u : 0u;
        """, "if (value != 0u) { words(5u)[place] = row; }", "state[arg(6u)] = total;", isFlag: true);

    /// <summary>Links, links left, from, to, how many lead out of each row, and how many lead in.</summary>
    public static readonly string CountEnds = CudaLibrary.ForEach("""
        var link = words(1u)[row];
        atomicAdd(&words(4u)[words(2u)[link]], 1u);
        atomicAdd(&words(5u)[words(3u)[link]], 1u);
        """);

    /// <summary>
    /// Links, links left, from, to, how many lead out of each row and in, where those begin, and the rows at their other ends. The
    /// counts are zero afterwards.
    /// </summary>
    public static readonly string PlaceEnds = CudaLibrary.ForEach("""
        var link = words(1u)[row];
        var a = words(2u)[link];
        var b = words(3u)[link];
        words(8u)[words(6u)[a] + atomicAdd(&words(4u)[a], none) - 1u] = b;
        words(9u)[words(7u)[b] + atomicAdd(&words(5u)[b], none) - 1u] = a;
        """);

    /// <summary>
    /// After what every queue has: rows, where the links out of each row begin and where they lead, the same for those that lead
    /// in, how many of each are gone, and the group. A row without other links in or out is a group of its own.
    /// </summary>
    public static readonly string Peel = Common + """
        uint out_of(uint row) { return words(6u)[row + 1u] - words(6u)[row]; }
        uint into(uint row) { return words(8u)[row + 1u] - words(8u)[row]; }
        bool take(uint row) { return atomicCas(&words(12u)[row], 0u, height(row)) == 0u; }
        uint waiting(uint part, uint row) { return out_of(row) + into(row); }
        void spread(uint part, uint row, uint first) {
            var out_ = out_of(row);
            if (first < out_) {
                var other = words(7u)[words(6u)[row] + first];
                if (atomicAdd(&words(11u)[other], 1u) + 1u == into(other)) { if (take(other)) { found(other); } }
            } else {
                var other = words(9u)[words(8u)[row] + first - out_];
                if (atomicAdd(&words(10u)[other], 1u) + 1u == out_of(other)) { if (take(other)) { found(other); } }
            }
        }

        """ + CudaLibrary.Queue("((uint)at(5u) + 255u) / 256u", """
        uint part = 0u;
        uint bits = 0u;
        for (uint i = 0u; i < 8u; i++) {
            var row = share * 256u + lane * 8u + i;
            if (row < (uint)at(5u)) { if (out_of(row) == read(&words(10u)[row]) || into(row) == read(&words(11u)[row])) { if (take(row)) { bits = bits | (1u << i); } } }
        }

        """ + CudaLibrary.ListBits, hasFences: false, stop: 13, chains: "bool has_chains() { return true; }");

    // Along long chains few rows are ready at a time. But a row that only one link leads to is in no circle if where that comes from is in none, and the same is so of
    // the links that lead away. So each such row picks the other end, and they all follow what they picked at once, as facts that spread do.

    /// <summary>Links, links left, from, to, group, rows, for each row how many links lead to it from rows that are left, and then how many lead away, and one of the rows at their other ends, salt.</summary>
    public static readonly string PickEnds = CudaLibrary.ForEach("""
        var link = words(1u)[row];
        var a = words(2u)[link];
        var b = words(3u)[link];
        var group = words(4u);
        if (group[a] != 0u || group[b] != 0u) { return; }
        var rows = (uint)at(5u);
        var counts = words(6u);
        var picks = words(7u);
        atomicAdd(counts + b, 1u);
        atomicAdd(counts + rows + a, 1u);
        picks[b] = a;
        picks[rows + a] = rows + b;
        """);

    /// <summary>Twice the rows, rows, group, the same counts, one of the rows, salt. A row that is peeled or has no such links is known.</summary>
    public static readonly string Pick = CudaLibrary.ForEach("""
        var rows = (uint)at(1u);
        var picks = words(4u);
        var count = words(3u)[row];
        var pick = pick_of(picks[row], (uint)at(5u) * 0x85EBCA6Bu);
        picks[row] = words(2u)[row < rows ? row : row - rows] != 0u || count == 0u ? 0u : count == 1u && pick != 0u ? pick : none;
        """, CudaLeaping.Picks);

    /// <summary>Rows, group, picks, how many are left and how many were peeled.</summary>
    public static readonly string PeelPicked = "own uint left; own uint gone;\n" + CudaLibrary.ForEach("""
        if (words(1u)[row] != 0u) { return; }
        var picks = words(2u);
        if (picks[row] == 0u || picks[(uint)at(0u) + row] == 0u) {
            words(1u)[row] = height(row);
            gone += 1u;
        } else { left += 1u; }
        """, Common, after: """
        left = shuffle(warp_sum(left), 31u);
        gone = shuffle(warp_sum(gone), 31u);
        if (lane == 0u && left != 0u) { atomicAdd(&state[arg(3u)], (ulong)left); }
        if (lane == 0u && gone != 0u) { atomicAdd(&state[arg(4u)], (ulong)gone); }
        """);

    /// <summary>Links, links left, from, to, group, how many links out of each row are gone, and how many into it.</summary>
    public static readonly string CountGone = CudaLibrary.ForEach("""
        var link = words(1u)[row];
        var a = words(2u)[link];
        var b = words(3u)[link];
        if (words(4u)[b] != 0u) { atomicAdd(words(5u) + a, 1u); }
        if (words(4u)[a] != 0u) { atomicAdd(words(6u) + b, 1u); }
        """);

    /// <summary>Rows, group, where links out begin, where links in begin, the best. Finds the row with the most ways through it.</summary>
    public static readonly string Pivot = "own ulong best;\n" + CudaLibrary.ForEach("""
        if (words(1u)[row] != 0u) { return; }
        var ways = (ulong)(words(2u)[row + 1u] - words(2u)[row]) * (ulong)(words(3u)[row + 1u] - words(3u)[row]);
        best = max(best, (min(ways, 0xfffffffful) << 32) | row);
        """, after: """
        for (uint far = 16u; far > 0u; far = far / 2u) { best = max(best, shuffle(best, lane ^ far)); }
        if (lane == 0u && best != 0ul) { atomicMax(wides(4u), best); }
        """);

    /// <summary>
    /// After what every queue has: where the links out of each row begin and where they lead, the same for those that lead in,
    /// marks, the best row, group. Marks with 1 what it leads to and with 2 what leads to it.
    /// </summary>
    public static readonly string Reach = """
        bool mark(uint row, uint part) {
            if (words(11u)[row] != 0u) { return false; }
            var bit = 1u << part;
            if ((read(&words(9u)[row]) & bit) != 0u) { return false; }
            return (atomicOr(&words(9u)[row], bit) & bit) == 0u;
        }
        uint waiting(uint part, uint row) { return words(5u + 2u * part)[row + 1u] - words(5u + 2u * part)[row]; }
        void spread(uint part, uint row, uint first) {
            var other = words(6u + 2u * part)[words(5u + 2u * part)[row] + first];
            if (mark(other, part)) { found((part << 28) | other); }
        }

        """ + CudaLibrary.Queue("1u", """
        var best = wides(10u)[0];
        if (best != 0ul) {
            if (lane < 2u) {
                mark((uint)best, lane);
                listed[list + lane] = (lane << 28) | (uint)best;
            }
            count = 2u;
        }
        """, hasFences: false, stop: 12, chains: "bool has_chains() { return true; }");

    /// <summary>Rows, marks, the best row, group. What leads there and back is in its group.</summary>
    public static readonly string Settle = CudaLibrary.ForEach("if (words(1u)[row] == 3u) { words(3u)[row] = height((uint)wides(2u)[0]); }", Common);

    /// <summary>
    /// Its part of an epoch, links, links left, from, to, marks, group, links that stay, how many. No group has rows with
    /// different marks.
    /// </summary>
    public static readonly string Remain = CudaLibrary.Chain(
        "at(1u)",
        """
        var link = words(2u)[row];
        var a = words(3u)[link];
        var b = words(4u)[link];
        return words(6u)[a] == 0u && words(6u)[b] == 0u && words(5u)[a] == words(5u)[b] ? 1u : 0u;
        """, "if (value != 0u) { words(7u)[place] = words(2u)[row]; }", "state[arg(8u)] = total;", isFlag: true);

    /// <summary>Rows, learned, group. Rows that have no group yet know only themselves.</summary>
    public static readonly string Begin = ForEach("if (words(2u)[row] == 0u) { wides(1u)[row] = (ulong)height(row) * 0x100000001ul; }");

    /// <summary>
    /// Lets both ends of a link learn from each other, and then from the row that they learned of: what leads to a row that leads
    /// here leads here. Says whether that changed anything.
    /// </summary>
    const string LearnAlone = """
        bool learn(uint* learned, uint row, uint side, uint better) {
            var place = learned + 2u * row + side;
            var changed = false;
            if (read(place) < better) { changed = atomicMax(place, better) < better; }
            var further = read(learned + 2u * row_of(max(better, read(place))) + side);
            if (further > read(place)) { if (atomicMax(place, further) < further) { changed = true; } }
            return changed;
        }
        bool learn_from(uint* learned, uint a, uint b) {
            var above = learn(learned, b, 0u, read(learned + 2u * a));
            var below = learn(learned, a, 1u, read(learned + 2u * b + 1));
            return above || below;
        }

        """;

    /// <summary>Links, links left, from, to, learned, changed.</summary>
    public static readonly string Spread = CudaLibrary.ForEach("""
        var link = words(1u)[row];
        if (learn_from(words(4u), words(2u)[link], words(3u)[link])) { write(words(5u), 1u); }
        """, Common + LearnAlone);

    /// <summary>
    /// Lets both ends of a link learn from each other, and then from the row that they learned of: what leads to a row that leads
    /// here leads here. Says whether that changed anything. If one row leads here and is led to from here, both are in one group whatever else is learned. So they
    /// are put together at once, and from then on learn as one. Where links go both ways groups join as whole trees that way, and nothing has to go through them step by step.
    /// </summary>
    const string Learn = UniteRows + """
        void join(uint* learned, uint* mates, uint one, uint other) {
            var a = one;
            var b = other;
            while (true) {
                a = first_of(mates, a);
                b = first_of(mates, b);
                if (a == b) { return; }
                var high = max(a, b);
                var low = min(a, b);
                if (atomicCas(mates + high, high, low) == high) {
                    // Whoever still tells the other one something says that it was new, and so comes again.
                    atomicMax(learned + 2u * low, read(learned + 2u * high));
                    atomicMax(learned + 2u * low + 1, read(learned + 2u * high + 1));
                    return;
                }
            }
        }
        bool learn(uint* learned, uint* mates, uint row, uint side, uint offered) {
            var place = learned + 2u * row + side;
            var mine = read(place);
            var better = max(mine, offered);
            better = max(better, read(learned + 2u * first_of(mates, row_of(better)) + side));
            if (better <= mine) { return false; }
            if (atomicMax(place, better) >= better) { return false; }
            if (read(learned + 2u * row + (1u - side)) == better) { join(learned, mates, row, row_of(better)); }
            return true;
        }
        bool learn_from(uint* learned, uint* mates, uint from, uint to) {
            var a = first_of(mates, from);
            var b = first_of(mates, to);
            if (a == b) { return false; }
            var above = learn(learned, mates, b, 0u, read(learned + 2u * a));
            var below = learn(learned, mates, a, 1u, read(learned + 2u * b + 1));
            return above || below;
        }

        """;

    /// <summary>How many links a thread goes over, and how many times a block does so again as long as at least one of eight of them changes something.</summary>
    const int LinksEach = 8, Repeats = 16;

    /// <summary>
    /// Links, links left, from, to, learned, changed, mates. The same where chains are long, which most graphs are done before. A block goes over its links again and again before all others are waited for, which saves most of the
    /// rounds where links that follow each other are near each other.
    /// </summary>
    public static readonly string SpreadFar = Common + Learn + $$"""
        shared uint news;
        kernel(256) {
            if (is_idle()) { return; }
            var count = (uint)at(0u);
            stack uint from[{{LinksEach}}];
            stack uint to[{{LinksEach}}];
            while (true) {
                var tile = next_tile(count, {{256 * LinksEach}}u);
                if (tile == none) { break; }
                var first = tile * {{256 * LinksEach}}u + tid;
                uint own_ = 0u;
                for (; own_ < {{LinksEach}}u && first + own_ * 256u < count; own_++) {
                    var link = words(1u)[first + own_ * 256u];
                    from[own_] = words(2u)[link];
                    to[own_] = words(3u)[link];
                }
                if (tid == 0u) { news = 0u; }
                sync();
                uint before_ = 0u;
                for (uint i = 0u; i < {{Repeats}}u; i++) {
                    uint changed = 0u;
                    for (uint j = 0u; j < own_; j++) { if (learn_from(words(4u), words(6u), from[j], to[j])) { changed += 1u; } }
                    if (changed != 0u) { atomicAdd(&news, changed); }
                    sync();
                    var now_ = news;
                    sync();
                    if ((now_ - before_) * 8u < min(count - tile * {{256 * LinksEach}}u, {{256 * LinksEach}}u)) { break; }
                    before_ = now_;
                }
                if (tid == 0u && news != 0u) { write(words(5u), 1u); }
            }
        }
        """;

    /// <summary>After how many rounds rows know those that are in one group with them.</summary>
    public const int RoundsAlone = 8;

    /// <summary>With so many links or fewer, one block is faster than the whole card.</summary>
    public const int Few = 1 << 11;

    /// <summary>
    /// Links, links left, from, to, learned, spare for links, group, mates. Does all phases that are left, if there are few links. The
    /// threads of one block wait for each other without the end of a kernel between.
    /// </summary>
    public static readonly string Finish = Common + Learn + """
        shared uint flag;
        kernel(256) {
            if (is_idle() || block != 0u) { return; }
            if (tid == 0u) { note(); }
            var count = (uint)at(0u);
            var links = words(1u);
            var others = words(5u);
            var from = words(2u);
            var to = words(3u);
            var learned = words(4u);
            var group = words(6u);
            var mates = words(7u);
            while (count > 0u) {
                for (uint i = tid; i < count; i += 256u) {
                    var a = first_of(mates, from[links[i]]);
                    var b = first_of(mates, to[links[i]]);
                    ((ulong*)learned)[a] = (ulong)height(a) * 0x100000001ul;
                    ((ulong*)learned)[b] = (ulong)height(b) * 0x100000001ul;
                }
                var is_new = true;
                while (is_new) {
                    sync();
                    if (tid == 0u) { flag = 0u; }
                    sync();
                    for (uint i = tid; i < count; i += 256u) { if (learn_from(learned, mates, from[links[i]], to[links[i]])) { flag = 1u; } }
                    sync();
                    is_new = flag != 0u;
                }
                sync();
                if (tid == 0u) { flag = 0u; }
                sync();
                for (uint i = tid; i < count; i += 256u) {
                    var a = first_of(mates, from[links[i]]);
                    var b = first_of(mates, to[links[i]]);
                    var first = ((ulong*)learned)[a];
                    var second = ((ulong*)learned)[b];
                    if ((uint)first == (uint)(first >> 32)) { group[a] = (uint)first; }
                    if ((uint)second == (uint)(second >> 32)) { group[b] = (uint)second; }
                    if (a != b && first == second && (uint)first != (uint)(first >> 32)) { others[atomicAdd(&flag, 1u)] = links[i]; }
                }
                sync();
                count = flag;
                var spare = links;
                links = others;
                others = spare;
            }
        }
        """;

    /// <summary>
    /// Its part of an epoch, links, links left, from, to, learned, links that stay, how many, mates. A link stays only between rows that
    /// learned the same, but not who they are, and that are not known to be in one group.
    /// </summary>
    public static readonly string Stays = CudaLibrary.Chain(
        "at(1u)",
        """
        var link = words(2u)[row];
        var a = first_of(words(8u), words(3u)[link]);
        var b = first_of(words(8u), words(4u)[link]);
        var learned = wides(5u)[a];
        return a != b && learned == wides(5u)[b] && (uint)learned != (uint)(learned >> 32) ? 1u : 0u;
        """, "if (value != 0u) { words(6u)[place] = words(2u)[row]; }", "state[arg(7u)] = total;", isFlag: true, helpers: Common + FirstOf);

    /// <summary>Rows, learned, group, mates.</summary>
    public static readonly string Assign = ForEach("""
        if (words(2u)[row] != 0u) { return; }
        var learned = wides(1u)[first_of(words(3u), row)];
        if ((uint)learned == (uint)(learned >> 32)) { words(2u)[row] = (uint)learned; }
        """, FirstOf);

    /// <summary>Rows, group, first, mates. A row that no link was left for is in a group with those that are known to be in one with it.</summary>
    public static readonly string First = ForEach("""
        var group = words(1u)[row];
        if (group == 0u) {
            var mate = first_of(words(3u), row);
            group = read(words(1u) + mate);
            if (group == 0u) { group = height(mate); }
            write(words(1u) + row, group);
        }
        atomicMin(&words(2u)[row_of(group)], row);
        """, FirstOf);

    /// <summary>Rows, group, first.</summary>
    public static readonly string Name = ForEach("words(1u)[row] = words(2u)[row_of(words(1u)[row])];");

    public static IReadOnlyList<string> All { get; } = [Alone, Unite, Shorten, United, Exists, CountEnds, PlaceEnds, Peel, PickEnds, Pick, PeelPicked, CountGone, Pivot, Reach, Settle, Remain, Begin, Spread, SpreadFar, Stays, Assign, Finish, First, Name];
}
