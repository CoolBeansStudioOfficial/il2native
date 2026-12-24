namespace Canopy.WebGpu;

/// <summary>
/// Kernels for facts that spread along chains too long to follow step by step. Every row that is not known picks one of the rows
/// that would make it known. Then all of them follow what they picked at once, and each goes on with what the row it came to
/// has found out so far, so the distance doubles. Rows that come to a known one are known. The others have learned nothing, and
/// what they did not pick is left to the next rounds (pointer jumping, as in Hirschberg, 1976, on one tree at a time).
///
/// Where links go both ways most rows pick each other and learn nothing. So if one leap was not enough, rows that lead to each other by one link each are put in groups, whose rows
/// are all known or none is. Then groups pick, and not rows.
/// </summary>
/// <remarks>
/// A pick is zero for a row that is known, all ones for a row that nothing is left for, and otherwise says which row it is. The
/// rows of all facts have numbers one after another. Which of several rows is picked changes with a salt.
/// </remarks>
static class GpuLeaping
{
    /// <summary>How far one row follows others before it gives up, which only a circle takes.</summary>
    const int MostSteps = 1 << 12;

    static string ForEach(string body, string row = "row", string helpers = "") => $$"""
        @group(0) @binding(0) var<storage, read_write> heap: array<atomic<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        const none = 0xffffffffu;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn load(place: u32) -> u32 { return atomicLoad(&heap[place]); }
        fn pick_of(row: u32, salt: u32) -> u32 { return (row + 1u) * 0x9E3779B1u + salt; }
        fn row_of(pick: u32, salt: u32) -> u32 { return (pick - salt) * 0xE8B2F51u - 1u; }
        // The group of a row, which is itself while there are none. The script says where the groups are.
        fn group_of(number: u32, row: u32) -> u32 {
            if (state[script[number] + 1u] == 0u) { return row; }
            return load(at(number) + row);
        }
        // The row whose links a place is among.
        fn owner_of(starts: u32, rows: u32, place: u32) -> u32 {
            var low = 0u;
            var high = rows;
            while (high - low > 1u) {
                let middle = (low + high) / 2u;
                if (load(starts + middle) <= place) { low = middle; } else { high = middle; }
            }
            return low;
        }
        {{helpers}}

        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let {{row}} = (group.y * 32768u + group.x) * 64u + member;
            if ({{row}} >= at(0u)) { return; }
            {{body}}
        }
        """;

    /// <summary>Rows, what is known of them, the number of the first, picks, groups. All rows begin as ones that nothing is left for.</summary>
    public static readonly string Begin = ForEach("""
        if (((load(at(1u) + (row >> 5u)) >> (row & 31u)) & 1u) != 0u) { atomicStore(&heap[at(3u) + group_of(4u, at(2u) + row)], 0u); }
        """);

    /// <summary>
    /// Links, where those of each row of a fact begin or 0 if it has one, where they lead, the number of its first row, the same for a fact that these lead to and its links, which lead back, how many rows the first
    /// has, groups. Puts both ends of each link that has one back in one group.
    /// </summary>
    public static readonly string Unite = ForEach("""
        var source = row;
        if (script[1] != 0u) { source = owner_of(at(1u), at(8u), row); }
        let to_ = load(at(2u) + row);
        if (to_ >= at(4u)) { return; }
        var first = to_;
        var end = to_ + 1u;
        if (script[5] != 0u) {
            first = load(at(5u) + to_);
            end = min(load(at(5u) + to_ + 1u), first + 32u);
        }
        for (var i = first; i < end; i++) {
            if (load(at(6u) + i) == source) {
                unite(at(9u), at(3u) + source, at(7u) + to_);
                return;
            }
        }
        """, helpers: GpuComponents.UniteRows);

    /// <summary>
    /// Links, where those of each row of the fact that is waited for begin or 0 if it has one, where they lead, the numbers of both
    /// facts' first rows, how many rows the other and the first have, picks, salt, groups. Each link offers its row to the one it leads to.
    /// </summary>
    public static readonly string Offer = ForEach("""
        var source = row;
        if (script[1] != 0u) { source = owner_of(at(1u), at(6u), row); }
        let to_ = load(at(2u) + row);
        if (to_ >= at(5u)) { return; }
        let own = group_of(9u, at(3u) + source);
        let other = at(7u) + group_of(9u, at(4u) + to_);
        if (at(7u) + own == other || load(other) == 0u) { return; }
        if (load(at(7u) + own) == 0u) {
            atomicStore(&heap[other], 0u);
            return;
        }
        let pick = pick_of(own, at(8u) * 0x85EBCA6Bu);
        if (pick != none && pick != 0u) { atomicMin(&heap[other], pick); }
        """);

    /// <summary>
    /// The next power of two, picks, salt, rows of all facts. The rows that are at work at the same time are scattered over all of them.
    /// Neighbors often lead to each other, and those that have not begun know nothing yet that would help.
    /// </summary>
    public static readonly string Follow = ForEach($$"""
        let row = (number * 0x9E3779B1u) & (at(0u) - 1u);
        if (row >= at(3u)) { return; }
        let picks = at(1u);
        let salt = at(2u) * 0x85EBCA6Bu;
        var pick = load(picks + row);
        for (var step = 0u; pick != 0u && pick != none; step++) {
            var next = load(picks + row_of(pick, salt));
            if (next != 0u && (step == {{MostSteps}}u || row_of(next, salt) == row)) { next = none; }
            atomicStore(&heap[picks + row], next);
            pick = next;
        }
        """, "number");

    /// <summary>
    /// Words of bits, rows, what is known, what is new, the number of the first row, picks, groups. Everything that is known is new again,
    /// so that whatever waits for rows that were found this way is looked at.
    /// </summary>
    public static readonly string End = ForEach("""
        var bits = 0u;
        for (var i = 0u; i < 32u && row * 32u + i < at(1u); i++) { if (load(at(5u) + group_of(6u, at(4u) + row * 32u + i)) == 0u) { bits |= 1u << i; } }
        atomicStore(&heap[at(2u) + row], bits);
        atomicStore(&heap[at(3u) + row], bits);
        """);

    public static IReadOnlyList<string> All { get; } = [Begin, Unite, Offer, Follow, End];
}
