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

    public static IReadOnlyList<string> All { get; } = [Unite, Shorten, United, Exists, Begin, Spread, LearnFurther, Stays, Assign, Compact, First, Name];
}
