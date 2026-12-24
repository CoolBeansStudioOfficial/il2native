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

    /// <summary>Rows, above, below, group, mates. Rows that have no group yet know only themselves.</summary>
    public static readonly string Begin = ForEach("""
        if (load(at(3u) + row) != 0u) { return; }
        atomicStore(&heap[at(1u) + row], height(row));
        atomicStore(&heap[at(2u) + row], height(row));
        atomicStore(&heap[at(4u) + row], row);
        """);

    /// <summary>
    /// Lets a row learn of a better row that leads here, or that this leads to, and then from that one: what leads to a row that leads here leads here.
    /// Says whether that changed anything. A row that finds that one row leads here and is led to from here remembers it, because both are in one group whatever else is
    /// learned, and tells it everything that is learned later. So where links go both ways groups join each other as whole trees (Shiloach and Vishkin, 1982), and
    /// nothing has to go through them step by step.
    /// </summary>
    const string Learn = """
        fn learn(side: u32, other: u32, row: u32, offered: u32) -> bool {
            let mine = load(side + row);
            let first = max(mine, offered);
            let better = max(first, load(side + row_of(first)));
            if (better <= mine) { return false; }
            if (atomicMax(&heap[side + row], better) >= better) { return false; }
            let mates = at(7u);
            let mate = load(mates + row);
            if (mate != row) { if (load(side + mate) < better) { atomicMax(&heap[side + mate], better); } }
            if (load(other + row) == better) { atomicStore(&heap[mates + row], row_of(better)); }
            return true;
        }

        """;

    /// <summary>How many links a thread goes over, and how many times a group of threads does so again as long as that changes something.</summary>
    public const int LinksEach = 8, Repeats = 16;

    /// <summary>
    /// Links, links left, from, to, above, below, changed, mates. A group of threads goes over its links again and again before all others are waited for, which saves
    /// most of the rounds where links that follow each other are near each other.
    /// </summary>
    public static readonly string Spread = Common + Learn + $$"""
        var<workgroup> news: atomic<u32>;
        var<workgroup> goes_on: u32;
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let first = ((group.y * 32768u + group.x) * 64u + member) * {{LinksEach}}u;
            let links = at(0u);
            let above = at(4u);
            let below = at(5u);
            var from_: array<u32, {{LinksEach}}>;
            var to_: array<u32, {{LinksEach}}>;
            var count = 0u;
            for (; count < {{LinksEach}}u && first + count < links; count++) {
                let link = load(at(1u) + first + count);
                from_[count] = load(at(2u) + link);
                to_[count] = load(at(3u) + link);
            }
            for (var i = 0u; i < {{Repeats}}u; i++) {
                var changed = false;
                for (var j = 0u; j < count; j++) {
                    let a = from_[j];
                    let b = to_[j];
                    if (learn(above, below, b, load(above + a))) { changed = true; }
                    if (learn(below, above, a, load(below + b))) { changed = true; }
                }
                if (changed) { atomicStore(&news, i + 1u); }
                workgroupBarrier();
                if (member == 0u) { goes_on = select(0u, 1u, atomicLoad(&news) == i + 1u); }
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

    /// <summary>Rows, above, below, group.</summary>
    public static readonly string Assign = ForEach("""
        if (load(at(3u) + row) != 0u) { return; }
        let above = load(at(1u) + row);
        if (above == load(at(2u) + row)) { atomicStore(&heap[at(3u) + row], above); }
        """);

    /// <summary>Links, flags, places, list, next list. Keeps the links of a list that have a flag.</summary>
    public static readonly string Compact = GpuCommands.Placed("heap[at(4u) + place] = heap[at(3u) + row];");

    /// <summary>Rows, group, first. A row that no link was left for is a group of its own.</summary>
    public static readonly string First = ForEach("""
        var group_ = load(at(1u) + row);
        if (group_ == 0u) {
            group_ = height(row);
            atomicStore(&heap[at(1u) + row], group_);
        }
        atomicMin(&heap[at(2u) + row_of(group_)], row);
        """);

    /// <summary>Rows, group, first.</summary>
    public static readonly string Name = ForEach("atomicStore(&heap[at(1u) + row], load(at(2u) + row_of(load(at(1u) + row))));");

    public static IReadOnlyList<string> All { get; } = [Unite, Shorten, United, Exists, Begin, Spread, Stays, Assign, Compact, First, Name];
}
