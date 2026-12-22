namespace Canopy.Cuda;

/// <summary>
/// The kernels that find rows which lead to each other, after ECL-SCC (Alabandi, Sands, Biros and Burtscher, SC 2023).
/// Every row learns the highest row that leads to it and the highest one it leads to. If both are the same, it is in the
/// group of that one. A link whose ends learned different things is in no group and is dropped. Then what is left begins
/// again. What a row learned is learned from too, so long chains take few rounds.
/// </summary>
/// <remarks>Both things that a row learned lie next to each other, so each link reads 64 bits at once for each of its ends.</remarks>
static class CudaComponents
{
    const string Common = """
        // Rows compete by a number that looks random, so that no order of them is a bad one. Zero is no row.
        uint height(uint row) { return (row + 1u) * 0x9E3779B1u; }
        uint row_of(uint height_) { return height_ * 0xE8B2F51u - 1u; }
        // The lower half is who leads here, and the upper half where this leads.
        uint* ends(uint number, uint row, uint side) { return words(number) + 2u * row + side; }

        """;

    static string ForEach(string body) => CudaLibrary.ForEach(body, Common);

    /// <summary>Its part of an epoch, links, from, to, rows, links left, how many. Lists the links between different rows.</summary>
    public static readonly string Exists = CudaLibrary.Chain(
        "at(1u)",
        """
        var a = words(2u)[row];
        var b = words(3u)[row];
        var rows = (uint)at(4u);
        return a < rows && b < rows && a != b ? 1u : 0u;
        """, "if (value != 0u) { words(5u)[place] = row; }", "state[arg(6u)] = total;", isFlag: true);

    /// <summary>Rows, learned, group. Rows that have no group yet know only themselves.</summary>
    public static readonly string Begin = ForEach("if (words(2u)[row] == 0u) { wides(1u)[row] = (ulong)height(row) * 0x100000001ul; }");

    /// <summary>Links, links left, from, to, learned, changed.</summary>
    public static readonly string Spread = ForEach("""
        var link = words(1u)[row];
        var a = words(2u)[link];
        var b = words(3u)[link];
        var from = read(&wides(4u)[a]);
        var to = read(&wides(4u)[b]);
        var above = (uint)from;
        var below = (uint)(to >> 32);
        var changed = false;
        if ((uint)to < above) { changed = atomicMax(ends(4u, b, 0u), above) < above; }
        if ((uint)(from >> 32) < below) { if (atomicMax(ends(4u, a, 1u), below) < below) { changed = true; } }
        if (changed) { write(words(5u), 1u); }
        """);

    /// <summary>Rows, learned, group, changed. What leads to a row that leads here leads here.</summary>
    public static readonly string Shorten = ForEach("""
        if (words(2u)[row] != 0u) { return; }
        var mine = read(&wides(1u)[row]);
        var above = read(ends(1u, row_of((uint)mine), 0u));
        var below = read(ends(1u, row_of((uint)(mine >> 32)), 1u));
        var changed = false;
        if (above > (uint)mine) { changed = atomicMax(ends(1u, row, 0u), above) < above; }
        if (below > (uint)(mine >> 32)) { if (atomicMax(ends(1u, row, 1u), below) < below) { changed = true; } }
        if (changed) { write(words(3u), 1u); }
        """);

    /// <summary>
    /// Its part of an epoch, links, links left, from, to, learned, links that stay, how many. A link stays only between rows that
    /// learned the same, but not who they are.
    /// </summary>
    public static readonly string Stays = CudaLibrary.Chain(
        "at(1u)",
        """
        var link = words(2u)[row];
        var learned = wides(5u)[words(3u)[link]];
        return learned == wides(5u)[words(4u)[link]] && (uint)learned != (uint)(learned >> 32) ? 1u : 0u;
        """, "if (value != 0u) { words(6u)[place] = words(2u)[row]; }", "state[arg(7u)] = total;", isFlag: true, helpers: Common);

    /// <summary>Rows, learned, group.</summary>
    public static readonly string Assign = ForEach("""
        if (words(2u)[row] != 0u) { return; }
        var learned = wides(1u)[row];
        if ((uint)learned == (uint)(learned >> 32)) { words(2u)[row] = (uint)learned; }
        """);

    /// <summary>Rows, group, first. A row that no link was left for is a group of its own.</summary>
    public static readonly string First = ForEach("""
        var group = words(1u)[row];
        if (group == 0u) {
            group = height(row);
            words(1u)[row] = group;
        }
        atomicMin(&words(2u)[row_of(group)], row);
        """);

    /// <summary>Rows, group, first.</summary>
    public static readonly string Name = ForEach("words(1u)[row] = words(2u)[row_of(words(1u)[row])];");

    public static IReadOnlyList<string> All { get; } = [Exists, Begin, Spread, Shorten, Stays, Assign, First, Name];
}
