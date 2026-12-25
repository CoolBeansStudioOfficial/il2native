namespace Canopy.WebGpu;

/// <summary>
/// The kernels that group many rows by a hash table. Only the groups are sorted then, which saves most of the work if there are far fewer of
/// them (Wu, Koutsoukos and Alonso, "Efficiently Processing Joins and Grouped Aggregations on GPUs", SIGMOD 2025).
/// </summary>
/// <remarks>
/// No invocation waits for another one: a place is claimed with one exchange, and whoever finds it claimed compares rows or goes on. A card
/// promises nothing about which invocations go on while others wait.
/// </remarks>
static class GpuHashing
{
    /// <summary>
    /// From how many rows on a table is tried, as a power of two, unless <see cref="GpuBounds.HashRows"/> says otherwise. A graph has the
    /// kernels of the table only if its longest input has so many rows: at a million they save at most a fifth with few groups, and with many
    /// they cost as much, although they then have nothing to do.
    /// </summary>
    public const int LeastRows = 21;

    /// <summary>
    /// The fewest and the most groups for which a table is faster. Many rows would want the same place at fewer. At a million the table and the sort
    /// are about level on an RTX 4070 SUPER, and the sort is ahead on an RTX 5070 Laptop.
    /// </summary>
    const int LeastGroups = 64, MostGroups = 1 << 19;

    /// <summary>The most places a table has. If more than half of them are taken it is given up.</summary>
    const int MostPlaces = 2 * MostGroups;

    const int RowsInSample = 4096, PlacesInSample = 5632;

    /// <summary>The words that the sample needs: the hashes it has seen, how often each, and three counts.</summary>
    public const int WordsOfSample = 2 * PlacesInSample + 3;

    const string Heap = """
        @group(0) @binding(0) var<storage, read_write> heap: array<atomic<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn load(place: u32) -> u32 { return atomicLoad(&heap[place]); }

        """;

    /// <summary>A kernel that handles each row by itself. The first number of its script is where the row count is.</summary>
    static string ForEach(string body, string helpers = "") => Heap + helpers + $$"""
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row >= at(0u)) { return; }
            {{body}}
        }
        """;

    static readonly string Hash = """
        fn mix(value: u32) -> u32 {
            var h = value;
            h = (h ^ (h >> 16u)) * 0x85ebca6bu;
            h = (h ^ (h >> 13u)) * 0xc2b2ae35u;
            return h ^ (h >> 16u);
        }

        """;

    // One, rows, the sample's words, what is chosen, how many words, words. Some rows are looked at to say how many groups there are. If all groups
    // have about as many rows, how many are seen once and twice says it: the rows looked at, times those seen once, by twice those seen twice. The
    // same number comes of adding, to the groups seen, the square of those seen once by twice those seen twice, which is in general only the fewest
    // there can be (Pan, Chao and Foissner, 2009, for Chao's bound of 1984). So if it is much less, some groups have most rows.
    public static readonly string Sample = Heap + Hash + $$"""
        var<workgroup> one_count: atomic<u32>;
        var<workgroup> two_count: atomic<u32>;
        var<workgroup> any_count: atomic<u32>;

        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let rows = at(1u);
            let seen = at(2u);
            let times = seen + {{PlacesInSample}}u;
            if (rows >= script[5u + script[4]]) {
                for (var i = member; i < {{RowsInSample}}u; i += 256u) {
                    let row = i * (rows / {{RowsInSample}}u);
                    var hash = 0u;
                    for (var w = 0u; w < script[4]; w++) { hash = mix((hash * 31u) ^ load(at(5u + w) + row)); }
                    hash = max(hash, 1u);
                    var place = hash % {{PlacesInSample}}u;
                    loop {
                        var other = load(seen + place);
                        if (other == 0u) {
                            let claim = atomicCompareExchangeWeak(&heap[seen + place], 0u, hash);
                            if (claim.exchanged) { break; }
                            other = claim.old_value;
                            if (other == 0u) { continue; }
                        }
                        if (other == hash) { break; }
                        place = (place + 1u) % {{PlacesInSample}}u;
                    }
                    atomicAdd(&heap[times + place], 1u);
                }
            }
            storageBarrier();
            workgroupBarrier();
            for (var i = member; i < {{PlacesInSample}}u; i += 256u) {
                let count = load(times + i);
                if (count != 0u) { atomicAdd(&any_count, 1u); }
                if (count == 1u) { atomicAdd(&one_count, 1u); }
                if (count == 2u) { atomicAdd(&two_count, 1u); }
            }
            workgroupBarrier();
            if (member != 0u) { return; }
            let groups = f32(atomicLoad(&any_count));
            let once = f32(atomicLoad(&one_count));
            let twice = f32(atomicLoad(&two_count));
            var about = groups;
            if (once != 0.0) { about = select({{RowsInSample}}.0 * once / (2.0 * twice), f32(rows), twice == 0.0); }
            if (once != 0.0 && twice != 0.0 && {{RowsInSample}}.0 * once * 4.0 > 5.0 * (2.0 * twice * groups + once * once)) { about = max(groups, once * f32(rows) / {{2 * RowsInSample}}.0); }
            var places = 0u;
            if (rows >= script[5u + script[4]] && groups >= {{LeastGroups}}.0 && about <= min({{MostGroups}}.0, f32(rows) / 8.0)) {
                places = 4096u;
                while (f32(places) < about * 4.0 && places < {{MostPlaces}}u) { places *= 2u; }
            }
            atomicStore(&heap[at(3u)], places);
        }
        """;

    // Rows, slots, places, the place of each row, the first row of each place, how many places are taken and after that whether those are too many,
    // how many words, words. A slot has one row of its group, and one, so that zero is none. If few groups have most rows, a sample does not show how
    // many others there are, so places are counted while they are taken, and once half of them are, the others go no further.
    public static readonly string Find = ForEach("""
            let counted = at(5u);
            if (load(counted + 1u) != 0u) { return; }
            var hash = 0u;
            for (var w = 0u; w < script[6]; w++) { hash = mix((hash * 31u) ^ load(at(7u + w) + row)); }
            let slots = at(1u);
            let mask = at(2u) - 1u;
            var place = hash & mask;
            var steps = 0u;
            loop {
                var other = load(slots + place);
                if (other == 0u) {
                    let claim = atomicCompareExchangeWeak(&heap[slots + place], 0u, row + 1u);
                    if (claim.exchanged) {
                        if (atomicAdd(&heap[counted], 1u) >= at(2u) / 2u) { atomicStore(&heap[counted + 1u], 1u); }
                        break;
                    }
                    other = claim.old_value;
                    if (other == 0u) { continue; }
                }
                var is_same = true;
                for (var w = 0u; w < script[6] && is_same; w++) { is_same = load(at(7u + w) + row) == load(at(7u + w) + other - 1u); }
                if (is_same) { break; }
                place = (place + 1u) & mask;
                steps++;
                // So many are only taken in a row if there are too many. What is found is not used then.
                if (steps > 256u) {
                    atomicStore(&heap[counted + 1u], 1u);
                    return;
                }
            }
            atomicStore(&heap[at(3u) + row], place);
            atomicMin(&heap[at(4u) + place], row);
        """, Hash);

    // Rows, the place of each row, values, totals. The words of a total are added one at a time: whoever makes the low one wrap adds one to the high
    // one, so the total is right whatever the order.
    public static readonly string Total = ForEach("""
            let place = at(3u) + 2u * load(at(1u) + row);
            let low = load(at(2u) + 2u * row);
            let before = atomicAdd(&heap[place], low);
            atomicAdd(&heap[place + 1u], load(at(2u) + 2u * row + 1u) + select(0u, 1u, before + low < before));
        """);

    // Rows, the place of each row, best rows and one (zero is none), how many words, whether to take the last, words.
    public static readonly string Best = ForEach("""
            let best = at(2u) + load(at(1u) + row);
            var held = load(best);
            loop {
                if (held != 0u && !is_better(row, held - 1u)) { break; }
                let claim = atomicCompareExchangeWeak(&heap[best], held, row + 1u);
                if (claim.exchanged) { break; }
                held = claim.old_value;
            }
        """, """
        fn is_better(a: u32, b: u32) -> bool {
            let isLast = script[4] != 0u;
            for (var w = 0u; w < script[3]; w++) {
                let x = load(at(5u + w) + a);
                let y = load(at(5u + w) + b);
                if (x != y) { return (x < y) != isLast; }
            }
            return a != b && (a < b) != isLast;
        }

        """);

    // Places, slots, flags.
    public static readonly string Flags = ForEach("atomicStore(&heap[at(2u) + row], select(0u, 1u, load(at(1u) + row) != 0u));");

    // Groups, the places of groups, the first row of each place, how many words, then each word and where its word of each group goes.
    public static readonly string Words = ForEach("""
            let first = load(at(2u) + load(at(1u) + row));
            for (var w = 0u; w < script[3]; w++) { atomicStore(&heap[at(5u + 2u * w) + row], load(at(4u + 2u * w) + first)); }
        """);

    // Groups, order, the places of groups, what each place has, the result, words of a row, and what to take away from each word.
    public static readonly string Give = ForEach("""
            let place = load(at(2u) + load(at(1u) + row));
            let width = script[5];
            for (var w = 0u; w < width; w++) { atomicStore(&heap[at(4u) + width * row + w], load(at(3u) + width * place + w) - script[6]); }
        """);

    public static readonly IReadOnlyList<string> All = [Sample, Find, Total, Best, Flags, Words, Give];
}
