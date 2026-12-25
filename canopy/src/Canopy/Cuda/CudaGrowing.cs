namespace Canopy.Cuda;

/// <summary>
/// The kernels that add candidates to the table of a growing fact. Its rows only get more, so each keeps its number. A fact
/// is found by the row it is about, or by a hash of its words. What finds it holds a row, or for as long as a candidate has
/// only claimed the place, the candidate. Which of several equal candidates that is does not matter.
/// </summary>
/// <remarks>
/// A place of the hash table has 64 bits and is taken at once: the whole hash and the row. So rows are compared only if
/// their hashes are equal, and going on to the next place reads nothing else.
/// </remarks>
static class CudaGrowing
{
    const string Common = """
        const uint claim = 0x80000000u;
        const ulong nothing = 0xfffffffffffffffful;
        uint size_of(uint number) { return (uint)(state[arg(number) + 1u] / 8ul); }

        // What a place holds. Those of facts about rows have 32 bits.
        uint held_at(uint number, bool isWide, uint place) { return isWide ? (uint)wides(number)[place] : words(number)[place]; }

        """;

    static string ForEach(string body, string helpers = "") => CudaLibrary.ForEach(body, Common + helpers);

    /// <summary>Rows, old column, new column, where the state says how many rows are old, value. A longer column whose new rows are all the same.</summary>
    public static readonly string Widen = ForEach("""
        if (row >= (uint)state[arg(3u)]) { words(2u)[row] = arg(4u); }
        else if (state[arg(5u)] != 0ul) { words(2u)[row] = words(1u)[row]; }
        """);

    /// <summary>Rows, slots, words. Finds a place for every row that is known. No two are equal.</summary>
    public static readonly string Rehash = ForEach("""
        var size = size_of(1u);
        uint hash = 0u;
        for (uint i = 0u; i < arg(2u); i++) { hash = hash_word(hash, words(3u + i)[row]); }
        var place = hash % size;
        var slots = wides(1u);
        while (atomicCas(&slots[place], nothing, ((ulong)hash << 32) | row) != nothing) {
            place += 1u;
            if (place == size) { place = 0u; }
        }
        """);

    /// <summary>
    /// Its part of an epoch, candidates, slots, places of those that are new, found, sizes of sets or 0, keys, how many are new,
    /// words, then the words of candidates and of what is known. The first candidate with its words claims the place where they
    /// belong. What is new is numbered in the same pass.
    /// </summary>
    public static readonly string Find = CudaLibrary.Chain(
        "at(1u)",
        """
        words(4u)[row] = none;
        if (arg(5u) != 0u && ((int*)at(5u))[words(6u)[row]] < 0) { return 0u; }
        var count = arg(8u);
        var size = size_of(2u);
        uint hash = 0u;
        for (uint i = 0u; i < count; i++) { hash = hash_word(hash, words(9u + i)[row]); }
        var place = hash % size;
        var slots = wides(2u);
        var mine = ((ulong)hash << 32) | claim | row;
        while (true) {
            var other = read(&slots[place]);
            if (other == nothing) { other = atomicCas(&slots[place], nothing, mine); }
            if (other == nothing) {
                words(4u)[row] = place;
                return 1u;
            }
            if ((uint)(other >> 32) == hash) {
                var held = (uint)other;
                var isSame = true;
                for (uint i = 0u; i < count && isSame; i++) {
                    isSame = words(9u + i)[row] == (held >= claim ? words(9u + i)[held ^ claim] : words(9u + count + i)[held]);
                }
                if (isSame) { break; }
            }
            place += 1u;
            if (place == size) { place = 0u; }
        }
        words(4u)[row] = place;
        return 0u;
        """,
        "words(3u)[row] = value != 0u ? place : none;",
        "state[arg(7u)] = total;", isFlag: true, each: 8, helpers: Common);

    /// <summary>Its part of an epoch, candidates, index, places of those that are new, found, keys, 0, how many are new. The same for facts that are found by a row.</summary>
    public static readonly string FindRow = CudaLibrary.Chain(
        "at(1u)",
        """
        var key = words(5u)[row];
        words(4u)[row] = key;
        var other = read(&words(2u)[key]);
        if (other != none) { return 0u; }
        return atomicCas(&words(2u)[key], none, claim | row) == none ? 1u : 0u;
        """,
        "words(3u)[row] = value != 0u ? place : none;",
        "state[arg(7u)] = total;", isFlag: true, helpers: Common);

    /// <summary>Copies one row of a column, whose bytes the script says after both places.</summary>
    const string Copy = """
        void copy_row(uint number, uint source, uint target) {
            var size = arg(number + 2u);
            if (size == 4u) { words(number + 1u)[target] = words(number)[source]; }
            else if (size == 8u) { wides(number + 1u)[target] = wides(number)[source]; }
            else { bytes(number + 1u)[target] = bytes(number)[source]; }
        }

        """;

    /// <summary>Candidates, places of those that are new, found, slots or index, whether it is slots, rows before, columns, and for each where it is, where it goes and its bytes.</summary>
    public static readonly string Add = ForEach("""
        var place = words(1u)[row];
        if (place == none) { return; }
        var to = (uint)at(5u) + place;
        var found = words(2u)[row];
        if (arg(4u) != 0u) { wides(3u)[found] = (wides(3u)[found] & 0xffffffff00000000ul) | to; } else { words(3u)[found] = to; }
        for (uint i = 0u; i < arg(6u); i++) { copy_row(7u + 3u * i, row, to); }
        """, Copy);

    /// <summary>New rows, rows before, keys, first, next, sizes. Puts new members before the others of their set.</summary>
    public static readonly string Link = ForEach("""
        var added = (uint)at(1u) + row;
        var key = words(2u)[added];
        words(4u)[added] = atomicExchange(&words(3u)[key], added);
        atomicAdd(&words(5u)[key], 1u);
        """);

    /// <summary>New rows, rows before, keys, sizes, limit. A set that has too many members is unknown from now on.</summary>
    public static readonly string Limit = ForEach("""
        var size = &words(3u)[words(2u)[(uint)at(1u) + row]];
        if ((int)read(size) > (int)arg(4u)) { write(size, 0x80000000u); }
        """);

    /// <summary>
    /// Candidates, places of those that are new, found, slots or index, whether it is slots, best, whether the largest wins,
    /// broken or 0, words, then those of candidates and of what is known. Finds the best candidate for each fact, if one is
    /// better than what is known.
    /// </summary>
    public static readonly string Best = ForEach("""
        if (words(1u)[row] != none) { return; }
        var place = words(2u)[row];
        if (place == none) { return; }
        var known = held_at(3u, arg(4u) != 0u, place);
        var best = &words(5u)[known];
        var count = arg(8u);
        var held = read(best);
        while (true) {
            int order = 0;
            for (uint i = 0u; i < count && order == 0; i++) {
                var mine = words(9u + i)[row];
                var other = held == none ? words(9u + count + i)[known] : words(9u + i)[held];
                if (mine != other) { order = mine > other ? 1 : -1; }
            }
            if (order == 0) { return; }
            if (arg(7u) != 0u) {
                write(words(7u), 1u);
                return;
            }
            if ((order > 0) != (arg(6u) != 0u)) { return; }
            var before = atomicCas(best, held, row);
            if (before == held) { return; }
            held = before;
        }
        """);

    /// <summary>
    /// Its part of an epoch, candidates, places of those that are new, found, slots or index, whether it is slots, best, rows
    /// before, how many are new, lists of rows that are new or better, of rows they are about or 0, keys, where the number of
    /// better ones goes, columns, and for each where it is, where it goes and its bytes. A row that is new is listed as such already.
    /// </summary>
    public static readonly string Improve = CudaLibrary.Chain(
        "at(1u)",
        """
        if (words(2u)[row] != none) { return 0u; }
        var place = words(3u)[row];
        if (place == none) { return 0u; }
        var to = held_at(4u, arg(5u) != 0u, place);
        if (words(6u)[to] != row) { return 0u; }
        for (uint i = 0u; i < arg(13u); i++) { copy_row(14u + 3u * i, row, to); }
        return to < (uint)at(7u) ? 1u : 0u;
        """,
        """
        if (value == 0u) { return; }
        var target = (uint)at(8u) + place;
        words(9u)[target] = held_at(4u, arg(5u) != 0u, words(3u)[row]);
        if (arg(10u) != 0u) { words(10u)[target] = words(11u)[row]; }
        """,
        "state[arg(12u)] = total;", isFlag: true, each: 8, helpers: Common + Copy);

    /// <summary>New rows, rows before, new, changed or 0, keys.</summary>
    public static readonly string ListNew = ForEach("""
        var to = (uint)at(1u) + row;
        words(2u)[row] = to;
        if (arg(3u) != 0u) { words(3u)[row] = words(4u)[to]; }
        """);

    /// <summary>
    /// Its part of an epoch, new rows, rows before, keys, stamps, changed, how many. Lists each set that has new members once.
    /// Whoever stamps it first stands for all.
    /// </summary>
    public static readonly string ListSets = CudaLibrary.Chain(
        "at(1u)", "return 1u - atomicExchange(&words(4u)[words(3u)[(uint)at(2u) + row]], 1u);",
        "if (value != 0u) { words(5u)[place] = words(3u)[(uint)at(2u) + row]; }",
        "state[arg(6u)] = total;", isFlag: true, each: 8);

    /// <summary>Changed rows, changed, stamps. Takes the stamps away again.</summary>
    public static readonly string Unstamp = ForEach("words(2u)[words(1u)[row]] = 0u;");

    public static IReadOnlyList<string> All { get; } = [Widen, Rehash, Find, FindRow, Add, Link, Limit, Best, Improve, ListNew, ListSets, Unstamp];
}
