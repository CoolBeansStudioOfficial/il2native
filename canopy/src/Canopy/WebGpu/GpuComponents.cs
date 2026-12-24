namespace Canopy.WebGpu;

/// <summary>
/// The kernels that find rows which lead to each other, after ECL-SCC (Alabandi, Sands, Biros and Burtscher, SC 2023).
/// Every row learns the highest row that leads to it and the highest one it leads to. If both are the same, it is in the
/// group of that one. A link whose ends learned different things is in no group and is dropped. Then what is left begins
/// again. What a row learned is learned from too, so long chains take few rounds.
/// </summary>
static class GpuComponents
{
    const string Common = """
        @group(0) @binding(0) var<storage, read_write> heap: array<atomic<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn load(place: u32) -> u32 { return atomicLoad(&heap[place]); }

        // Rows compete by a number that looks random, so that no order of them is a bad one. Zero is no row.
        fn height(row: u32) -> u32 { return (row + 1u) * 0x9E3779B1u; }
        fn row_of(height_: u32) -> u32 { return height_ * 0xE8B2F51u - 1u; }

        """;

    static string ForEach(string body, string rows = "at(0u)") => Common + $$"""
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row >= {{rows}}) { return; }
            {{body}}
        }
        """;

    const string FirstOf = """
        fn first_of(group: u32, start: u32) -> u32 {
            var row = start;
            var before = load(group + row);
            while (before != row) {
                let further = load(group + before);
                if (further != before) { atomicStore(&heap[group + row], further); }
                row = before;
                before = further;
            }
            return row;
        }

        """;

    /// <summary>Puts two rows and all that are with them in one group.</summary>
    public const string UniteRows = FirstOf + """
        fn unite(group: u32, one: u32, other: u32) {
            var a = one;
            var b = other;
            loop {
                a = first_of(group, a);
                b = first_of(group, b);
                if (a == b) { return; }
                let high = max(a, b);
                if (atomicCompareExchangeWeak(&heap[group + high], high, min(a, b)).exchanged) { return; }
            }
        }

        """;

    /// <summary>
    /// Links, from, to, rows, group. Where each link leads both ways: every row knows one before it that is in its group, or that it is the first. Each link has
    /// the first of one end come after that of the other, and whoever looks for the first of a row halves the way there (Jaiganesh and Burtscher, "A High-Performance Connected
    /// Components Implementation for GPUs", HPDC 2018). No thread waits for another.
    /// </summary>
    /// <remarks>Links that follow each other often make one long way. So groups of threads that are at work at the same time are at links far from each other.</remarks>
    public static readonly string Unite = UniteRows + ForEach("""
        let groups = (at(0u) + 63u) / 64u;
        let link = ((row / 64u * select(1021u, 1u, groups % 1021u == 0u)) % groups) * 64u + row % 64u;
        if (link >= at(0u)) { return; }
        let a = load(at(1u) + link);
        let b = load(at(2u) + link);
        if (a < at(3u) && b < at(3u)) { unite(at(4u), a, b); }
        """, "(at(0u) + 63u) / 64u * 64u");

    /// <summary>Rows, group. Brings each row near the first, so that a long way is not gone again by every row behind it.</summary>
    public static readonly string Shorten = FirstOf + ForEach("atomicStore(&heap[at(1u) + row], first_of(at(1u), row));");

    /// <summary>Rows, group. Then each row only has to look for the first. It changes no other, because that one may have found its first already.</summary>
    public static readonly string United = ForEach("""
        let place = at(1u);
        var first = load(place + row);
        loop {
            let before = load(place + first);
            if (before == first) { break; }
            first = before;
        }
        atomicStore(&heap[place + row], first);
        """);

    /// <summary>Links, from, to, rows, flags. Whether both ends are different rows.</summary>
    public static readonly string Exists = ForEach("""
        let a = load(at(1u) + row);
        let b = load(at(2u) + row);
        atomicStore(&heap[at(4u) + row], select(0u, 1u, a < at(3u) && b < at(3u) && a != b));
        """);

    /// <summary>Links, links left, from, counts. Counts how many links lead out of each row.</summary>
    public static readonly string CountOut = ForEach("atomicAdd(&heap[at(3u) + load(at(2u) + load(at(1u) + row))], 1u);");

    /// <summary>
    /// Links, links left, from, to, counts, where the links of each row begin, from and to of the links in that order. The counts are
    /// zero afterwards.
    /// </summary>
    public static readonly string PlaceOut = ForEach("""
        let link = load(at(1u) + row);
        let a = load(at(2u) + link);
        let place = load(at(5u) + a) + atomicSub(&heap[at(4u) + a], 1u) - 1u;
        atomicStore(&heap[at(6u) + place], a);
        atomicStore(&heap[at(7u) + place], load(at(3u) + link));
        """);

    /// <summary>Words, bits, where it adds how many bits are set.</summary>
    public static readonly string Marked = ForEach("atomicAdd(&heap[at(2u)], countOneBits(load(at(1u) + row)));");

    /// <summary>Rows, above, below, group. Rows that have no group yet know only themselves.</summary>
    public static readonly string Begin = ForEach("""
        if (load(at(3u) + row) != 0u) { return; }
        atomicStore(&heap[at(1u) + row], height(row));
        atomicStore(&heap[at(2u) + row], height(row));
        """);

    /// <summary>Links, links left, from, to, above, below, changed.</summary>
    public static readonly string Spread = ForEach("""
        let link = load(at(1u) + row);
        let a = load(at(2u) + link);
        let b = load(at(3u) + link);
        let above = load(at(4u) + a);
        let below = load(at(5u) + b);
        var changed = false;
        if (load(at(4u) + b) < above) { changed = atomicMax(&heap[at(4u) + b], above) < above; }
        if (load(at(5u) + a) < below) { changed = atomicMax(&heap[at(5u) + a], below) < below || changed; }
        if (changed) { atomicStore(&heap[at(6u)], 1u); }
        """);

    /// <summary>Rows, above, below, group, changed. What leads to a row that leads here leads here.</summary>
    public static readonly string LearnFurther = ForEach("""
        if (load(at(3u) + row) != 0u) { return; }
        var changed = false;
        for (var i = 1u; i <= 2u; i++) {
            let mine = load(at(i) + row);
            let further = load(at(i) + row_of(mine));
            if (further > mine) { changed = atomicMax(&heap[at(i) + row], further) < further || changed; }
        }
        if (changed) { atomicStore(&heap[at(4u)], 1u); }
        """);

    /// <summary>
    /// Lets both ends of a link learn from each other, and then from the row that they learned of: what leads to a row that leads
    /// here leads here. Says whether that changed anything. If one row leads here and is led to from here, both are in one group whatever else is learned. So they
    /// are put together at once, and from then on learn as one. Where links go both ways groups join as whole trees that way, and nothing has to go through them step by step.
    /// </summary>
    const string Learn = UniteRows + """
        fn join(above: u32, below: u32, mates: u32, one: u32, other: u32) {
            var a = one;
            var b = other;
            loop {
                a = first_of(mates, a);
                b = first_of(mates, b);
                if (a == b) { return; }
                let high = max(a, b);
                let low = min(a, b);
                if (atomicCompareExchangeWeak(&heap[mates + high], high, low).exchanged) {
                    // Whoever still tells the other one something says that it was new, and so comes again.
                    atomicMax(&heap[above + low], load(above + high));
                    atomicMax(&heap[below + low], load(below + high));
                    return;
                }
            }
        }
        fn learn(side: u32, other: u32, mates: u32, row: u32, offered: u32) -> bool {
            let mine = load(side + row);
            let first = max(mine, offered);
            let better = max(first, load(side + first_of(mates, row_of(first))));
            if (better <= mine) { return false; }
            if (atomicMax(&heap[side + row], better) >= better) { return false; }
            if (load(other + row) == better) { join(side, other, mates, row, row_of(better)); }
            return true;
        }
        fn learn_from(above: u32, below: u32, mates: u32, from_: u32, to_: u32) -> bool {
            let a = first_of(mates, from_);
            let b = first_of(mates, to_);
            if (a == b) { return false; }
            let further = learn(above, below, mates, b, load(above + a));
            return learn(below, above, mates, a, load(below + b)) || further;
        }

        """;

    /// <summary>How many links a thread goes over, and how many times a group of threads does so again as long as at least one of eight of them changes something.</summary>
    public const int LinksEach = 8, Repeats = 16;

    /// <summary>
    /// Links, links left, from, to, above, below, changed, mates, group. The same where chains are long, which most graphs are done before. A group of threads goes over its links again and again before all others are waited for, which saves
    /// most of the rounds where links that follow each other are near each other.
    /// </summary>
    public static readonly string SpreadFar = Common + Learn + $$"""
        var<workgroup> news: atomic<u32>;
        var<workgroup> goes_on: u32;
        var<workgroup> known: u32;
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let first = ((group.y * 32768u + group.x) * 64u + member) * {{LinksEach}}u;
            let links = at(0u);
            let above = at(4u);
            let below = at(5u);
            let mates = at(7u);
            var from_: array<u32, {{LinksEach}}>;
            var to_: array<u32, {{LinksEach}}>;
            var count = 0u;
            for (; count < {{LinksEach}}u && first + count < links; count++) {
                let link = load(at(1u) + first + count);
                from_[count] = first_of(mates, load(at(2u) + link));
                to_[count] = first_of(mates, load(at(3u) + link));

                // Nothing goes through rows that were taken out. Otherwise the phase would go on until all of a long chain has learned from its beginning, although nobody asks.
                if (load(at(8u) + from_[count]) != 0u || load(at(8u) + to_[count]) != 0u) { to_[count] = from_[count]; }
            }
            for (var i = 0u; i < {{Repeats}}u; i++) {
                var changed = 0u;
                for (var j = 0u; j < count; j++) {
                    if (learn_from(above, below, mates, from_[j], to_[j])) { changed++; }
                }
                if (changed != 0u) { atomicAdd(&news, changed); }
                workgroupBarrier();
                if (member == 0u) {
                    let now = atomicLoad(&news);
                    goes_on = select(0u, 1u, (now - known) * 8u >= min(links - first, {{64 * LinksEach}}u));
                    known = now;
                }
                if (workgroupUniformLoad(&goes_on) == 0u) { break; }
            }
            if (member == 0u && atomicLoad(&news) != 0u) { atomicStore(&heap[at(6u)], 1u); }
        }
        """;

    /// <summary>Links, links left, from, to, above, below, flags. A link stays only between rows that learned the same, but not who they are.</summary>
    public static readonly string Stays = ForEach("""
        let link = load(at(1u) + row);
        let a = load(at(2u) + link);
        let b = load(at(3u) + link);
        let above = load(at(4u) + a);
        let below = load(at(5u) + a);
        let stays = above == load(at(4u) + b) && below == load(at(5u) + b) && above != below;
        atomicStore(&heap[at(6u) + row], select(0u, 1u, stays));
        """);

    /// <summary>Links, links left, from, to, above, below, flags, mates, group. The same once rows know others that are in one group with them, or have a group already. A link between such rows does not stay.</summary>
    public static readonly string StaysFar = FirstOf + ForEach("""
        let link = load(at(1u) + row);
        let a = first_of(at(7u), load(at(2u) + link));
        let b = first_of(at(7u), load(at(3u) + link));
        let above = load(at(4u) + a);
        let below = load(at(5u) + a);
        let stays = a != b && load(at(8u) + a) == 0u && load(at(8u) + b) == 0u && above == load(at(4u) + b) && below == load(at(5u) + b) && above != below;
        atomicStore(&heap[at(6u) + row], select(0u, 1u, stays));
        """);

    /// <summary>Rows, above, below, group, mates. A row that stands for others may have been taken out before, and then has a group that they get too.</summary>
    public static readonly string Assign = FirstOf + ForEach("""
        if (load(at(3u) + row) != 0u) { return; }
        let mate = first_of(at(4u), row);
        let given = load(at(3u) + mate);
        let above = load(at(1u) + mate);
        if (given != 0u) { atomicStore(&heap[at(3u) + row], given); }
        else if (above == load(at(2u) + mate)) { atomicStore(&heap[at(3u) + row], above); }
        """);

    /// <summary>
    /// Links, links left, from, to, mates, group, rows, counts, picks. Counts for each row how many links lead to it, and after all rows how many lead away from each, and lets it have the other
    /// end of one of them. Rows that are known to be in one group are one row.
    /// </summary>
    public static readonly string PickEnds = FirstOf + ForEach("""
        let link = load(at(1u) + row);
        let a = first_of(at(4u), load(at(2u) + link));
        let b = first_of(at(4u), load(at(3u) + link));
        if (a == b || load(at(5u) + a) != 0u || load(at(5u) + b) != 0u) { return; }
        let rows = at(6u);
        atomicAdd(&heap[at(7u) + b], 1u);
        atomicAdd(&heap[at(7u) + rows + a], 1u);
        atomicStore(&heap[at(8u) + b], a);
        atomicStore(&heap[at(8u) + rows + a], rows + b);
        """);

    /// <summary>Twice the rows, rows, group, the same counts, one of the rows, salt. A row that has a group or no such links is known.</summary>
    public static readonly string Pick = ForEach("""
        let rows = at(1u);
        let count = load(at(3u) + row);
        let place = at(4u) + row;
        let pick = (load(place) + 1u) * 0x9E3779B1u + at(5u) * 0x85EBCA6Bu;
        if (count == 0u || load(at(2u) + select(row - rows, row, row < rows)) != 0u) { atomicStore(&heap[place], 0u); }
        else if (count == 1u && pick != 0u) { atomicStore(&heap[place], pick); }
        else { atomicStore(&heap[place], 0xffffffffu); }
        """);

    /// <summary>The same rows, rows, group, picks, mates. Whoever nothing leads to, or who leads nowhere, is a group of its own.</summary>
    public static readonly string PeelPicked = ForEach("""
        if (load(at(2u) + row) != 0u || load(at(4u) + row) != row) { return; }
        if (load(at(3u) + row) == 0u || load(at(3u) + at(1u) + row) == 0u) { atomicStore(&heap[at(2u) + row], height(row)); }
        """);

    /// <summary>Links, flags, places, list, next list. Keeps the links of a list that have a flag.</summary>
    public static readonly string Compact = GpuCommands.Placed("heap[at(4u) + place] = heap[at(3u) + row];");

    /// <summary>Rows, group, first, mates. A row that no link was left for is in a group with those that are known to be in one with it.</summary>
    public static readonly string First = FirstOf + ForEach("""
        var group_ = load(at(1u) + row);
        if (group_ == 0u) {
            let mate = first_of(at(3u), row);
            group_ = load(at(1u) + mate);
            if (group_ == 0u) { group_ = height(mate); }
            atomicStore(&heap[at(1u) + row], group_);
        }
        atomicMin(&heap[at(2u) + row_of(group_)], row);
        """);

    /// <summary>Rows, group, first.</summary>
    public static readonly string Name = ForEach("atomicStore(&heap[at(1u) + row], load(at(2u) + row_of(load(at(1u) + row))));");

    public static IReadOnlyList<string> All { get; } = [Marked, Unite, Shorten, United, Exists, CountOut, PlaceOut, Begin, Spread, LearnFurther, SpreadFar, PickEnds, Pick, PeelPicked, Stays, StaysFar, Assign, Compact, First, Name];
}
