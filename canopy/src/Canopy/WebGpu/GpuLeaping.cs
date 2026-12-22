namespace Canopy.WebGpu;

/// <summary>
/// Kernels for facts that spread along chains too long to follow step by step. Every row that is not known picks one of the rows
/// that would make it known. Then all of them follow what they picked at once, and each goes on with what the row it came to
/// has found out so far, so the distance doubles. Rows that come to a known one are known. The others have learned nothing, and
/// what they did not pick is left to the next rounds (pointer jumping, as in Hirschberg, 1976, on one tree at a time).
/// </summary>
/// <remarks>
/// A pick is zero for a row that is known, all ones for a row that nothing is left for, and otherwise says which row it is. The
/// rows of all facts have numbers one after another. Which of several rows is picked changes with a salt.
/// </remarks>
static class GpuLeaping
{
    /// <summary>How far one row follows others before it gives up, which only a circle takes.</summary>
    const int MostSteps = 1 << 12;

    static string ForEach(string body, string row = "row") => $$"""
        @group(0) @binding(0) var<storage, read_write> heap: array<atomic<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        const none = 0xffffffffu;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn load(place: u32) -> u32 { return atomicLoad(&heap[place]); }
        fn pick_of(row: u32, salt: u32) -> u32 { return (row + 1u) * 0x9E3779B1u + salt; }
        fn row_of(pick: u32, salt: u32) -> u32 { return (pick - salt) * 0xE8B2F51u - 1u; }

        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let {{row}} = (group.y * 32768u + group.x) * 64u + member;
            if ({{row}} >= at(0u)) { return; }
            {{body}}
        }
        """;

    /// <summary>Rows, what is known of them, the number of the first, picks.</summary>
    public static readonly string Begin = ForEach("""
        let is_known = ((load(at(1u) + (row >> 5u)) >> (row & 31u)) & 1u) != 0u;
        atomicStore(&heap[at(3u) + at(2u) + row], select(none, 0u, is_known));
        """);

    /// <summary>
    /// Links, where those of each row of the fact that is waited for begin or 0 if it has one, where they lead, the numbers of both
    /// facts' first rows, how many rows the other and the first have, picks, salt. Each link offers its row to the one it leads to.
    /// </summary>
    public static readonly string Offer = ForEach("""
        var source = row;
        if (script[1] != 0u) {
            let starts = at(1u);
            var low = 0u;
            var high = at(6u);
            while (high - low > 1u) {
                let middle = (low + high) / 2u;
                if (load(starts + middle) <= row) { low = middle; } else { high = middle; }
            }
            source = low;
        }
        let to_ = load(at(2u) + row);
        if (to_ >= at(5u)) { return; }
        let own = at(3u) + source;
        let other = at(7u) + at(4u) + to_;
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
    /// Words of bits, rows, what is known, what is new, the number of the first row, picks. Everything that is known is new again,
    /// so that whatever waits for rows that were found this way is looked at.
    /// </summary>
    public static readonly string End = ForEach("""
        var bits = 0u;
        let picks = at(5u) + at(4u) + row * 32u;
        for (var i = 0u; i < 32u && row * 32u + i < at(1u); i++) { if (load(picks + i) == 0u) { bits |= 1u << i; } }
        atomicStore(&heap[at(2u) + row], bits);
        atomicStore(&heap[at(3u) + row], bits);
        """);

    public static IReadOnlyList<string> All { get; } = [Begin, Offer, Follow, End];
}
