namespace Canopy.WebGpu;

/// <summary>
/// The kernels that add candidates to the table of a growing fact. Its rows only get more, so each keeps its number. A fact
/// is found by the row it is about, or by a hash of its words. What finds it holds a row, or for as long as a candidate
/// has only claimed the place, the candidate. Which of several equal candidates that is does not matter.
/// </summary>
static class GpuGrowing
{
    const string Common = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        const none = 0xffffffffu;
        const claim = 0x80000000u;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn hash_word(hash: u32, word: u32) -> u32 {
            let mixed = (hash ^ word) * 0x9E3779B1u;
            return mixed ^ (mixed >> 15u);
        }

        """;

    static string ForEach(string body, bool isShared = false, string helpers = "")
    {
        var text = Common + helpers + $$"""
            @compute @workgroup_size(64)
            fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
                let row = (group.y * 32768u + group.x) * 64u + member;
                if (row >= at(0u)) { return; }
                {{body}}
            }
            """;
        return isShared ? text.Replace("heap: array<u32>", "heap: array<atomic<u32>>") : text;
    }

    const string Claim = """
        // Takes a place that has nothing, and gives what was there before.
        fn take(place: u32, value: u32) -> u32 {
            loop {
                let result = atomicCompareExchangeWeak(&heap[place], none, value);
                if (result.exchanged) { return none; }
                if (result.old_value != none) { return result.old_value; }
            }
            return none;
        }

        """;

    /// <summary>Rows, old column, new column, how many words are old, value. A longer column whose new words are all the same.</summary>
    public static readonly string Widen = ForEach("""
        var value = script[4];
        if (row < state[script[3]]) { value = heap[at(1u) + row]; }
        heap[at(2u) + row] = value;
        """);

    /// <summary>Rows, slots, words. Finds a place for every row that is known. No two are equal.</summary>
    public static readonly string Rehash = ForEach("""
        let size = state[script[1] + 1u];
        var hash = 0u;
        for (var i = 0u; i < script[2]; i++) { hash = hash_word(hash, atomicLoad(&heap[at(3u + i) + row])); }
        var place = hash % size;
        while (take(at(1u) + place, row) != none) {
            place += 1u;
            if (place == size) { place = 0u; }
        }
        """, isShared: true, Claim);

    // Candidates, slots, flags, found, sizes of sets or 0, keys, words, then the words of candidates and of what is known.
    // The candidate that is the first with its words claims the place where they belong.
    public static readonly string Find = ForEach("""
        var isNew = 0u;
        var found = none;
        var isKnown = false;
        if (script[4] != 0u) { isKnown = bitcast<i32>(atomicLoad(&heap[at(4u) + atomicLoad(&heap[at(5u) + row])])) < 0; }
        if (!isKnown) {
            let words = script[6];
            let size = state[script[1] + 1u];
            var hash = 0u;
            for (var i = 0u; i < words; i++) { hash = hash_word(hash, atomicLoad(&heap[at(7u + i) + row])); }
            var place = hash % size;
            loop {
                let held = take(at(1u) + place, claim | row);
                if (held == none) { isNew = 1u; break; }
                var isSame = true;
                for (var i = 0u; i < words; i++) {
                    let mine = atomicLoad(&heap[at(7u + i) + row]);
                    if (held >= claim) { isSame = isSame && mine == atomicLoad(&heap[at(7u + i) + (held ^ claim)]); }
                    else { isSame = isSame && mine == atomicLoad(&heap[at(7u + words + i) + held]); }
                }
                if (isSame) { break; }
                place += 1u;
                if (place == size) { place = 0u; }
            }
            found = at(1u) + place;
        }
        atomicStore(&heap[at(2u) + row], isNew);
        atomicStore(&heap[at(3u) + row], found);
        """, isShared: true, Claim);

    /// <summary>Candidates, index, flags, found, keys. The same for facts that are found by a row.</summary>
    public static readonly string FindRow = ForEach("""
        let found = at(1u) + atomicLoad(&heap[at(4u) + row]);
        let held = take(found, claim | row);
        atomicStore(&heap[at(2u) + row], select(0u, 1u, held == none));
        atomicStore(&heap[at(3u) + row], found);
        """, isShared: true, Claim);

    /// <summary>Candidates, flags, places, found, rows before, columns, and for each where it is, where it goes and its words.</summary>
    public static readonly string Add = ForEach("""
        if (heap[at(1u) + row] == 0u) { return; }
        let to_ = at(4u) + heap[at(2u) + row];
        heap[heap[at(3u) + row]] = to_;
        for (var i = 0u; i < script[5]; i++) {
            let words = script[8u + 3u * i];
            for (var j = 0u; j < words; j++) { heap[at(7u + 3u * i) + to_ * words + j] = heap[at(6u + 3u * i) + row * words + j]; }
        }
        """);

    /// <summary>New rows, rows before, keys, first, next, sizes. Puts new members before the others of their set.</summary>
    public static readonly string Link = ForEach("""
        let member_ = at(1u) + row;
        let key = atomicLoad(&heap[at(2u) + member_]);
        atomicStore(&heap[at(4u) + member_], atomicExchange(&heap[at(3u) + key], member_));
        atomicAdd(&heap[at(5u) + key], 1u);
        """, isShared: true);

    /// <summary>New rows, rows before, keys, sizes, limit. A set that has too many members is unknown from now on.</summary>
    public static readonly string Limit = ForEach("""
        let size = at(3u) + atomicLoad(&heap[at(2u) + at(1u) + row]);
        if (bitcast<i32>(atomicLoad(&heap[size])) > i32(script[4])) { atomicStore(&heap[size], 0x80000000u); }
        """, isShared: true);

    /// <summary>
    /// Candidates, flags, found, best, whether the largest wins, broken or 0, words, then those of candidates and of what is
    /// known. Finds the best candidate for each fact, if one is better than what is known.
    /// </summary>
    public static readonly string Best = ForEach("""
        if (atomicLoad(&heap[at(1u) + row]) != 0u) { return; }
        let place = atomicLoad(&heap[at(2u) + row]);
        if (place == none) { return; }
        let known = atomicLoad(&heap[place]);
        let best = at(3u) + known;
        loop {
            let held = atomicLoad(&heap[best]);
            var order = 0;
            for (var i = 0u; i < script[6] && order == 0; i++) {
                let mine = atomicLoad(&heap[at(7u + i) + row]);
                var other = 0u;
                if (held == none) { other = atomicLoad(&heap[at(7u + script[6] + i) + known]); } else { other = atomicLoad(&heap[at(7u + i) + held]); }
                if (mine != other) { order = select(-1, 1, mine > other); }
            }
            if (order == 0) { return; }
            if (script[5] != 0u) {
                atomicStore(&heap[at(5u)], 1u);
                return;
            }
            if ((order > 0) != (script[4] != 0u)) { return; }
            if (atomicCompareExchangeWeak(&heap[best], held, row).exchanged) { return; }
        }
        """, isShared: true);

    /// <summary>Candidates, flags, found, best, rows before, better, columns, and for each where it is, where it goes and its words.</summary>
    public static readonly string Improve = ForEach("""
        heap[at(5u) + row] = 0u;
        if (heap[at(1u) + row] != 0u) { return; }
        let place = heap[at(2u) + row];
        if (place == none) { return; }
        let to_ = heap[place];
        if (heap[at(3u) + to_] != row) { return; }
        for (var i = 0u; i < script[6]; i++) {
            let words = script[9u + 3u * i];
            for (var j = 0u; j < words; j++) { heap[at(8u + 3u * i) + to_ * words + j] = heap[at(7u + 3u * i) + row * words + j]; }
        }

        // A row that is new is listed as such already.
        if (to_ < at(4u)) { heap[at(5u) + row] = 1u; }
        """);

    /// <summary>New rows, rows before, new, changed or 0, keys.</summary>
    public static readonly string ListNew = ForEach("""
        let to_ = at(1u) + row;
        heap[at(2u) + row] = to_;
        if (script[3] != 0u) { heap[at(3u) + row] = heap[at(4u) + to_]; }
        """);

    /// <summary>Candidates, better, places, how many are new, found, new, changed or 0, keys.</summary>
    public static readonly string ListBetter = ForEach("""
        if (heap[at(1u) + row] == 0u) { return; }
        let place = at(3u) + heap[at(2u) + row];
        heap[at(5u) + place] = heap[heap[at(4u) + row]];
        if (script[6] != 0u) { heap[at(6u) + place] = heap[at(7u) + row]; }
        """);

    /// <summary>New rows, rows before, keys, stamps, flags. One of the new members of each set stands for all of them.</summary>
    public static readonly string Stamp = ForEach("""
        let key = atomicLoad(&heap[at(2u) + at(1u) + row]);
        atomicStore(&heap[at(4u) + row], 1u - atomicExchange(&heap[at(3u) + key], 1u));
        """, isShared: true);

    /// <summary>New rows, rows before, keys, stamps, flags, places, changed.</summary>
    public static readonly string ListSets = ForEach("""
        if (heap[at(4u) + row] == 0u) { return; }
        let key = heap[at(2u) + at(1u) + row];
        heap[at(6u) + heap[at(5u) + row]] = key;
        heap[at(3u) + key] = 0u;
        """);

    public static IReadOnlyList<string> All { get; } =
        [Widen, Rehash, Find, FindRow, Add, Link, Limit, Best, Improve, ListNew, ListBetter, Stamp, ListSets];
}
