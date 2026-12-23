namespace Canopy.Cuda;

/// <summary>
/// Kernels for facts that spread along chains too long to follow step by step. Every row that is not known picks one of the rows
/// that would make it known. Then all of them follow what they picked at once, and each goes on with what the row it came to
/// has found out so far, so the distance doubles. Rows that come to a known one are known. The others have learned nothing, and
/// what they did not pick is left to the next steps (pointer jumping, as in Hirschberg, 1976, on one tree at a time).
/// </summary>
/// <remarks>
/// A pick is zero for a row that is known, all ones for a row that nothing is left for, and otherwise says which row it is. The
/// rows of all facts have numbers one after another. Which of several rows is picked changes with a salt.
/// </remarks>
static class CudaLeaping
{
    /// <summary>How far one row follows others before it gives up, which only a circle takes.</summary>
    const int MostSteps = 1 << 12;

    public const string Picks = """
        uint pick_of(uint row, uint salt) { return (row + 1u) * 0x9E3779B1u + salt; }
        uint row_of(uint pick, uint salt) { return (pick - salt) * 0xE8B2F51u - 1u; }

        """;

    /// <summary>Rows, what is known of them, the number of the first, picks.</summary>
    public static readonly string Begin = CudaLibrary.ForEach("words(3u)[(uint)at(2u) + row] = (words(1u)[row >> 5] >> (row & 31u) & 1u) != 0u ? 0u : none;");

    /// <summary>
    /// The rows of the fact that is waited for, where the links of each begin or 0 if it has one, where they lead, the numbers of
    /// both facts' first rows, how many rows the other has, picks, salt. Each link offers its row to the one it leads to.
    /// </summary>
    public static readonly string Offer = CudaLibrary.ForEach(
        """
        var from = row;
        if (arg(1u) != 0u) {
            var starts = words(1u);
            uint low = 0u;
            var high = (uint)at(0u);
            while (high - low > 1u) {
                var middle = (low + high) / 2u;
                if (starts[middle] <= row) { low = middle; } else { high = middle; }
            }
            from = low;
        }
        var to = words(2u)[row];
        if (to >= (uint)at(5u)) { return; }
        var picks = words(6u);
        var own = (uint)at(3u) + from;
        var other = (uint)at(4u) + to;
        if (own == other || read(picks + other) == 0u) { return; }
        var salt = (uint)at(7u) * 0x85EBCA6Bu;
        if (read(picks + own) == 0u) {
            write(picks + other, 0u);
            return;
        }
        var pick = pick_of(own, salt);
        if (pick != none && pick != 0u) { atomicMin(picks + other, pick); }
        """,
        Picks + """
        uint links() {
            var rows = (uint)at(0u);
            if (arg(1u) == 0u) { return rows; }
            return words(1u)[rows];
        }

        """,
        "is_idle() ? 0u : links()");

    /// <summary>
    /// Rows of all facts, picks, salt. The rows that are at work at the same time are scattered over all of them. Neighbors often
    /// lead to each other, and those that have not begun know nothing yet that would help.
    /// </summary>
    public static readonly string Follow = CudaLibrary.ForEach(
        $$"""
        var row = (number * 0x9E3779B1u) & (rounded_up((uint)at(0u)) - 1u);
        if (row >= (uint)at(0u)) { return; }
        var picks = words(1u);
        var salt = (uint)at(2u) * 0x85EBCA6Bu;
        var pick = read(picks + row);
        for (uint step = 0u; pick != 0u && pick != none; step++) {
            var next = read(picks + row_of(pick, salt));
            if (next != 0u && (step == {{MostSteps}}u || row_of(next, salt) == row)) { next = none; }
            write(picks + row, next);
            pick = next;
        }
        """,
        Picks + "uint rounded_up(uint rows) { return rows < 2u ? 1u : 1u << (32u - clz(rows - 1u)); }\n", "rounded_up((uint)at(0u))", row: "number");

    /// <summary>
    /// Words of bits, rows, what is known, what is new, the number of the first row, picks. Everything that is known is new again,
    /// because whoever stopped may have left any of it.
    /// </summary>
    public static readonly string End = CudaLibrary.ForEach("""
        uint bits = 0u;
        var picks = words(5u) + (uint)at(4u) + row * 32u;
        for (uint i = 0u; i < 32u && row * 32u + i < (uint)at(1u); i++) { if (picks[i] == 0u) { bits = bits | (1u << i); } }
        words(2u)[row] = bits;
        words(3u)[row] = bits;
        """);

    public static IReadOnlyList<string> All { get; } = [Begin, Offer, Follow, End];
}
