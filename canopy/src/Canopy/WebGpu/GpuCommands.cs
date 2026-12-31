namespace Canopy.WebGpu;

/// <summary>
/// The commands of the WebGPU back end. Each kernel finds the numbers it works with in its part of the script: most
/// are places in the state, which hold a row count, or where a column begins in the heap.
/// </summary>
static class GpuCommands
{
    /// <summary>
    /// How many rows one workgroup of a running total handles. All its threads read at once, so this must fit in the first
    /// cache of a card.
    /// </summary>
    public const int RowsInTotal = 1024;

    /// <summary>How many rows one workgroup sorts, or merges, in its own memory.</summary>
    public const int RowsInRun = 1024;

    const string Common = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }

        """;

    /// <summary>A kernel that handles each row by itself. The first number of its script is where the row count is.</summary>
    static string ForEach(string body, string helpers = "", string rows = "at(0u)") => Common + helpers + $$"""
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row >= {{rows}}) { return; }
            {{body}}
        }
        """;

    /// <summary>
    /// Carries out the small steps between commands: frees and places columns, and works out how much there is to do.
    /// It is one thread, and everything it needs is in the state. After a failure it gives every kernel nothing to do.
    /// </summary>
    /// <remarks>
    /// One thread that goes through memory far away waits for it at each step. So all threads of a group fetch the list of places and the
    /// script, one works on them near by, and all bring the list back. If the list could be longer than there is room for near by, it
    /// stays where it is.
    /// </remarks>
    /// <param name="places">How many places there is room for near by, or zero for none. A card clears that memory each time, so it is no more than needed.</param>
    /// <param name="words">The same for the script. What is beyond that is read where it is.</param>
    static string Preparing(int places, int words) => Common + $$"""
        @group(1) @binding(0) var<storage, read_write> arguments: array<u32>;

        fn add(a: u32, b: u32) -> u32 { return select(a + b, 0xffffffffu, a + b < a); }
        // By less than 65536. Comparing with a quotient instead makes NVIDIA's compiler crash (driver 596.49).
        fn multiply(a: u32, b: u32) -> u32 {
            let high = (a >> 16u) * b + (((a & 0xffffu) * b) >> 16u);
            return select(a * b, 0xffffffffu, high > 0xffffu);
        }

        const near_words = {{words}}u;

        // Marks the slot of a column that has grown row by row, and so has as much free behind it left to it as it is long, while anything else fits.
        const GROWS = 0x80000000u;
        var<workgroup> list: array<u32, {{GpuState.WordsPerPlace * places + GpuState.AfterPlaces}}>;
        var<workgroup> orders: array<u32, near_words>;
        var<workgroup> held: u32;
        fn order(i: u32) -> u32 {
            if (i < near_words) { return orders[i]; }
            return script[i];
        }

        fn four(i: u32) -> vec4<u32> { return vec4<u32>(PLACES[i], PLACES[i + 1u], PLACES[i + 2u], PLACES[i + 3u]); }
        // The same number of four places of the list.
        fn each(i: u32) -> vec4<u32> { return vec4<u32>(PLACES[i], PLACES[i + 3u], PLACES[i + 6u], PLACES[i + 9u]); }
        fn put(i: u32, words: vec4<u32>) {
            PLACES[i] = words.x;
            PLACES[i + 1u] = words.y;
            PLACES[i + 2u] = words.z;
            PLACES[i + 3u] = words.w;
        }

        // Where the list of places has a slot, which it has.
        fn find(slot: u32) -> u32 {
            var i = FIRST;
            loop {
                let is_here = (each(i) & vec4<u32>(~GROWS)) == vec4<u32>(slot);
                if (any(is_here)) { return i + select(select(select(9u, 6u, is_here.z), 3u, is_here.y), 0u, is_here.x); }
                i += 12u;
            }
            return i;
        }

        // What a slot takes of the heap. It says its own size, and its place is as long as the next multiple of four.
        fn rounded(size: u32) -> u32 { return add(size, 3u) & ~3u; }

        fn release(slot: u32) {
            let size = rounded(state[slot + 1u]);
            if (size == 0u) { return; }
            var i = find(slot);
            let count = held - 1u;
            held = count;
            let end = FIRST + 3u * count;
            for (; i < end; i += 12u) {
                let a = four(i + 3u);
                let b = four(i + 7u);
                let c = four(i + 11u);
                put(i, a);
                put(i + 4u, b);
                put(i + 8u, c);
            }
            state[2] -= size;
            state[slot + 1u] = 0u;
        }

        // Gives a slot what another one has.
        fn hand(to_: u32, from_: u32) {
            release(to_);
            state[to_] = state[from_];
            let size = state[from_ + 1u];
            if (size == 0u) { return; }
            state[to_ + 1u] = size;
            state[from_ + 1u] = 0u;
            let own = find(from_);
            PLACES[own] = to_ | (PLACES[own] & GROWS);
        }

        fn exchange(a: u32, b: u32) {
            let first = FIRST;
            let end = first + 3u * held;
            for (var i = first; i < end; i += 3u) {
                let slot = PLACES[i] & ~GROWS;
                let grown = PLACES[i] & GROWS;
                if (slot == a) { PLACES[i] = b | grown; } else if (slot == b) { PLACES[i] = a | grown; }
            }
            let start = state[a];
            let size = state[a + 1u];
            state[a] = state[b];
            state[a + 1u] = state[b + 1u];
            state[b] = start;
            state[b + 1u] = size;
        }

        // Whether what is placed now may be left out.
        var<private> can_fail: bool;
        // Whether what is placed now has more room than anybody needs, so that it does not count as needed.
        var<private> is_spare: bool;
        // Whether what is placed now is a column that grows. It goes where it has as much free again behind it, or else where it at least
        // leaves every column that grows as much free behind it as it has, or else to the end of what free there is.
        var<private> grows: bool;
        fn place(slot: u32, wanted: u32) {
            // Kernels that read four words at a time need what has a place to begin at a multiple of four. The slot says how long it
            // was asked to be, which tables take as how many entries they have.
            let size = rounded(wanted);
            state[slot] = 0u;
            state[slot + 1u] = 0u;
            if (size == 0u) { return; }
            let first = FIRST;
            let count = held;
            var start = 0u;
            var i = 0u;
            var is_found = false;
            while (i < count && !is_found) {
                let next = each(first + 3u * i + 1u);
                let sizes = each(first + 3u * i + 2u);
                for (var k = 0u; k < 4u && i < count; k++) {
                    if (next[k] - start >= size) {
                        is_found = true;
                        break;
                    }
                    start = next[k] + sizes[k];
                    i++;
                }
            }
            // Kernels that read four words at a time need what has a place to begin at a multiple of four.
            let used = add(state[2], size);
            let is_full = i == count && state[4] - start < size;
            if (grows && !is_full) {
                var begin = 0u;
                var keep = 0u;
                var room = none;
                var room_at = 0u;
                var roomy = false;
                for (var k = 0u; k <= count; k++) {
                    var end = state[4];
                    if (k < count) { end = PLACES[first + 3u * k + 1u]; }
                    let gap = end - begin;
                    if (gap >= keep && gap - keep >= size) {
                        roomy = gap - keep - size >= size;
                        if (roomy || room == none) {
                            room = k;
                            room_at = begin + keep;
                        }
                        if (roomy) { break; }
                    }
                    if (k < count) {
                        let entry = first + 3u * k;
                        begin = PLACES[entry + 1u] + PLACES[entry + 2u];
                        keep = select(0u, PLACES[entry + 2u], (PLACES[entry] & GROWS) != 0u);
                    }
                }
                if (room != none) {
                    i = room;
                    start = room_at;
                } else {
                    var end = state[4];
                    if (i < count) { end = PLACES[first + 3u * i + 1u]; }
                    start = (end - size) & ~3u;
                }
            }
            if (is_full && can_fail) { return; }
            if (!is_spare) { state[3] = max(state[3], used - min(used, state[{{GpuState.Spare}}])); }
            if (is_full) {
                state[0] = 1u;
                state[6] = select(used, add(state[4], size), used <= state[4]);
                return;
            }
            let own = first + 3u * i;
            var j = first + 3u * count;
            for (; j >= own + 12u; j -= 12u) {
                let a = four(j - 12u);
                let b = four(j - 8u);
                let c = four(j - 4u);
                put(j - 9u, a);
                put(j - 5u, b);
                put(j - 1u, c);
            }
            for (; j > own; j -= 3u) {
                let entry = vec3<u32>(PLACES[j - 3u], PLACES[j - 2u], PLACES[j - 1u]);
                PLACES[j] = entry.x;
                PLACES[j + 1u] = entry.y;
                PLACES[j + 2u] = entry.z;
            }
            PLACES[own] = select(slot, slot | GROWS, grows);
            PLACES[own + 1u] = start;
            PLACES[own + 2u] = size;
            state[slot] = start;
            state[slot + 1u] = wanted;
            held = count + 1u;
            state[2] = used;
        }

        const none = 0xffffffffu;

        fn prepare() {
            var next = 1u;
            var isIdle = false;
            state[9] = 0u;
            state[10] = 0xffffffffu;
            loop {
                let step = order(next);
                if (step == 0u) { break; }
                let a = order(next + 1u);
                let b = order(next + 2u);
                let c = order(next + 3u);
                let d = order(next + 4u);
                let e = order(next + 5u);
                next += 6u;
                if (step == 1u) {
                    let count = state[b];
                    var groups = max(select(0u, (count - 1u) / c + 1u, count != 0u), e);
                    if (state[0] != 0u || state[1] != 0u || isIdle || (d != 0u && count <= d)) { groups = 0u; }
                    arguments[3u * a] = min(groups, 32768u);
                    arguments[3u * a + 1u] = select(1u, (groups - 1u) / 32768u + 1u, groups > 32768u);
                    arguments[3u * a + 2u] = 1u;
                    continue;
                }
                if (step == 29u) {
                    // One part of a kernel's groups: its argument, the rows, which part, and of how many.
                    let groups = select(0u, (state[b] - 1u) / 64u + 1u, state[b] != 0u);
                    let size = select(0u, (groups - 1u) / d + 1u, groups != 0u);
                    let first = min(c * size, groups);
                    var taken = min(size, groups - first);
                    if (state[0] != 0u || state[1] != 0u || isIdle) { taken = 0u; }
                    state[9] = first;
                    state[10] = first + taken;
                    arguments[3u * a] = min(taken, 32768u);
                    arguments[3u * a + 1u] = select(1u, (taken - 1u) / 32768u + 1u, taken > 32768u);
                    arguments[3u * a + 2u] = 1u;
                    continue;
                }
                if (step == 34u) {
                    // Some of a kernel's groups, or all that are left: its argument, the rows, how many a group has, how many groups come before, and how many it is at most, or zero for all.
                    // A row has a number of 31 bits, and more rows than that would have to be stored somewhere, for which there is no room.
                    if (state[b] > 0x7fffffffu && state[0] == 0u && state[1] == 0u) {
                        state[0] = 1u;
                        state[6] = 0xffffffffu;
                    }
                    let groups = select(0u, (state[b] - 1u) / c + 1u, state[b] != 0u);
                    let left = groups - min(groups, d);
                    var taken = select(left, min(left, e), e != 0u);
                    if (state[0] != 0u || state[1] != 0u || isIdle) { taken = 0u; }
                    arguments[3u * a] = min(taken, 32768u);
                    arguments[3u * a + 1u] = select(1u, (taken - 1u) / 32768u + 1u, taken > 32768u);
                    arguments[3u * a + 2u] = 1u;
                    continue;
                }
                if (step == 35u) {
                    // A dispatch that is left out, because it had nothing to do in the runs before.
                    if (arguments[3u * a] != 0u && state[0] == 0u) { state[0] = 3u; state[6] = a + 1u; }
                    continue;
                }
                if (step == 36u) {
                    // If one of them has something to do after all, nothing begins that was prepared with it.
                    if (state[0] != 0u) { for (var i = a; i < b; i++) { arguments[3u * i] = 0u; } }
                    continue;
                }
                if (step == 12u) {
                    // The rounds of a loop are over.
                    if (state[0] == 0u && state[1] == 0u && a != 0u) { state[0] = 3u; }
                    state[1] = 0u;
                    continue;
                }
                if (state[0] != 0u) { continue; }
                if (state[1] != 0u) {
                    if (step == 11u) { state[1] = 2u; }
                    continue;
                }
                switch (step) {
                    case 2u: { release(a); }
                    case 3u: { state[a] = add(multiply(state[b], c), d); }
                    case 4u: { state[a] = add(state[b], state[c]); }
                    case 5u: { state[a] = select(0u, (state[b] - 1u) / c + 1u, state[b] != 0u); }
                    case 6u: { state[a] = heap[state[b] + state[c]]; }
                    case 7u: { place(a, add(multiply(state[b], c), d)); }
                    case 8u: {
                        if (state[a] != state[b]) {
                            state[0] = 2u;
                            state[6] = c;
                        }
                    }
                    case 9u: {
                        isIdle = state[a] > state[b];
                        state[7] = select(1u, 0u, isIdle);
                    }
                    case 10u: { hand(a, b); }
                    case 11u: { state[1] = select(0u, 1u, state[a] == 0u); }
                    // Exchanges what two slots have, if a digit differs somewhere or, without a digit, if a number is not zero.
                    case 14u: {
                        if (d == none && state[c] == 0u) { continue; }
                        if (d != none && ((state[c] >> d) & e) == 0u) { continue; }
                        exchange(a, b);
                    }
                    // Rows, if a digit differs somewhere.
                    case 15u: { state[a] = select(0u, state[b], ((state[c] >> d) & e) != 0u); }
                    // Rows, if there are at most so many, or else if there are more.
                    case 16u: { state[a] = select(0u, state[b], (state[b] <= c) == (d == 0u)); }
                    // Gives a column that is too short for so many rows room for exactly so many, and keeps what it has: where it is, if what is
                    // behind it is free, or else in another place, which a gets until what is in it is copied. Says how many words that has,
                    // how many it had, and how many are to be written. A new column has room for some rows.
                    case 17u: {
                        let had = state[b + 1u];
                        state[e] = 0u;
                        state[e + 1u] = had;
                        state[e + 2u] = 0u;
                        if (had == 0u || state[c] > had / d) {
                            let size = multiply(max(state[c], 64u), d);
                            state[e] = size;
                            var stays = false;
                            if (had != 0u) {
                                let own = find(b);
                                var end = state[4];
                                if (own + 3u < FIRST + 3u * held) { end = PLACES[own + 4u]; }
                                if (end - PLACES[own + 1u] >= rounded(size)) {
                                    stays = true;
                                    state[2] += rounded(size) - rounded(had);
                                    state[3] = max(state[3], state[2]);
                                    PLACES[own] = b | GROWS;
                                    PLACES[own + 2u] = rounded(size);
                                    state[b + 1u] = size;
                                    state[a] = state[b];
                                    state[a + 1u] = 0u;
                                    state[e + 2u] = size - had;
                                }
                            }
                            if (!stays) {
                                grows = true;
                                place(a, size);
                                grows = false;
                                state[e + 2u] = size;
                            }
                        }
                    }
                    // Goes on with the new place, if there is one.
                    case 18u: { if (state[b + 1u] != 0u) { hand(a, b); } }
                    // The same for one whose content is made again, which starts a count over.
                    case 19u: {
                        let had = state[a + 1u];
                        state[d] = 0u;
                        if (had == 0u || multiply(state[b], c) > had) {
                            let words = max(max(multiply(state[b], c), multiply(had, 2u)), 64u * c);
                            release(a);
                            place(a, words);
                            state[d] = words;
                            if (e != 0u) { state[e] = 0u; }
                        }
                    }
                    case 20u: { state[a] = state[b] - state[c]; }
                    // One number if another one is not zero, and otherwise a third or zero.
                    case 21u: { state[a] = select(select(0u, state[d], d != 0u), state[b], state[c] != 0u); }
                    case 22u: { state[a] = select(0u, state[b], state[c] == 0u); }
                    // A place for something that others can do without: only if the host allows it with what is needed besides. It stays where it is if it is large enough.
                    case 26u: {
                        let size = multiply(state[b], c);
                        if (size > state[a + 1u]) {
                            release(a);
                            state[a] = 0u;
                            if (add(add(state[2], size), state[d]) <= state[e]) {
                                can_fail = state[4] >= state[e];
                                place(a, size);
                                can_fail = false;
                            }
                        }
                    }
                    // One number if another is at most a third, and otherwise zero.
                    case 27u: { state[a] = select(0u, state[d], state[b] <= state[c]); }
                    // Whether an odd number of the four digits of a number is not zero.
                    case 30u: {
                        var those = state[b] | (state[b] >> 4u);
                        those |= those >> 2u;
                        those |= those >> 1u;
                        state[a] = countOneBits(those & 0x01010101u) & 1u;
                    }
                    // A place for rows of which nobody knows how many there will be: for all of so many, or for as many as there is room for
                    // next to each other. This column has c words for each, and together with those that get a place after it for the same rows d.
                    case 31u: {
                        can_fail = true;
                        is_spare = true;
                        var widest = 0u;
                        var begins_at = 0u;
                        for (var k = 0u; k <= held; k++) {
                            var ends_at = state[4];
                            if (k < held) { ends_at = PLACES[FIRST + 3u * k + 1u]; }
                            widest = max(widest, ends_at - begins_at);
                            if (k < held) { begins_at = PLACES[FIRST + 3u * k + 1u] + PLACES[FIRST + 3u * k + 2u]; }
                        }
                        // A column begins at a multiple of four words, so up to three of them are lost with each.
                        place(a, multiply(min(state[b], (widest - min(widest, 4u * d)) / d), c));
                        state[{{GpuState.Spare}}] += rounded(state[a + 1u]);
                        can_fail = false;
                        is_spare = false;
                    }
                    // Rows, if the column has fewer words than so many others need.
                    case 32u: { if (multiply(state[b], c) > state[d + 1u]) { state[a] = state[e]; } }
                    // A column that gets room for exactly so many rows. If its content is not made again, it had more and gives that back.
                    case 33u: {
                        let size = multiply(state[b], c);
                        let had = state[a + 1u];
                        state[{{GpuState.Spare}}] -= min(state[{{GpuState.Spare}}], rounded(had));
                        if (state[d] != 0u || size == 0u) {
                            release(a);
                            place(a, size);
                        } else if (size < had) {
                            state[2] -= rounded(had) - rounded(size);
                            PLACES[find(a) + 2u] = rounded(size);
                            state[a + 1u] = size;
                        }
                        state[3] = max(state[3], state[2] - min(state[2], state[{{GpuState.Spare}}]));
                    }
                    // A place inside another one.
                    case 28u: { state[a] = state[b] + state[c] * d; }
                    // Rows and the next power of two, if there have been about as many rounds as take as long. A round takes as long as
                    // eight thousand rows.
                    case 23u: {
                        let is_due = state[d] >= max(16u, state[c] >> 13u);
                        state[a] = select(0u, state[c], is_due);
                        state[b] = select(0u, 1u << (32u - countLeadingZeros(max(state[c], 1u) - 1u)), is_due);
                    }
                    // Leaves out some steps unless a number is more than zero.
                    case 24u: { if (state[a] == 0u) { next += 6u * b; } }
                    // The same as 17 for so many places for each row, whose number is only ever doubled.
                    case 25u: {
                        let had = state[b + 1u];
                        let needs = multiply(state[c], d);
                        if (had == 0u || needs > had) {
                            var words = select(had, 64u * d, had == 0u);
                            while (words < needs) { words = add(words, words); }
                            place(a, words);
                        }
                    }
                    case 13u: {
                        state[a] = heap[state[b] + c];
                        heap[state[b] + c] = 0u;
                    }
                    default: { }
                }
            }
        }

        @compute @workgroup_size(64)
        fn main(@builtin(local_invocation_index) member: u32) {
            // A round has nothing to do after one that had not either. The first word says whether that is so, and how many there are.
            let begins = script[0];
            let is_needed = (begins & 1u) == 0u || state[1] < 2u;
            if (is_needed) {
                let words = min(begins >> 1u, near_words);
                for (var i = member; i < words; i += 64u) { orders[i] = script[i]; }
                if (member == 0u) { held = state[5]; }
                {{(places > 0 ? "let end = 3u * state[5];\n        let first = state[8];\n        for (var i = member; i < end; i += 64u) { list[i] = state[first + i]; }" : "")}}
            }
            workgroupBarrier();
            if (is_needed && member == 0u) {
                prepare();
                state[5] = held;
            }
            workgroupBarrier();
            {{(places > 0 ? "if (is_needed) {\n        let end = 3u * held;\n        let first = state[8];\n        for (var i = member; i < end; i += 64u) { state[first + i] = list[i]; }\n    }" : "")}}
        }
        """.Replace("PLACES[", places > 0 ? "list[" : "state[").Replace("FIRST", places > 0 ? "0u" : "state[8]");

    /// <summary>How many places most programs have at most, and how many fit near by in all. Every device has 16 KiB for a group.</summary>
    const int FewPlaces = 128, MostPlaces = 960;

    public static readonly string Prepare = Preparing(FewPlaces, 384);

    /// <summary>The same for longer lists, and for some that may not fit near by.</summary>
    static readonly string PrepareMore = Preparing(MostPlaces, 1024), PrepareAny = Preparing(0, 1024);

    /// <summary>The kernel for preparations with at most so many places.</summary>
    public static string PrepareFor(int places) => places <= FewPlaces ? Prepare : places <= MostPlaces ? PrepareMore : PrepareAny;

    const string Narrow = """
        alias T = u32;
        fn plus(a: T, b: T) -> T { return select(a + b, 0xffffffffu, a + b < a); }
        fn load(place: u32, row: u32) -> T { return heap[place + row]; }
        fn store(place: u32, row: u32, value: T) { heap[place + row] = value; }

        """;

    const string Wide = """
        alias T = vec2<u32>;
        fn plus(a: T, b: T) -> T { return vec2<u32>(a.x + b.x, a.y + b.y + select(0u, 1u, a.x + b.x < a.x)); }
        fn load(place: u32, row: u32) -> T { return vec2<u32>(heap[place + 2u * row], heap[place + 2u * row + 1u]); }
        fn store(place: u32, row: u32, value: T) {
            heap[place + 2u * row] = value.x;
            heap[place + 2u * row + 1u] = value.y;
        }

        """;

    // Rows, input, order, result, totals of whole groups, whether to write the total after the last row.
    static string Total(string type, bool isReduce) => Common + type + $$"""
        var<workgroup> sums: array<T, 256>;

        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let group = id.y * 32768u + id.x;
            let rows = at(0u);
            let source = at(1u);
            let first = group * 1024u + member * 4u;
            var own: array<T, 4>;
            var sum = T();
            for (var i = 0u; i < 4u; i++) {
                let row = first + i;
                if (row >= rows) { break; }
                if (script[2] == 0u) { own[i] = load(source, row); } else { own[i] = load(source, heap[at(2u) + row]); }
                sum = plus(sum, own[i]);
            }
            sums[member] = sum;
            workgroupBarrier();
            for (var bit = 0u; bit < 8u; bit++) {
                if (((member >> bit) & 1u) != 0u) { sums[member] = plus(sums[((member >> bit) << bit) - 1u], sums[member]); }
                workgroupBarrier();
            }
            {{(isReduce
                ? "if (member == 255u) { store(at(3u), group, sums[255]); }"
                : """
                  var base = T();
                  if (rows > 1024u) { base = load(at(4u), group); }
                  if (member == 255u && script[5] != 0u && group == (max(rows, 1u) - 1u) / 1024u) { store(at(3u), rows, plus(base, sums[255])); }
                  if (member != 0u) { base = plus(base, sums[member - 1u]); }
                  let target_ = at(3u);
                  for (var i = 0u; i < 4u; i++) {
                      let row = first + i;
                      if (row >= rows) { break; }
                      store(target_, row, base);
                      base = plus(base, own[i]);
                  }
                  """)}}
        }
        """;

    public static readonly string ReduceNarrow = Total(Narrow, true);
    public static readonly string ReduceBits = Total(Narrow.Replace("return heap[place + row];", "return countOneBits(heap[place + row]);"), true);
    /// <summary>The same for an amount that is worked out from <c>place + row</c>.</summary>
    public static string ReduceOf(string amount) => Total(Narrow.Replace("return heap[place + row];", $"return {amount};"), true);

    public static readonly string ReduceWide = Total(Wide, true);
    public static readonly string TotalNarrow = Total(Narrow, false);
    public static readonly string TotalWide = Total(Wide, false);

    /// <summary>
    /// Compares two rows word by word. The words are at the end of the script, and after them what is said of each, as in <see cref="Parallel.Sort"/>: first which bits
    /// are turned around in it, and then which half of a column with 64 bits it is, or 0.
    /// </summary>
    const string Compare = """
        fn compare(first: u32, a: u32, b: u32) -> i32 { return compareFrom(1u, first, a, b); }

        fn compareFrom(start: u32, first: u32, a: u32, b: u32) -> i32 {
            let words = script[first];
            for (var i = start; i <= words; i++) {
                let turn = script[first + words + i];
                let side = script[first + 2u * words + i];
                let word = at(first + i) + (side >> 1u);
                let x = heap[word + (a << min(side, 1u))] ^ turn;
                let y = heap[word + (b << min(side, 1u))] ^ turn;
                if (x != y) { return select(1i, -1i, x < y); }
            }
            return 0i;
        }

        // How many times runs are merged. Which column to begin in depends on it, so that the result ends in the first.
        fn merges(rows: u32) -> u32 {
            if (rows <= 1024u) { return 0u; }
            return 32u - countLeadingZeros((rows - 1u) / 1024u);
        }

        """;

    // Memory far from the kernel is the slow part of a sort. So 1024 rows at a time are brought near, with their first
    // word, and each of 256 threads finds the 4 of them that it writes.

    // All of a row's words are one long number, in which each word has only as many bits as its values need above the least of them.
    // They are sorted by its last 32 bits first, then by those before them, and so on.

    /// <summary>
    /// How many words what is known of so many of them takes: the least of each and the largest, whose bits are turned around, whether rows are
    /// in order, whether there is another part to sort by, and whether to look at all rows for that.
    /// </summary>
    public static int WordsOfRanges(int words) => 2 * words + 3;

    // Rows, ranges, how many bits digits have, how many words, words and what is said of them. Some rows show whether it is worth it to find what is known of all: if they
    // are in order, or if digits need fewer passes then. If not, words are taken to need all of their bits.
    public static readonly string SortSample = Common + """
        const most = 32u;
        var<workgroup> lows: array<atomic<u32>, most>;
        var<workgroup> highs: array<atomic<u32>, most>;
        var<workgroup> differences: array<atomic<u32>, most>;
        var<workgroup> isUnsorted: atomic<u32>;
        fn sizeOf(i: u32) -> u32 { return 32u - countLeadingZeros(atomicLoad(&highs[i]) - ~atomicLoad(&lows[i])); }

        @compute @workgroup_size(256)
        fn main(@builtin(local_invocation_index) member: u32) {
            let rows = at(0u);
            let count = script[3];
            let row = rows / 256u * member + (rows % 256u) * member / 256u;
            let next = max(rows / 256u * (member + 1u) + (rows % 256u) * (member + 1u) / 256u, 1u) - 1u;
            var isSame = true;
            for (var i = 0u; i < min(count, most); i++) {
                let turn = script[4u + count + i];
                let side = script[4u + 2u * count + i];
                let column = at(4u + i) + (side >> 1u);
                let word = heap[column + (row << min(side, 1u))] ^ turn;
                let after = heap[column + (next << min(side, 1u))] ^ turn;
                let first = heap[column] ^ turn;
                atomicMax(&lows[i], ~min(word, after));
                atomicMax(&highs[i], max(word, after));
                atomicOr(&differences[i], (word ^ first) | (after ^ first));
                if (isSame && word != after) {
                    isSame = false;
                    if (after < word) { atomicStore(&isUnsorted, 1u); }
                }
            }
            workgroupBarrier();
            if (member != 0u) { return; }
            var isWorth = atomicLoad(&isUnsorted) == 0u || count > most;
            if (!isWorth) {
                var bits = 0u;
                var passes = 0u;
                for (var i = 0u; i < count; i++) {
                    bits += sizeOf(i);
                    for (var shift = 0u; shift < 32u; shift += script[2]) {
                        if (((atomicLoad(&differences[i]) >> shift) & ((1u << script[2]) - 1u)) != 0u) { passes++; }
                    }
                }
                isWorth = (bits + script[2] - 1u) / script[2] < passes;
            }
            for (var i = 0u; i < 2u * count; i++) { heap[at(1u) + i] = select(0u, 0xffffffffu, isWorth); }
            heap[at(1u) + 2u * count] = select(0u, 0xffffffffu, isWorth);
            heap[at(1u) + 2u * count + 2u] = select(0u, 1u, isWorth);
        }
        """;

    // Rows, ranges, how many words, words and what is said of them. Before it, all bits of the ranges are set, or none if it is not worth it to look. Whether any row should
    // come before the one that is before it is only looked for until one is found.
    public static readonly string SortRange = (Common + """
        // Memory of a group begins as zero, so that the largest is found of both, the least with its bits turned around.
        var<workgroup> lows: array<atomic<u32>, 32>;
        var<workgroup> highs: array<atomic<u32>, 32>;
        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let first = (id.y * 32768u + id.x) * 4096u + member * 16u;
            let is_worth = atomicLoad(&heap[at(1u) + 2u * script[2] + 2u]) != 0u;
            let end = select(first, min(first + 16u, at(0u)), is_worth);
            for (var base = 0u; base < script[2]; base += 32u) {
                for (var i = base; i < min(base + 32u, script[2]); i++) {
                    if (first >= end) { break; }
                    var low = 0u;
                    var high = 0u;
                    let side = script[3u + 2u * script[2] + i];
                    let column = at(3u + i) + (side >> 1u);
                    for (var row = first; row < end; row++) {
                        let word = atomicLoad(&heap[column + (row << min(side, 1u))]) ^ script[3u + script[2] + i];
                        low = max(low, ~word);
                        high = max(high, word);
                    }
                    atomicMax(&lows[i - base], low);
                    atomicMax(&highs[i - base], high);
                }
                workgroupBarrier();
                if (member < 32u && base + member < script[2]) {
                    let range = at(1u) + 2u * (base + member);
                    atomicMin(&heap[range], ~atomicLoad(&lows[member]));
                    atomicMin(&heap[range + 1u], ~atomicLoad(&highs[member]));
                    atomicStore(&lows[member], 0u);
                    atomicStore(&highs[member], 0u);
                }
                workgroupBarrier();
            }
            let sorted = at(1u) + 2u * script[2];
            for (var row = max(first, 1u); row < end; row++) {
                if (atomicLoad(&heap[sorted]) == 0u) { break; }
                for (var i = 0u; i < script[2]; i++) {
                    let turn = script[3u + script[2] + i];
                    let side = script[3u + 2u * script[2] + i];
                    let column = at(3u + i) + (side >> 1u);
                    let before = atomicLoad(&heap[column + ((row - 1u) << min(side, 1u))]) ^ turn;
                    let word = atomicLoad(&heap[column + (row << min(side, 1u))]) ^ turn;
                    if (word < before) { atomicStore(&heap[sorted], 0u); }
                    if (word != before) { break; }
                }
            }
        }
        """).Replace("heap: array<u32>", "heap: array<atomic<u32>>");

    // Rows, order, keys, differences, which 32 bits from the end, ranges, how many words, words and what is said of them. Makes the next key of each row, finds the bits in
    // which keys differ, and says whether there is another part. At first a row is where its number says.
    public static readonly string SortKey = (Common + """
        var<workgroup> differences: atomic<u32>;
        fn sizeOf(i: u32) -> u32 {
            let range = at(5u) + 2u * i;
            return 32u - countLeadingZeros(~atomicLoad(&heap[range + 1u]) - atomicLoad(&heap[range]));
        }

        // The same 32 bits of several rows. What is known of each word is read once for all of them.
        fn partsOf(rows: array<u32, 5>, part: u32) -> array<u32, 5> {
            var keys: array<u32, 5>;
            var place = 0u;
            for (var i = script[6]; i > 0u && place < part + 32u; i--) {
                let size = sizeOf(i - 1u);
                if (size != 0u && place + size > part) {
                    let turn = script[6u + script[6] + i];
                    let side = script[6u + 2u * script[6] + i];
                    let column = at(6u + i) + (side >> 1u);
                    let low = atomicLoad(&heap[at(5u) + 2u * (i - 1u)]);
                    let left = max(place, part) - part;
                    let right = max(place, part) - place;
                    for (var k = 0u; k < 5u; k++) { keys[k] |= (((atomicLoad(&heap[column + (rows[k] << min(side, 1u))]) ^ turn) - low) << left) >> right; }
                }
                place += size;
            }
            return keys;
        }
        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            var size = 0u;
            for (var i = 0u; i < script[6]; i++) { size += sizeOf(i); }
            let part = 32u * script[4];
            let first = (id.y * 32768u + id.x) * 1024u + member * 4u;


            // The last is the first row of all, which the others are compared with.
            let count = min(max(at(0u), first) - first, 4u);
            var sources: array<u32, 5>;
            for (var i = 0u; i < count; i++) {
                sources[i] = first + i;
                if (script[4] != 0u) { sources[i] = atomicLoad(&heap[at(1u) + first + i]); }
            }
            let keys = partsOf(sources, part);
            var own = 0u;
            for (var i = 0u; i < count; i++) {
                atomicStore(&heap[at(2u) + first + i], keys[i]);
                own |= keys[i] ^ keys[4];
            }
            if (own != 0u) { atomicOr(&differences, own); }
            workgroupBarrier();
            if (member == 0u) { atomicOr(&heap[at(3u)], atomicLoad(&differences)); }
            if (first == 0u) { atomicStore(&heap[at(5u) + 2u * script[6] + 1u], select(0u, 1u, size > part + 32u)); }
        }
        """).Replace("heap: array<u32>", "heap: array<atomic<u32>>");

    // Rows, keys, counts, shift. How many rows of each block have each digit, the blocks of one digit together.
    public static readonly string SortCount = Common + """
        var<workgroup> digits: array<atomic<u32>, 16>;
        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let block = id.y * 32768u + id.x;
            let rows = at(0u);
            for (var i = 0u; i < 4u; i++) {
                let row = block * 1024u + member * 4u + i;
                if (row < rows) { atomicAdd(&digits[(heap[at(1u) + row] >> script[3]) & 15u], 1u); }
            }
            workgroupBarrier();
            if (member < 16u) { heap[at(2u) + member * ((rows + 1023u) / 1024u) + block] = atomicLoad(&digits[member]); }
        }
        """;

    // Rows, keys, order, starts, new keys, new order, shift. Rows with one digit stay in order, because each thread's rows
    // are counted before those of the threads after it.
    public static readonly string SortScatter = Common + """
        // For each digit and thread how many of the block's rows come before, two numbers to a word.
        var<workgroup> places: array<atomic<u32>, 2048>;
        var<workgroup> sums: array<u32, 256>;
        var<workgroup> firsts: array<u32, 16>;
        fn count_of(place: u32) -> u32 { return (atomicLoad(&places[place / 2u]) >> (16u * (place & 1u))) & 0xffffu; }

        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let block = id.y * 32768u + id.x;
            let rows = at(0u);
            let first = block * 1024u + member * 4u;
            var keys: array<u32, 4>;
            var digits: array<u32, 4>;
            for (var i = 0u; i < 4u; i++) {
                if (first + i >= rows) { break; }
                keys[i] = heap[at(1u) + first + i];
                digits[i] = (keys[i] >> script[6]) & 15u;
                let place = digits[i] * 256u + member;
                atomicAdd(&places[place / 2u], 1u << (16u * (place & 1u)));
            }
            workgroupBarrier();

            // The total before each place, 16 places to a thread.
            var own: array<u32, 16>;
            var sum = 0u;
            for (var i = 0u; i < 16u; i++) {
                own[i] = count_of(member * 16u + i);
                sum += own[i];
            }
            sums[member] = sum;
            for (var step = 1u; step < 256u; step *= 2u) {
                workgroupBarrier();
                let isRight = (member & step) != 0u;
                var left = 0u;
                if (isRight) { left = sums[(member & ~(step - 1u)) - 1u]; }
                workgroupBarrier();
                if (isRight) { sums[member] += left; }
            }
            workgroupBarrier();
            var before = 0u;
            if (member > 0u) { before = sums[member - 1u]; }
            if ((member & 15u) == 0u) { firsts[member / 16u] = before; }
            for (var i = 0u; i < 16u; i += 2u) {
                atomicStore(&places[member * 8u + i / 2u], before | ((before + own[i]) << 16u));
                before += own[i] + own[i + 1u];
            }
            workgroupBarrier();

            let blocks = (rows + 1023u) / 1024u;
            for (var i = 0u; i < 4u; i++) {
                if (first + i >= rows) { break; }
                var place = count_of(digits[i] * 256u + member) - firsts[digits[i]] + heap[at(3u) + digits[i] * blocks + block];
                for (var j = 0u; j < i; j++) { place += select(0u, 1u, digits[j] == digits[i]); }
                heap[at(4u) + place] = keys[i];
                heap[at(5u) + place] = heap[at(2u) + first + i];
            }
        }
        """;

    // Rows, keys, counts, shift. The same for digits of 8 bits.
    static readonly string SortCountWide = Common + """
        var<workgroup> digits: array<atomic<u32>, 256>;
        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let block = id.y * 32768u + id.x;
            let rows = at(0u);
            for (var i = 0u; i < 16u; i++) {
                let row = block * 4096u + i * 256u + member;
                if (row < rows) { atomicAdd(&digits[(heap[at(1u) + row] >> script[3]) & 255u], 1u); }
            }
            workgroupBarrier();
            heap[at(2u) + member * ((rows + 4095u) / 4096u) + block] = atomicLoad(&digits[member]);
        }
        """;

    // Rows, keys, order, starts, new keys, new order, shift. The threads of a subgroup find out together which of them have the same digit,
    // so each digit is counted once for all of them. The rows of a subgroup are those after another one's.
    static readonly string SortScatterWide = Subgroups + Common + """
        // For each subgroup and digit how many rows there are, and then how many come before those, two numbers to a word. The smallest
        // subgroups have eight threads.
        var<workgroup> counts: array<atomic<u32>, 4096>;

        @compute @workgroup_size(256)
        fn main(
            @builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32, @builtin(subgroup_invocation_id) lane: u32,
            @builtin(subgroup_size) lanes: u32, @builtin(subgroup_id) subgroup: u32) {
            let block = id.y * 32768u + id.x;
            let rows = at(0u);
            let first = block * 4096u + subgroup * 16u * lanes + lane;
            let there = subgroupBallot(true);
            let before = vec4<u32>(0u, 1u, 2u, 3u) * 32u;
            let lower = select(select(vec4<u32>(0u), (vec4<u32>(1u) << vec4<u32>(lane & 31u)) - 1u, vec4<u32>(lane / 32u) == vec4<u32>(0u, 1u, 2u, 3u)), vec4<u32>(0xffffffffu), before + 32u <= vec4<u32>(lane));
            var keys: array<u32, 16>;
            var places: array<u32, 16>;
            for (var i = 0u; i < 16u; i++) {
                // What is missing gets the highest key. It comes last then, and is not written.
                let row = first + i * lanes;
                keys[i] = 0xffffffffu;
                if (row < rows) { keys[i] = heap[at(1u) + row]; }
                let digit = (keys[i] >> script[6]) & 255u;
                var same = there;
                for (var bit = 0u; bit < 8u; bit++) {
                    let isSet = ((digit >> bit) & 1u) != 0u;
                    let those = subgroupBallot(isSet);
                    same &= select(~those, those, isSet);
                }
                let bits = countOneBits(same);
                let own = countOneBits(same & lower);
                let leader = select(select(select(96u + firstTrailingBit(same.w), 64u + firstTrailingBit(same.z), same.z != 0u), 32u + firstTrailingBit(same.y), same.y != 0u), firstTrailingBit(same.x), same.x != 0u);
                var counted = 0u;
                if (lane == leader) {
                    let place = subgroup * 256u + digit;
                    counted = (atomicAdd(&counts[place / 2u], (bits.x + bits.y + bits.z + bits.w) << (16u * (place & 1u))) >> (16u * (place & 1u))) & 0xffffu;
                }
                places[i] = subgroupShuffle(counted, leader) + own.x + own.y + own.z + own.w;
            }
            workgroupBarrier();
            if (member < 128u) {
                var sums = vec2<u32>(0u);
                for (var i = 0u; i < 256u / lanes; i++) {
                    let place = i * 128u + member;
                    let both = atomicLoad(&counts[place]);
                    atomicStore(&counts[place], sums.x | (sums.y << 16u));
                    sums += vec2<u32>(both & 0xffffu, both >> 16u);
                }
            }
            workgroupBarrier();
            let blocks = (rows + 4095u) / 4096u;
            for (var i = 0u; i < 16u; i++) {
                let row = first + i * lanes;
                if (row >= rows) { break; }
                let digit = (keys[i] >> script[6]) & 255u;
                let counted = subgroup * 256u + digit;
                let place = places[i] + ((atomicLoad(&counts[counted / 2u]) >> (16u * (counted & 1u))) & 0xffffu) + heap[at(3u) + digit * blocks + block];
                heap[at(4u) + place] = keys[i];
                heap[at(5u) + place] = heap[at(2u) + row];
            }
        }
        """;

    // Onesweep (Adinets and Merrill, 2022): keys that carry one word of value are sorted by a digit of eight bits in one pass, in which a
    // workgroup takes a tile of 4,096 rows, ranks its keys with the threads of each subgroup together, as their warp-level multisplit does,
    // and learns from the tiles before it how many of each digit they have. It looks a few times, and then counts such a tile itself, since
    // nothing says that another workgroup goes on. The tile's keys are put in their new order in workgroup memory first, so that they are
    // stored near each other, as Gridwise's sort does. It takes subgroups and about 20 KiB of workgroup memory.

    // Keys that are one column need no kernel to make them: a row's key is its word less the least one, and at first a row is where
    // its number says. The first pass reads the column instead, and counting finds which digits differ.

    // Rows, keys or else the column, a number whose set bits say which bits of the keys differ, whether they are one column, ranges, which bits are turned around in it.
    // Counts of each digit of all four passes, added to what workgroups say, which is zero at first. The heap is bound plain: reading
    // a heap that is bound atomic is an interlocked operation through D3D12, 4.4 ms for 16 million keys on an RTX 4070 SUPER
    // against 0.19 ms through Vulkan.
    public static readonly string SweepCount = Counting(CountedRows);

    /// <summary>
    /// The same for chips with subgroups of up to 64 threads. AMD's chip in a processor takes 1.75 ms so for 10 million rows and 2.04 with groups of a quarter as many, each of which adds all its counts to
    /// those of all. NVIDIA's cards take longer with larger groups where there are few rows, because few groups are there then.
    /// </summary>
    public static readonly string SweepCountWide = Counting(CountedRowsWide);

    const int CountedRows = 4096, CountedRowsWide = 16384;

    /// <param name="rows">How many rows each group counts.</param>
    static string Counting(int rows) => Common + """
        @group(1) @binding(0) var<storage, read_write> spine: array<atomic<u32>>;
        var<workgroup> four: array<atomic<u32>, 1024>;
        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let first = (id.y * 32768u + id.x) * COUNTED;
            var rows = at(0u);
            var low = 0u;
            var wanted = 0u;
            if (script[3] == 0u) {
                for (var p = 0u; p < 4u; p++) { wanted |= select(0u, 1u << p, ((at(2u) >> (8u * p)) & 255u) != 0u); }
            } else {
                // A column's keys have no more bits than its range.
                low = heap[at(4u)];
                let size = 32u - countLeadingZeros(~heap[at(4u) + 1u] - low);
                wanted = (1u << ((size + 7u) / 8u)) - 1u;

                // Rows that are in order already are not sorted by any digit.
                if (heap[at(4u) + 2u] != 0u) { rows = 0u; }
            }
            let keys = at(1u);
            for (var row = first + member; row < min(first + COUNTED, rows); row += 256u) {
                let key = (heap[keys + row] ^ script[5]) - low;
                for (var p = 0u; p < 4u; p++) {
                    if (((wanted >> p) & 1u) != 0u) { atomicAdd(&four[256u * p + ((key >> (8u * p)) & 255u)], 1u); }
                }
            }
            workgroupBarrier();
            for (var i = member; i < 1024u; i += 256u) {
                let count = atomicLoad(&four[i]);
                if (count != 0u) { atomicAdd(&spine[i], count); }
            }
        }
        """.Replace("COUNTED", $"{rows}u");

    // One, counts, a number whose set bits say which bits of the keys differ, whether to find that here, rows. Where each digit of
    // each pass begins, from the counts that workgroups said. A digit differs if rows were counted and they do not all have the same.
    public static readonly string SweepStarts = Common + """
        @group(1) @binding(0) var<storage, read_write> spine: array<atomic<u32>>;
        var<workgroup> sums: array<vec4<u32>, 256>;
        var<workgroup> most: array<atomic<u32>, 4>;
        var<workgroup> differs: atomic<u32>;
        @compute @workgroup_size(256)
        fn main(@builtin(local_invocation_index) member: u32) {
            // One component for each pass. A thread for each digit, since reading one count after another takes as long as sorting by a digit.
            var own: vec4<u32>;
            for (var p = 0u; p < 4u; p++) {
                own[p] = atomicLoad(&spine[256u * p + member]);
                atomicMax(&most[p], own[p]);
            }
            sums[member] = own;
            workgroupBarrier();
            for (var bit = 0u; bit < 8u; bit++) {
                if (((member >> bit) & 1u) != 0u) { sums[member] += sums[((member >> bit) << bit) - 1u]; }
                workgroupBarrier();
            }
            let before = sums[member] - own;
            for (var p = 0u; p < 4u; p++) { heap[at(1u) + 256u * p + member] = before[p]; }
            if (member < 4u) {
                let sum = sums[255][member];
                if (sum == at(4u) && atomicLoad(&most[member]) < sum) { atomicOr(&differs, 255u << (8u * member)); }
            }
            workgroupBarrier();
            if (member == 0u && script[3] != 0u) { heap[at(2u)] = atomicLoad(&differs); }
        }
        """;

    // Rows, keys, order, starts, new keys, new order, shift, a number whose set bits say which bits of the keys differ, the column,
    // ranges, whether the keys are that column, how many bits a count has, which bits are turned around in the column, and one whose rows move with the keys, or 0
    // for the numbers of the rows. Workgroups say a ticket for each pass, then 256 words for each tile.
    // Above its count a word says of what it is: of its tile, or of its tile and all before it, and of the how manieth pass. A later pass says more,
    // so what is left of one before it is as if nothing had been said, and nothing has to be cleared in between.
    public static readonly string SweepScatter = Sweeping(false);

    /// <summary>
    /// The same for chips with subgroups of up to 64 threads. Such a chip has no way to read what each thread wants from another one's registers
    /// (subgroupShuffle) but a loop over all of them, so that goes through memory of the group. Keys are read ahead of that, and loops are written out,
    /// whose arrays then stay in registers. On AMD's chip a digit of 262,144 rows takes 0.29 ms and not 0.70. On NVIDIA, where a shuffle is one step,
    /// the first two take 10 to 15 % longer and the last 22 %.
    /// </summary>
    public static readonly string SweepScatterWide = WrittenOut(Sweeping(true));

    /// <summary>A kernel whose loops over the sixteen rows of a thread are written out.</summary>
    static string WrittenOut(string kernel)
    {
        const string Loop = "for (var i = 0u; i < 16u; i++) {", Leaves = "if (place >= present) { break; }";
        for (var at = kernel.IndexOf(Loop, StringComparison.Ordinal); at >= 0; at = kernel.IndexOf(Loop, at, StringComparison.Ordinal))
        {
            var (first, end) = (at + Loop.Length, at + Loop.Length);
            for (var depth = 1; depth > 0; end++) depth += kernel[end] switch { '{' => 1, '}' => -1, _ => 0 };
            var body = kernel[first..(end - 1)];
            if (body.Contains(Leaves, StringComparison.Ordinal)) body = body.Replace(Leaves, "if (place < present) {") + "}";
            var all = string.Concat(Enumerable.Range(0, 16).Select(row => $"{{{System.Text.RegularExpressions.Regex.Replace(body, @"\bi\b", $"{row}u")}}}\n"));
            kernel = kernel[..at] + all + kernel[end..];
            at += all.Length;
        }

        return kernel;
    }

    static string Sweeping(bool isWide) => Subgroups + Common + $$"""
        @group(1) @binding(0) var<storage, read_write> spine: array<atomic<u32>>;
        // While keys are ranked: 256 digits for each of at most 32 subgroups, two counts to a word, since a tile has no more rows than 16 bits count and the smallest subgroups have
        // eight threads. Where they have at least 16, each count has a word. Then the tile's keys, and then its values, in their new order.
        var<workgroup> shared_: array<atomic<u32>, 4096>;
        var<workgroup> parts: array<u32, 32>;
        var<workgroup> found: array<atomic<u32>, 256>;
        var<workgroup> starts: array<u32, 256>;
        var<workgroup> goes: array<u32, 256>;
        var<workgroup> need: atomic<u32>;
        var<workgroup> missing: u32;
        var<workgroup> tile_: u32;
        {{(isWide ? "var<workgroup> isFull: u32;" : "")}}
        {{(isWide ? "var<workgroup> handed: array<u32, 512>;" : "")}}

        // Threads of a subgroup, a bit for each.
        {{(isWide
            ? """
              alias Threads = vec2<u32>;
              fn threads(is_one: bool) -> Threads { return subgroupBallot(is_one).xy; }
              fn number(mask: Threads) -> u32 { return countOneBits(mask.x) + countOneBits(mask.y); }
              fn below(mask: Threads, lane: u32) -> u32 {
                  let low = (1u << (lane & 31u)) - 1u;
                  if (lane > 31u) { return countOneBits(mask.x) + countOneBits(mask.y & low); }
                  return countOneBits(mask.x & low);
              }
              fn highest(mask: Threads, lane: u32) -> u32 {
                  return select(select(lane, firstLeadingBit(mask.x), mask.x != 0u), 32u + firstLeadingBit(mask.y), mask.y != 0u);
              }
              """
            : """
              alias Threads = vec4<u32>;
              fn threads(is_one: bool) -> Threads { return subgroupBallot(is_one); }
              fn number(mask: Threads) -> u32 {
                  let all = countOneBits(mask);
                  return all.x + all.y + all.z + all.w;
              }
              fn below(mask: Threads, lane: u32) -> u32 {
                  let word = lane >> 5u;
                  var low = vec4<u32>(select(0u, 0xffffffffu, word > 0u), select(0u, 0xffffffffu, word > 1u), select(0u, 0xffffffffu, word > 2u), 0u);
                  low[word] = (1u << (lane & 31u)) - 1u;
                  return number(mask & low);
              }
              fn highest(mask: Threads, lane: u32) -> u32 {
                  if (mask.w != 0u) { return 96u + firstLeadingBit(mask.w); }
                  if (mask.z != 0u) { return 64u + firstLeadingBit(mask.z); }
                  if (mask.y != 0u) { return 32u + firstLeadingBit(mask.y); }
                  if (mask.x != 0u) { return firstLeadingBit(mask.x); }
                  return lane;
              }
              """)}}

        fn counted(digits: u32, digit: u32) -> u32 {
            {{(isWide ? "return atomicLoad(&shared_[digits + digit]);" : "return (atomicLoad(&shared_[digits + (digit >> 1u)]) >> (16u * (digit & 1u))) & 0xffffu;")}}
        }

        // Whether this is the first pass over keys that are one column, which reads them there, and where a row is where it says.
        var<private> isFirst: bool;
        var<private> low: u32;

        var<private> keysAt: u32;

        fn keyOf(row: u32) -> u32 {
            if (isFirst) { return (heap[keysAt + row] ^ script[12]) - low; }
            return heap[keysAt + row];
        }

        @compute @workgroup_size(256)
        fn main(
            @builtin(local_invocation_index) member: u32, @builtin(subgroup_invocation_id) lane: u32, @builtin(subgroup_size) lanes: u32,
            @builtin(subgroup_id) subgroup: u32) {
            let shift = script[6];

            // After each pass before this one keys and order are where the other ones were.
            var turns = 0u;
            for (var s = 0u; s < shift; s += 8u) { if (((at(7u) >> s) & 255u) != 0u) { turns++; } }
            let is_odd = (turns & 1u) != 0u;

            // Nobody asks for the keys after the last pass, only for the order.
            let is_last = shift == 24u || (at(7u) >> (shift + 8u)) == 0u;
            let bits = script[11];
            let turn = select(turns, 0u, bits == 30u);
            let one_tile = (2u * turn + 1u) << bits;
            let all_before = (2u * turn + 2u) << bits;
            if (member == 0u) { tile_ = atomicAdd(&spine[turn], 1u); }
            let tile = workgroupUniformLoad(&tile_);
            let rows = at(0u);
            isFirst = script[10] != 0u && turns == 0u;
            keysAt = at(select(1u, 4u, is_odd));
            if (isFirst) {
                keysAt = at(8u);
                low = heap[at(9u)];
            }
            {{(isWide
                ? "if (member == 0u) { isFull = select(0u, 1u, (tile + 1u) * 4096u <= rows); }\n            if (workgroupUniformLoad(&isFull) != 0u) {\n" + Tile(isWide, isFull: true) + "} else {\n" + Tile(isWide, isFull: false) + "}"
                : Tile(isWide, isFull: false))}}
        }
        """;

    /// <summary>What a workgroup does with its tile.</summary>
    /// <param name="isFull">
    /// Whether all rows of the tile are there. All tiles but the last are full, and not to ask that of each row takes a fifth to a third off the time of such chips: on AMD's the four
    /// passes over 10 million rows take 31 ms and not 45 through D3D12, and 41 and not 44 through Vulkan (2026-12-28).
    /// </param>
    static string Tile(bool isWide, bool isFull)
    {
        var there = isFull ? "" : "if (first + i * lanes < rows) ";
        return $$"""
            {{(isFull ? "let everyone = threads(true);" : "")}}
            let first = tile * 4096u + subgroup * 16u * lanes + lane;
            let own_digits = {{(isWide ? 256u : 128u)}}u * subgroup;
            for (var d = lane; d < {{(isWide ? 256u : 128u)}}u; d += lanes) { atomicStore(&shared_[own_digits + d], 0u); }
            workgroupBarrier();

            // Each key's place among the keys with its digit that its subgroup holds, in order.
            var keys: array<u32, 16>;
            var ranks: array<u32, 16>;
            {{(isWide ? $"for (var i = 0u; i < 16u; i++) {{ {there}{{ keys[i] = keyOf(first + i * lanes); }} }}" : "")}}
            for (var i = 0u; i < 16u; i++) {
                let row = first + i * lanes;
                {{(isFull ? "const is_there = true;" : "let is_there = row < rows;")}}
                {{(isWide ? "let key = keys[i];" : "var key = 0u;\n        if (is_there) { key = keyOf(row); }\n        keys[i] = key;")}}
                let digit = (key >> shift) & 255u;
                var mask = {{(isFull ? "everyone" : "threads(is_there)")}};
                for (var b = 0u; b < 8u; b++) {
                    let isSet = ((digit >> b) & 1u) != 0u;
                    let those = threads(isSet);
                    mask &= select(~those, those, isSet);
                }
                let peer = highest(mask, lane);
                var before = 0u;
                if (is_there && peer == lane) {
                    {{(isWide
                        ? "before = atomicAdd(&shared_[own_digits + digit], number(mask));"
                        : "let half = 16u * (digit & 1u);\n                    before = (atomicAdd(&shared_[own_digits + (digit >> 1u)], number(mask) << half) >> half) & 0xffffu;")}}
                }
                {{(isWide
                    ? """
                      // There are two places in turn, so that nobody writes where others still read.
                      let turn_ = 256u * (i & 1u);
                      if (peer == lane) { handed[turn_ + subgroup * lanes + lane] = before; }
                      workgroupBarrier();
                      ranks[i] = handed[turn_ + subgroup * lanes + peer] + below(mask, lane);
                      """
                    : """
                      ranks[i] = subgroupShuffle(before, peer) + below(mask, lane);
                      workgroupBarrier();
                      """)}}
            }

            // For each digit how many the subgroups ahead of each have, how many the tile has, and where it begins in the tile's order.
            var total = 0u;
            for (var s = 0u; s < 256u / lanes; s++) {
                {{(isWide
                    ? "let count = counted(256u * s, member);\n                atomicStore(&shared_[256u * s + member], total);"
                    : "// The thread of the other count of the word adds to it too. In whatever order, both halves come out right.\n                let count = counted(128u * s, member);\n                atomicAdd(&shared_[128u * s + (member >> 1u)], (total - count) << (16u * (member & 1u)));")}}
                total += count;
            }
            let inside = subgroupExclusiveAdd(total);
            let sum = subgroupAdd(total);
            if (lane == 0u) { parts[subgroup] = sum; }
            workgroupBarrier();
            var start = inside;
            for (var s = 0u; s < subgroup; s++) { start += parts[s]; }
            starts[member] = start;
            let own = 4u + 256u * tile + member;
            atomicMax(&spine[own], select(one_tile, all_before, tile == 0u) | total);

            // Each key's place in the tile's new order, the keys there, and what goes with them. All that comes before looking at what the tiles before
            // this one say, so that they have the time to say it: 10 million keys take 1.49 ms on an RTX 4070 SUPER, and 1.65 the other way around.
            workgroupBarrier();
            var places: array<u32, 16>;
            for (var i = 0u; i < 16u; i++) {
                let digit = (keys[i] >> shift) & 255u;
                places[i] = starts[digit] + counted(own_digits, digit) + ranks[i];
            }
            workgroupBarrier();
            for (var i = 0u; i < 16u; i++) {
                {{there}}{ atomicStore(&shared_[places[i]], keys[i]); }
            }
            let orderAt = at(select(2u, 5u, is_odd));
            var values: array<u32, 16>;
            for (var i = 0u; i < 16u; i++) {
                let row = first + i * lanes;
                values[i] = row;
                {{(isFull ? "" : "if (row < rows) ")}}{
                    if (!isFirst) { values[i] = heap[orderAt + row]; }
                    else if (script[13] != 0u) { values[i] = heap[at(13u) + row]; }
                }
            }

            var before = 0u;
            var looks_at = tile;
            loop {
                var spins = 0u;
                while (looks_at > 0u && spins < 512u) {
                    let word = atomicLoad(&spine[4u + 256u * (looks_at - 1u) + member]);
                    if (word < one_tile) {
                        spins++;
                        continue;
                    }
                    before += word & ((1u << bits) - 1u);
                    spins = 0u;
                    looks_at = select(looks_at - 1u, 0u, word >= all_before);
                }
                atomicMax(&need, looks_at);
                workgroupBarrier();
                if (member == 0u) {
                    missing = atomicLoad(&need);
                    atomicStore(&need, 0u);
                }
                let wanted = workgroupUniformLoad(&missing);
                if (wanted == 0u) { break; }

                // Nobody knows whether that workgroup ever goes on.
                atomicStore(&found[member], 0u);
                workgroupBarrier();
                for (var row = (wanted - 1u) * 4096u + member; row < min(wanted * 4096u, rows); row += 256u) {
                    atomicAdd(&found[(keyOf(row) >> shift) & 255u], 1u);
                }
                workgroupBarrier();
                atomicMax(&spine[4u + 256u * (wanted - 1u) + member], select(one_tile, all_before, wanted == 1u) | atomicLoad(&found[member]));
            }
            atomicMax(&spine[own], all_before | (before + total));
            goes[member] = heap[at(3u) + 256u * (shift >> 3u) + member] + before - start;
            workgroupBarrier();

            // The keys go from there to where they go in all.
            let newKeysAt = at(select(4u, 1u, is_odd));
            let newOrderAt = at(select(5u, 2u, is_odd));
            let present = min(4096u, rows - tile * 4096u);
            var digits: array<u32, 16>;
            for (var i = 0u; i < 16u; i++) {
                let place = member + 256u * i;
                {{(isFull ? "" : "if (place >= present) { break; }")}}
                let key = atomicLoad(&shared_[place]);
                digits[i] = (key >> shift) & 255u;
                if (!is_last) { heap[newKeysAt + goes[digits[i]] + place] = key; }
            }
            workgroupBarrier();
            for (var i = 0u; i < 16u; i++) {
                {{there}}{ atomicStore(&shared_[places[i]], values[i]); }
            }
            workgroupBarrier();
            for (var i = 0u; i < 16u; i++) {
                let place = member + 256u * i;
                {{(isFull ? "" : "if (place >= present) { break; }")}}
                heap[newOrderAt + goes[digits[i]] + place] = atomicLoad(&shared_[place]);
            }
            """;
    }

    /// <summary>What a kernel begins with that has the threads of a subgroup work together. Not every device lets it.</summary>
    public const string Subgroups = "enable subgroups;\n";

    /// <summary>In the place of a kernel of a program that the card cannot take, and that no run of it takes.</summary>
    public const string Unused = "@compute @workgroup_size(1) fn main() {}";

    /// <summary>A kernel that does nothing either, but that nobody has seen before if the number is a new one.</summary>
    public static string UnusedNew(uint number) => $"var<workgroup> held: u32;\n@compute @workgroup_size(1) fn main(@builtin(num_workgroups) groups: vec3<u32>) {{ held = groups.x ^ {number}u; if (held == 0u) {{ held = groups.y; }} }}";

    public static bool NeedsSubgroups(string kernel) => kernel.AsSpan().TrimStart().StartsWith(Subgroups, StringComparison.Ordinal);

    /// <summary>Kernels that sort by a digit.</summary>
    /// <param name="Bits">How many bits it has.</param>
    /// <param name="Rows">How many rows one workgroup has.</param>
    /// <param name="IsSwept">Whether a digit is sorted by in one pass, which then needs neither <paramref name="Count"/> nor totals.</param>
    public sealed record Digits(int Bits, int Rows, string Count, string Scatter, bool IsSwept = false)
    {
        /// <summary>What counts the digits of all passes at once, and how many rows one of its groups has.</summary>
        public string CountsAll { get; init; } = SweepCount;

        public int Counted { get; init; } = CountedRows;
    }

    /// <summary>What every device can do, and what those with subgroups can. Half as many passes then cost less than larger digits do.</summary>
    public static readonly Digits NarrowDigits = new(4, 1024, SortCount, SortScatter), WideDigits = new(8, 4096, SortCountWide, SortScatterWide),
        SweptDigits = new(8, 4096, SortCountWide, SweepScatter, IsSwept: true), SweptDigitsWide = SweptDigits with { Scatter = SweepScatterWide, CountsAll = SweepCountWide, Counted = CountedRowsWide };

    // Rows, result.
    public static readonly string Number = ForEach("heap[at(1u) + row] = row;");

    // Rows, order, spare, how many words, words and what is said of them.
    public static readonly string SortRuns = Common + Compare + """
        var<workgroup> words: array<u32, 1024>;
        var<workgroup> runs: array<u32, 2048>;

        fn isInOrder(first: u32, a: u32, b: u32) -> bool {
            if (words[a] != words[b]) { return words[a] < words[b]; }
            return compareFrom(2u, 3u, first + a, first + b) <= 0i;
        }

        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let rows = at(0u);
            let first = (id.y * 32768u + id.x) * 1024u;
            let count = select(0u, min(1024u, rows - first), first < rows);
            let start = member * 4u;
            var own: array<u32, 4>;
            for (var i = 0u; i < 4u; i++) {
                let row = start + i;
                if (row >= count) { break; }
                if (script[3] != 0u) { words[row] = heap[at(4u) + (script[4u + 2u * script[3]] >> 1u) + ((first + row) << min(script[4u + 2u * script[3]], 1u))] ^ script[4u + script[3]]; } else { words[row] = 0u; }
                var j = i;
                while (j > 0u) {
                    if (isInOrder(first, own[j - 1u], row)) { break; }
                    own[j] = own[j - 1u];
                    j--;
                }
                own[j] = row;
            }
            for (var i = 0u; i < 4u; i++) { runs[start + i] = own[i]; }
            workgroupBarrier();

            for (var round = 0u; round < 8u; round++) {
                let run = 4u << round;
                let source = (round & 1u) * 1024u;
                let result = 1024u - source;
                if (start < count) {
                    let left = start / run / 2u * run * 2u;
                    let right = min(left + run, count);
                    let end = min(right + run, count);
                    let done = start - left;
                    var low = select(0u, done - (end - right), done > end - right);
                    var high = min(done, right - left);
                    while (low < high) {
                        let middle = (low + high) / 2u;
                        if (isInOrder(first, runs[source + left + middle], runs[source + right + done - 1u - middle])) { low = middle + 1u; } else { high = middle; }
                    }
                    var a = left + low;
                    var b = right + done - low;
                    for (var i = start; i < min(start + 4u, end); i++) {
                        var takesLeft = a < right;
                        if (takesLeft && b < end) { takesLeft = isInOrder(first, runs[source + a], runs[source + b]); }
                        if (takesLeft) {
                            runs[result + i] = runs[source + a];
                            a++;
                        } else {
                            runs[result + i] = runs[source + b];
                            b++;
                        }
                    }
                }
                workgroupBarrier();
            }

            let order = select(at(1u), at(2u), (merges(rows) & 1u) != 0u);
            for (var i = start; i < min(start + 4u, count); i++) { heap[order + first + i] = first + runs[i]; }
        }
        """;

    // Rows, order, spare, which merge this is, how many words, words and what is said of them.
    public static readonly string SortMerge = Common + Compare + """
        var<workgroup> ends: array<u32, 2>;
        var<workgroup> words: array<u32, 1024>;
        var<workgroup> order: array<u32, 1024>;

        fn isInOrder(a: u32, b: u32) -> bool {
            if (words[a] != words[b]) { return words[a] < words[b]; }
            return compareFrom(2u, 4u, order[a], order[b]) <= 0i;
        }

        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let rows = at(0u);
            let first = (id.y * 32768u + id.x) * 1024u;
            let isUsed = first < rows;
            let run = 1024u << script[3];
            let isLastInOrder = ((merges(rows) - script[3]) & 1u) != 0u;
            let source = select(at(1u), at(2u), isLastInOrder);
            let result = select(at(2u), at(1u), isLastInOrder);
            let left = first / run / 2u * run * 2u;
            let right = min(left + run, rows);
            let end = min(right + run, rows);

            // How many of the rows before this block, and before the next one, came from the left.
            if (isUsed && member < 2u) {
                let done = min(first + member * 1024u, end) - left;
                var low = select(0u, done - (end - right), done > end - right);
                var high = min(done, right - left);
                while (low < high) {
                    let middle = (low + high) / 2u;
                    if (compare(4u, heap[source + left + middle], heap[source + right + done - 1u - middle]) <= 0i) { low = middle + 1u; } else { high = middle; }
                }
                ends[member] = low;
            }
            workgroupBarrier();

            let lefts = ends[1] - ends[0];
            let count = select(0u, min(1024u, end - first), isUsed);
            let start = member * 4u;
            for (var i = start; i < min(start + 4u, count); i++) {
                let row = heap[source + select(right + (first - left) - ends[0] + i - lefts, left + ends[0] + i, i < lefts)];
                order[i] = row;
                if (script[4] != 0u) { words[i] = heap[at(5u) + (script[5u + 2u * script[4]] >> 1u) + (row << min(script[5u + 2u * script[4]], 1u))] ^ script[5u + script[4]]; } else { words[i] = 0u; }
            }
            workgroupBarrier();

            if (start < count) {
                var low = select(0u, start - (count - lefts), start > count - lefts);
                var high = min(start, lefts);
                while (low < high) {
                    let middle = (low + high) / 2u;
                    if (isInOrder(middle, lefts + start - 1u - middle)) { low = middle + 1u; } else { high = middle; }
                }
                var a = low;
                var b = lefts + start - low;
                for (var i = start; i < min(start + 4u, count); i++) {
                    var takesLeft = a < lefts;
                    if (takesLeft && b < count) { takesLeft = isInOrder(a, b); }
                    if (takesLeft) {
                        heap[result + first + i] = order[a];
                        a++;
                    } else {
                        heap[result + first + i] = order[b];
                        b++;
                    }
                }
            }
        }
        """;

    /// <summary>
    /// A kernel that handles only the rows that have an amount, and knows the total of the amounts before each. That total is
    /// stored for whole workgroups only, so nothing is written for rows that are left out. The first numbers of its script are
    /// where the row count, the amounts and the totals of the groups are.
    /// </summary>
    /// <param name="body">What to do with a <c>row</c>, whose results begin at <c>place</c>.</param>
    /// <param name="end">What the last group's last thread does besides.</param>
    public static string Placed(string body, string amount = "heap[at(1u) + row]", string end = "") => Common + $$"""
        var<workgroup> sums: array<u32, 256>;

        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let group = id.y * 32768u + id.x;
            let rows = at(0u);
            let first = group * 1024u + member * 4u;
            var own: array<u32, 4>;
            var sum = 0u;
            for (var n = 0u; n < 4u; n++) {
                let row = first + n;
                if (row >= rows) { break; }
                own[n] = {{amount}};
                sum += own[n];
            }
            sums[member] = sum;
            workgroupBarrier();
            for (var bit = 0u; bit < 8u; bit++) {
                if (((member >> bit) & 1u) != 0u) { sums[member] += sums[((member >> bit) << bit) - 1u]; }
                workgroupBarrier();
            }
            if (member == 255u && group == (max(rows, 1u) - 1u) / 1024u) { {{end}} }
            if (sum == 0u) { return; }
            var place = heap[at(2u) + group];
            if (member != 0u) { place += sums[member - 1u]; }
            for (var n = 0u; n < 4u; n++) {
                let row = first + n;
                if (own[n] == 0u) { continue; }
                {{body}}
                place += own[n];
            }
        }
        """;

    /// <summary>How many rows one workgroup of <see cref="AtOnce"/> has.</summary>
    public const int RowsAtOnce = 4096;

    /// <summary>How amounts of one word are added up in <see cref="AtOnce"/>.</summary>
    const string Adding = """
        fn plus(a: u32, b: u32) -> u32 { return a + b; }
        fn whole_of(a: u32) -> u32 { return a; }
        fn halves_of(a: u32) -> vec4<u32> { return vec4<u32>(a & 0xffffu, a >> 16u, 0u, 0u); }
        """;

    /// <summary>
    /// A kernel that finds the total of the amounts before each row and uses it in the same pass. Each workgroup says what its rows have together,
    /// and adds up what those before it said until one says what all before it have. No device promises that a workgroup goes on while another
    /// waits for it. So whoever waits too long finds out itself what the other's rows have (Smith, Levien and Owens, "Decoupled Fallback", 2025).
    /// The first numbers of its script are where the row count, the amounts and what workgroups say are, which is zero at first: how many have
    /// begun, one word that is not used or two for the total of all, and then the words of each workgroup. A word has 16 bits of a sum, and above
    /// them 1 if that is of its own rows, or 2 if it is of all rows up to them. Whoever writes one of them writes the same, so the larger is
    /// always right. A wide total has 64 bits: four words say it, and lanes add it in parts of 16 bits, which cannot run over.
    /// </summary>
    /// <param name="body">What to do with a <c>row</c> that has an <c>amount</c>, with the total <c>place</c> before it.</param>
    /// <param name="isWide">Whether the amounts and the totals have two words.</param>
    /// <param name="empty">What the one workgroup of no rows does.</param>
    /// <param name="of">The amount of a narrow <c>row</c>.</param>
    /// <param name="isMany">
    /// Whether narrow amounts may have a total with more than 32 bits. One with more than 31 is as large as a number can be then, which is said by what is left of the amounts
    /// without their last 12 bits: that cannot run over.
    /// </param>
    static string AtOnce(string body, bool isWide = false, string empty = "", string of = "v", string first = "", string together = "", string? amounts = null, bool isMany = false)
    {
        var (part, value, words) = isWide ? ("vec4<u32>", "vec2<u32>", 4) : ("u32", "u32", 2);
        var helpers = amounts is not null ? amounts + Adding : isWide
            ? """
              fn amount_of(row: u32, rows: u32) -> vec4<u32> {
                  if (row >= rows) { return vec4<u32>(); }
                  let low = word_at(at(1u) + 2u * row);
                  let high = word_at(at(1u) + 2u * row + 1u);
                  return vec4<u32>(low & 0xffffu, low >> 16u, high & 0xffffu, high >> 16u);
              }

              fn plus(a: vec2<u32>, b: vec2<u32>) -> vec2<u32> {
                  let low = a.x + b.x;
                  return vec2<u32>(low, a.y + b.y + select(0u, 1u, low < a.x));
              }

              fn whole_of(a: vec4<u32>) -> vec2<u32> {
                  return plus(plus(vec2<u32>(a.x, 0u), vec2<u32>(a.y << 16u, a.y >> 16u)), plus(vec2<u32>(0u, a.z), vec2<u32>(0u, a.w << 16u)));
              }

              fn halves_of(a: vec2<u32>) -> vec4<u32> { return vec4<u32>(a.x & 0xffffu, a.x >> 16u, a.y & 0xffffu, a.y >> 16u); }
              """
            : """
              fn amounts_of(v: vec4<u32>) -> vec4<u32> { return AMOUNTS; }

              fn amount_of(row: u32, rows: u32) -> u32 {
                  if (row >= rows) { return 0u; }
                  return amounts_of(vec4<u32>(word_at(at(1u) + row))).x;
              }

              // The amounts of four rows, the first of which is a multiple of four. The column begins at a multiple of four words too.
              fn four_of(row: u32, rows: u32) -> vec4<u32> {
                  if (row >= rows) { return vec4<u32>(); }
                  return select(vec4<u32>(), amounts_of(heap[(at(1u) + row) >> 2u]), vec4<u32>(row, row + 1u, row + 2u, row + 3u) < vec4<u32>(rows));
              }

              """.Replace("AMOUNTS", of) + (isMany ? Adding.Replace("return a + b;", "return select(a + b, 0xffffffffu, a + b < a);") : Adding);

        // Four rows that follow each other are read by one access where a row takes one word.
        var read = isWide
            ? """
              for (var j = 0u; j < 4u; j += 2u) {
                          // Two rows are four words.
                          let row = mine + 4u * lanes * k + j;
                          var two = vec4<u32>();
                          if (row < rows) { two = heap[(at(1u) + 2u * row) >> 2u]; }
                          if (row + 1u >= rows) { two = vec4<u32>(two.xy, 0u, 0u); }
                          let first = vec4<u32>(two.x & 0xffffu, two.x >> 16u, two.y & 0xffffu, two.y >> 16u);
                          let second = vec4<u32>(two.z & 0xffffu, two.z >> 16u, two.w & 0xffffu, two.w >> 16u);
                          amounts[4u * k + j] = first;
                          amounts[4u * k + j + 1u] = second;
                          held += first + second;
                      }
              """
            : """
              let four = four_of(mine + 4u * lanes * k, rows);
                      for (var j = 0u; j < 4u; j++) {
                          amounts[4u * k + j] = four[j];
                          held += four[j];
                      }
              """ + (isMany ? "\n                      let coarse = four >> vec4<u32>(12u);\n                      many += coarse.x + coarse.y + coarse.z + coarse.w;" : "");
        return (Subgroups + AtOnceCommon + helpers + "\n\n" + $$"""
            var<workgroup> tile_: u32;
            var<workgroup> parts: array<{{part}}, 32>;
            var<workgroup> before: {{value}};
            var<workgroup> looks_at: u32;
            var<workgroup> stalls: u32;
            var<workgroup> found: array<atomic<u32>, 4>;
            {{(isMany ? "var<workgroup> manys: array<u32, 32>;" : "")}}

            fn say(tile: u32, sum: {{value}}, kind: u32) {
                let place = {{words}}u + {{words}}u * tile;
                let halves = halves_of(sum);
                for (var i = 0u; i < {{words}}u; i++) { atomicMax(&spine[place + i], halves[i] | (kind << 16u)); }
            }

            @compute @workgroup_size(256)
            fn main(
                @builtin(local_invocation_index) member: u32, @builtin(subgroup_invocation_id) lane: u32, @builtin(subgroup_size) lanes: u32,
                @builtin(subgroup_id) subgroup: u32) {
                let rows = at(0u);
                if (member == 0u) {
                    tile_ = atomicAdd(&spine[0], 1u);
                    if (tile_ * {{RowsAtOnce}}u >= rows) {
                        if (rows == 0u && tile_ == 0u) { {{empty}} }
                        tile_ = 0xffffffffu;
                    }
                }
                let tile = workgroupUniformLoad(&tile_);
                if (tile == 0xffffffffu) { return; }
                // Each lane takes four rows that follow each other, four times.
                let mine = tile * {{RowsAtOnce}}u + subgroup * 16u * lanes + 4u * lane;
                var amounts: array<{{part}}, 16>;
                var helds: array<{{part}}, 4>;
                var sum = {{part}}();
                {{(isMany ? "var many = 0u;" : "")}}
                for (var k = 0u; k < 4u; k++) {
                    var held = {{part}}();
                    {{read}}
                    helds[k] = held;
                    sum += subgroupAdd(held);
                }
                {{(isMany ? "let coarse_sum = subgroupAdd(many);\n                if (lane == 0u) { manys[subgroup] = coarse_sum; }" : "")}}
                if (lane == 0u) { parts[subgroup] = sum; }
                workgroupBarrier();
                var place_ = {{part}}();
                var all = {{part}}();
                {{(isMany ? "var coarse_all = 0u;" : "")}}
                for (var i = 0u; i < 256u / lanes; i++) {
                    if (i == subgroup) { place_ = all; }
                    all += parts[i];
                    {{(isMany ? "coarse_all += manys[i];" : "")}}
                }
                let total = {{(isMany ? "select(whole_of(all), 0xffffffffu, coarse_all >= 0x80000u)" : "whole_of(all)")}};
                if (member == 0u) {
                    before = {{value}}();
                    looks_at = tile;
                    say(tile, total, select(1u, 2u, tile == 0u));
                }
                loop {
                    if (member == 0u) {
                        var spins = 0u;
                        while (looks_at > 0u && spins < 512u) {
                            let place = {{words}}u * looks_at;
                            var said = vec4<u32>();
                            for (var i = 0u; i < {{words}}u; i++) { said[i] = atomicLoad(&spine[place + i]); }
                            let kinds = said >> vec4<u32>(16u);
                            if (kinds.x == 0u || {{(isWide ? "any(kinds != kinds.xxxx)" : "kinds.y != kinds.x")}}) {
                                spins++;
                                continue;
                            }
                            said &= vec4<u32>(0xffffu);
                            before = plus(before, {{(isWide ? "whole_of(said)" : "said.x | (said.y << 16u)")}});
                            spins = 0u;
                            looks_at = select(looks_at - 1u, 0u, kinds.x == 2u);
                        }
                        stalls = looks_at;
                        for (var i = 0u; i < 4u; i++) { atomicStore(&found[i], 0u); }
                    }
                    let stalled = workgroupUniformLoad(&stalls);
                    if (stalled == 0u) { break; }

                    // Nobody knows whether that workgroup ever goes on.
                    let theirs = (stalled - 1u) * {{RowsAtOnce}}u + member;
                    var own = {{part}}();
                    {{(isMany
                        ? "var own_coarse = 0u;\n                    for (var i = 0u; i < 16u; i++) { let one = amount_of(theirs + 256u * i, rows); own += one; own_coarse += one >> 12u; }\n                    let coarse_there = subgroupAdd(own_coarse);\n                    if (lane == 0u) { atomicAdd(&found[1], coarse_there); }"
                        : "for (var i = 0u; i < 16u; i++) { own += amount_of(theirs + 256u * i, rows); }")}}
                    let together = subgroupAdd(own);
                    if (lane == 0u) {
                        {{(isWide ? "for (var i = 0u; i < 4u; i++) { atomicAdd(&found[i], together[i]); }" : "atomicAdd(&found[0], together);")}}
                    }
                    workgroupBarrier();
                    if (member == 0u) {
                        var theirsAll = {{part}}();
                        {{(isWide ? "for (var i = 0u; i < 4u; i++) { theirsAll[i] = atomicLoad(&found[i]); }" : isMany ? "theirsAll = select(atomicLoad(&found[0]), 0xffffffffu, atomicLoad(&found[1]) >= 0x80000u);" : "theirsAll = atomicLoad(&found[0]);")}}
                        let whole = whole_of(theirsAll);
                        say(stalled - 1u, whole, select(1u, 2u, stalled == 1u));
                        before = plus(before, whole);
                        looks_at = stalled - 1u;
                    }
                    workgroupBarrier();
                }
                let ahead = workgroupUniformLoad(&before);
                let through = plus(ahead, total);
                if (member == 0u) { say(tile, through, 2u); }
                let isLast = (tile + 1u) * {{RowsAtOnce}}u >= rows;
                var running = plus(ahead, whole_of(place_));
                {{first}}
                for (var k = 0u; k < 4u; k++) {
                    var next = plus(running, whole_of(subgroupExclusiveAdd(helds[k])));
                    running = plus(running, whole_of(subgroupAdd(helds[k])));
                    var stored: {{(isWide ? "array<vec2<u32>, 4>" : "vec4<u32>")}};
                    for (var j = 0u; j < 4u; j++) {
                        let i = 4u * k + j;
                        let row = mine + 4u * lanes * k + j;
                        let amount = amounts[i];
                        let place = next;
                        next = plus(next, whole_of(amount));
                        {{body}}
                    }
                    {{together}}
                }
            }
            """);
    }

    /// <summary>
    /// The heap of the kernels that find totals in one pass is read and written four words at a time, and not atomically: that
    /// takes a card less than half as long. What workgroups say is in a buffer of its own.
    /// </summary>
    const string AtOnceCommon = """
        @group(0) @binding(0) var<storage, read_write> heap: array<vec4<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        @group(1) @binding(0) var<storage, read_write> spine: array<atomic<u32>>;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn word_at(place: u32) -> u32 { return heap[place >> 2u][place & 3u]; }
        fn set_word(place: u32, value: u32) { heap[place >> 2u][place & 3u] = value; }

        """;

    /// <summary>Says the total of all rows, which is where a kernel of <see cref="AtOnce"/> tells what to read.</summary>
    const string SayTotal = "if (isLast && member == 0u) { set_word(at(2u) + 1u, through); }";

    // Rows, flags, total, index.
    public static readonly string KeepAtOnce = AtOnce(
        "if (i == 0u) { " + SayTotal + " }\n                if (amount != 0u) { set_word(at(3u) + place, row); }");

    // Rows, order or 0, total, starts, how many words, words. A row begins a group if a word of it is another one than that of the row before it.
    // There is one entry after the last group.
    public static readonly string GroupsAtOnce = AtOnce(
        """
        if (i == 0u && isLast && member == 0u) {
                        set_word(at(2u) + 1u, through);
                        set_word(at(3u) + through, rows);
                    }
                    if (amount != 0u) { set_word(at(3u) + place, row); }
        """,
        empty: "set_word(at(3u), 0u);",
        amounts: """
            fn amount_of(row: u32, rows: u32) -> u32 {
                if (row >= rows) { return 0u; }
                if (row == 0u) { return 1u; }
                var a = row - 1u;
                var b = row;
                if (script[1] != 0u) {
                    a = word_at(at(1u) + a);
                    b = word_at(at(1u) + b);
                }
                for (var w = 0u; w < script[4]; w++) {
                    let word = at(5u + w);
                    if (word_at(word + a) != word_at(word + b)) { return 1u; }
                }
                return 0u;
            }

            // The same for four rows, the first of which is a multiple of four, as each column begins at a multiple of four words. Without an order four
            // words that follow each other are compared with those that begin one before them.
            fn four_of(row: u32, rows: u32) -> vec4<u32> {
                if (row >= rows) { return vec4<u32>(); }
                let is_there = vec4<u32>(row, row + 1u, row + 2u, row + 3u) < vec4<u32>(rows);
                var begins = vec4<u32>(select(0u, 1u, row == 0u), 0u, 0u, 0u);
                if (script[1] == 0u) {
                    for (var w = 0u; w < script[4]; w++) {
                        let word = at(5u + w);
                        let own = heap[(word + row) >> 2u];
                        var last = own.x;
                        if (row != 0u) { last = word_at(word + row - 1u); }
                        begins |= select(vec4<u32>(), vec4<u32>(1u), own != vec4<u32>(last, own.xyz));
                    }
                } else {
                    let read = heap[(at(1u) + row) >> 2u];
                    let own = select(vec4<u32>(read.x), read, is_there);
                    var last = own.x;
                    if (row != 0u) { last = word_at(at(1u) + row - 1u); }
                    let before = vec4<u32>(last, own.xyz);
                    for (var w = 0u; w < script[4]; w++) {
                        let word = at(5u + w);
                        for (var i = 0u; i < 4u; i++) { if (word_at(word + own[i]) != word_at(word + before[i])) { begins[i] = 1u; } }
                    }
                }
                return select(vec4<u32>(), begins, is_there);
            }

            """);

    // One entry for each row, four at a time where four rows are left.
    const string StoreFour = """
        let first_row = mine + 4u * lanes * k;
                    if (first_row + 3u < rows) {
                        heap[(at(3u) + first_row) >> 2u] = stored;
                    } else {
                        for (var j = 0u; j < 4u; j++) { if (first_row + j < rows) { set_word(at(3u) + first_row + j, stored[j]); } }
                    }
        """;

    const string SayLast = "if (isLast && member == 0u) { set_word(at(3u) + rows, through); }";

    // Rows, amounts, unused, totals before each row. There is one entry after the last row, for the total of all.
    public static readonly string TotalsAtOnce = AtOnce(
        "stored[j] = place;", empty: "set_word(at(3u), 0u);", first: SayLast, together: StoreFour, isMany: true);

    // Rows, words of bits, unused, how many bits are set before each word. There is one entry after the last word.
    public static readonly string BitTotalsAtOnce = AtOnce(
        "stored[j] = place;", empty: "set_word(at(3u), 0u);", of: "countOneBits(v)", first: SayLast, together: StoreFour);

    // Entries to clear. What the workgroups of the next kernel that does it all in one pass say begins as zero.
    public static readonly string ClearSaid = ForEach(
        "atomicStore(&spine[row], 0u);", "@group(1) @binding(0) var<storage, read_write> spine: array<atomic<u32>>;\n");

    // Words, bits, how many are set before each word, result.
    public static readonly string UnpackEach = ForEach("""
        var bits = heap[at(1u) + row];
        for (var to_ = at(3u) + heap[at(2u) + row]; bits != 0u; to_++) {
            heap[to_] = row * 32u + firstTrailingBit(bits);
            bits &= bits - 1u;
        }
        """);

    // The same with totals of two words. Two rows are written as four words where two are left.
    public static readonly string RunningAtOnce = AtOnce(
        "stored[j] = place;",
        isWide: true,
        together: """
            let first_row = mine + 4u * lanes * k;
                        for (var j = 0u; j < 4u; j += 2u) {
                            let row = first_row + j;
                            if (row + 1u < rows) {
                                heap[(at(3u) + 2u * row) >> 2u] = vec4<u32>(stored[j], stored[j + 1u]);
                            } else if (row < rows) {
                                set_word(at(3u) + 2u * row, stored[j].x);
                                set_word(at(3u) + 2u * row + 1u, stored[j].y);
                            }
                        }
            """);

    // Rows, flags, places, index.
    public static readonly string Keep = Placed("heap[at(3u) + place] = row;");

    /// <summary>How many steps one thread takes along the merged rows. More than any logarithm of a row count, so that finding where to begin costs less than going on.</summary>
    public const int StepsInShare = 32;

    // Shares, old rows, places, starts, owner, row, total. Each step gives the current row one more of its own, or goes on
    // to the next row (Green, McColl and Bader, "GPU Merge Path", 2012).
    public static readonly string Expand = ForEach("""
        let places = at(2u);
        let rows = at(1u);
        let first = row * 32u;
        var low = 0u;
        var high = min(rows, first);
        while (low < high) {
            let middle = (low + high) / 2u;
            if (heap[places + middle + 1u] + middle < first) { low = middle + 1u; } else { high = middle; }
        }
        var owner = low;
        var next = first - low;
        for (var step = first; step < min(first + 32u, at(6u)); step++) {
            if (owner < rows && next < heap[places + owner + 1u]) {
                heap[at(4u) + next] = owner;
                heap[at(5u) + next] = heap[at(3u) + owner] + next - heap[places + owner];
                next += 1u;
            } else {
                owner += 1u;
            }
        }
        """);

    // Rows, order, flags, words.
    public static readonly string Begins = ForEach("""
        var begins = row == 0u;
        if (!begins) {
            var a = row - 1u;
            var b = row;
            if (script[1] != 0u) {
                a = heap[at(1u) + a];
                b = heap[at(1u) + b];
            }
            for (var i = 1u; i <= script[3] && !begins; i++) { begins = heap[at(3u + i) + a] != heap[at(3u + i) + b]; }
        }
        heap[at(2u) + row] = select(0u, 1u, begins);
        """);

    // Rows, flags, places, starts, groups. There is one entry after the last group.
    public static readonly string Starts = Placed("heap[at(3u) + place] = row;", end: "heap[at(3u) + at(4u)] = rows;");

    // Groups, order, starts, whether to take the last, result.
    public static readonly string Pick = ForEach("""
        var place = heap[at(2u) + row];
        if (script[3] != 0u) { place = heap[at(2u) + row + 1u] - 1u; }
        if (script[1] != 0u) { place = heap[at(1u) + place]; }
        heap[at(4u) + row] = place;
        """);

    /// <summary>
    /// Two kernels that combine what the rows of each group have, in one pass. A workgroup has 1,024 sorted rows near by, and finds for
    /// each what its group has up to there. Then its threads look at the groups that these rows are of. Nobody else has to do with a
    /// group that begins and ends in there. What it has of the others, at most two, it puts in a list, and the second kernel gives that
    /// to them. Only that one changes numbers that others change too, because some cards read much slower where that is allowed. The first
    /// numbers of the script are rows, or the length of the list for the second kernel, starts, groups, order or 0, the result, and the list.
    /// </summary>
    /// <param name="helpers">
    /// The type <c>T</c> of two words, <c>nothing()</c>, <c>load(row)</c> and <c>plus(a, b)</c>, which read the heap with <c>wordAt(place)</c>.
    /// </param>
    /// <param name="store">What puts the <c>value</c> of the group <c>owner</c> in its place.</param>
    /// <param name="give">What adds it to what others have given.</param>
    static (string All, string Others) OverGroups(string helpers, string store, string give) => (Common + "fn wordAt(place: u32) -> u32 { return heap[place]; }\n" + helpers + $$"""
        var<workgroup> firstGroup: u32;
        var<workgroup> begins: array<atomic<u32>, 32>;
        var<workgroup> each: array<T, 1024>;
        var<workgroup> sums: array<T, 256>;
        var<workgroup> isDivided: array<u32, 256>;

        @compute @workgroup_size(256)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let number = id.y * 32768u + id.x;
            let first = number * 1024u;
            let end = max(first, min(first + 1024u, at(0u)));
            let starts = at(1u);
            let groups = at(2u);
            let list = at(5u) + 6u * number;
            if (member == 0u && first < end) {
                var low = 0u;
                var high = groups;
                while (high - low > 1u) {
                    let middle = (low + high) / 2u;
                    if (heap[starts + middle] <= first) { low = middle; } else { high = middle; }
                }
                firstGroup = low;
                heap[list] = 0xffffffffu;
                heap[list + 3u] = 0xffffffffu;
            }
            storageBarrier();
            workgroupBarrier();

            // Each thread looks at four of the groups and at four of the rows.
            var bounds: array<u32, 5>;
            for (var i = 0u; i < 5u; i++) {
                let group = firstGroup + member * 4u + i;
                bounds[i] = 0xffffffffu;
                if (first < end && group <= groups) { bounds[i] = heap[starts + group]; }
                if (i < 4u && bounds[i] >= first && bounds[i] < end) {
                    let bit = bounds[i] - first;
                    atomicOr(&begins[bit / 32u], 1u << (bit & 31u));
                }
            }
            workgroupBarrier();
            var sum = nothing();
            var before = 4u;
            var own: array<T, 4>;
            for (var i = 0u; i < 4u; i++) {
                let place = member * 4u + i;
                if (first + place >= end) { break; }
                if (((atomicLoad(&begins[place / 32u]) >> (place & 31u)) & 1u) != 0u) {
                    sum = nothing();
                    before = min(before, i);
                }
                var row = first + place;
                if (script[3] != 0u) { row = heap[at(3u) + row]; }
                sum = plus(sum, load(row));
                own[i] = sum;
            }
            sums[member] = sum;
            isDivided[member] = select(0u, 1u, before < 4u);
            workgroupBarrier();
            for (var bit = 0u; bit < 8u; bit++) {
                if (((member >> bit) & 1u) != 0u) {
                    let left = ((member >> bit) << bit) - 1u;
                    if (isDivided[member] == 0u) {
                        sums[member] = plus(sums[left], sums[member]);
                        isDivided[member] = isDivided[left];
                    }
                }
                workgroupBarrier();
            }
            for (var i = 0u; i < 4u; i++) {
                if (i < before && member > 0u) { own[i] = plus(sums[member - 1u], own[i]); }
                each[member * 4u + i] = own[i];
            }
            workgroupBarrier();
            for (var i = 0u; i < 4u; i++) {
                if (bounds[i] >= end) { break; }
                let owner = firstGroup + member * 4u + i;
                let value = each[min(bounds[i + 1u], end) - first - 1u];
                if (bounds[i] >= first && bounds[i + 1u] <= end) {
                    {{store}}
                    continue;
                }
                let place = list + select(3u, 0u, bounds[i] < first);
                heap[place] = owner;
                heap[place + 1u] = value.x;
                heap[place + 2u] = value.y;
            }
        }
        """, ForEach($$"""
        let place = at(5u) + 3u * row;
        let owner = wordAt(place);
        if (owner == 0xffffffffu) { return; }
        let value = T(wordAt(place + 1u), wordAt(place + 2u));
        {{give}}
        """, "fn wordAt(place: u32) -> u32 { return atomicLoad(&heap[place]); }\n" + helpers).Replace("heap: array<u32>", "heap: array<atomic<u32>>"));

    // Rows, starts, groups, order or 0, result, list, how many words, whether to take the last, words. Before it, all bits of the result are set.
    // The first word stays with a row, turned around if the last is wanted, and others are looked up where that is equal.
    public static readonly (string All, string Others) PickBest = OverGroups("""
        alias T = vec2<u32>;
        const none = 0xffffffffu;
        fn nothing() -> T { return T(none, none); }
        fn turnRow() -> u32 { return select(0u, 0x7fffffffu, script[7] != 0u); }
        fn load(row: u32) -> T {
            var word = 0u;
            if (script[6] > 0u) { word = wordAt(at(8u) + row); }
            return T(select(word, ~word, script[7] != 0u), row ^ turnRow());
        }
        fn isBetter(a: T, b: T) -> bool {
            if (a.x != b.x) { return a.x < b.x; }
            if (a.y != none && b.y != none) {
                for (var i = 1u; i < script[6]; i++) {
                    let x = wordAt(at(8u + i) + (a.y ^ turnRow()));
                    let y = wordAt(at(8u + i) + (b.y ^ turnRow()));
                    if (x != y) { return (x < y) == (script[7] == 0u); }
                }
            }
            return a.y < b.y;
        }
        fn plus(a: T, b: T) -> T {
            if (isBetter(a, b)) { return a; }
            return b;
        }

        """, "heap[at(4u) + owner] = value.y ^ turnRow();", """
        let result = at(4u) + owner;
        var held = none;
        loop {
            if (held != none) { if (!isBetter(value, load(held))) { return; } }
            let swap = atomicCompareExchangeWeak(&heap[result], held, value.y ^ turnRow());
            if (swap.exchanged) { return; }
            held = swap.old_value;
        }
        """);

    // Rows, starts, groups, order or 0, result, list, values. Before it, all of the result is zero. Whoever makes the low half of a total go over
    // its end adds one to the high half.
    public static readonly (string All, string Others) GroupTotal = OverGroups("""
        alias T = vec2<u32>;
        fn nothing() -> T { return T(); }
        fn load(row: u32) -> T { return T(wordAt(at(6u) + 2u * row), wordAt(at(6u) + 2u * row + 1u)); }
        fn plus(a: T, b: T) -> T { return T(a.x + b.x, a.y + b.y + select(0u, 1u, a.x + b.x < a.x)); }

        """, """
        heap[at(4u) + 2u * owner] = value.x;
        heap[at(4u) + 2u * owner + 1u] = value.y;
        """, """
        let result = at(4u) + 2u * owner;
        let had = atomicAdd(&heap[result], value.x);
        atomicAdd(&heap[result + 1u], value.y + select(0u, 1u, had + value.x < had));
        """);

    // Rows, index, columns, then for each: from, to, words in a row.
    public static readonly string Take = ForEach("""
        let source = heap[at(1u) + row];
        for (var i = 0u; i < script[2]; i++) {
            let words = script[5u + 3u * i];
            for (var j = 0u; j < words; j++) { heap[at(4u + 3u * i) + words * row + j] = heap[at(3u + 3u * i) + words * source + j]; }
        }
        """);

    // Rows, rows before, columns, then for each: from, to, words in a row.
    public static readonly string Append = ForEach("""
        for (var i = 0u; i < script[2]; i++) {
            let words = script[5u + 3u * i];
            for (var j = 0u; j < words; j++) { heap[at(4u + 3u * i) + words * (at(1u) + row) + j] = heap[at(3u + 3u * i) + words * row + j]; }
        }
        """);

    // Places, result, value.
    public static readonly string Fill = ForEach("heap[at(1u) + row] = script[2];");

    /// <summary>The longest list of a key that <see cref="OrderKeys"/> puts in order. A workgroup of many lists is not held up long by one of these.</summary>
    const int LongestOrdered = 32;

    // Places, starts, a word that says whether some key has more rows than that.
    public static readonly string FindLongKeys = ForEach("""
        if (heap[at(1u) + row + 1u] - heap[at(1u) + row] > LONGEST_ORDERED) { heap[at(2u)] = 1u; }
        """.Replace("LONGEST_ORDERED", $"{LongestOrdered}u"));

    // Places, starts, members. Puts the members of each key in order, by insertion, which only looks where they are in order already. No key has more
    // than LongestOrdered of them. It reads and writes only from the key's start to before the next one's.
    public static readonly string OrderKeys = ForEach("""
        let from_ = heap[at(1u) + row];
        let to_ = heap[at(1u) + row + 1u];
        for (var i = from_ + 1u; i < to_; i++) {
            let value = heap[at(2u) + i];
            var j = i;
            while (j > from_ && heap[at(2u) + j - 1u] > value) {
                heap[at(2u) + j] = heap[at(2u) + j - 1u];
                j--;
            }
            if (j != i) { heap[at(2u) + j] = value; }
        }
        """);

    // Rows, places, values, result.
    public static readonly string Scatter = ForEach("""
        var value = row;
        if (script[2] != 0u) { value = heap[at(2u) + row]; }
        var place = row;
        if (script[1] != 0u) { place = heap[at(1u) + row]; }
        heap[at(3u) + place] = value;
        """);

    // Rows, places above the least of them, what goes there, result, ranges.
    public static readonly string ScatterFar = ForEach("heap[at(3u) + heap[at(1u) + row] + heap[at(4u)]] = heap[at(2u) + row];");

    // Rows, keys, places, counts.
    public static readonly string CountKeys = ForEach("""
        let key = atomicLoad(&heap[at(1u) + row]);
        if (key < at(2u)) { atomicAdd(&heap[at(3u) + key], 1u); }
        """).Replace("heap: array<u32>", "heap: array<atomic<u32>>");

    // Rows, keys, places, counts, starts, values or 0, members. Each row takes the first place that its key has left, so that the rows of a key
    // are mostly in order. A place is at or after the key's start and before the next one's, so nothing is written outside the members.
    public static readonly string PlaceKeys = ForEach("""
        let key = atomicLoad(&heap[at(1u) + row]);
        if (key >= at(2u)) { return; }
        let place = atomicLoad(&heap[at(4u) + key + 1u]) - atomicSub(&heap[at(3u) + key], 1u);
        var value = row;
        if (script[5] != 0u) { value = atomicLoad(&heap[at(5u) + row]); }
        atomicStore(&heap[at(6u) + place], value);
        """).Replace("heap: array<u32>", "heap: array<atomic<u32>>");

    // Words, bits, places, result.
    public static readonly string Unpack = Placed("""
        var bits = heap[at(1u) + row];
        for (var to_ = at(3u) + place; bits != 0u; to_++) {
            heap[to_] = row * 32u + firstTrailingBit(bits);
            bits &= bits - 1u;
        }
        """, "countOneBits(heap[at(1u) + row])");

    // Rows, places, values, result, each of 64 bits.
    public static readonly string ScatterWide = ForEach("""
        let place = at(3u) + 2u * heap[at(1u) + row];
        heap[place] = heap[at(2u) + 2u * row];
        heap[place + 1u] = heap[at(2u) + 2u * row + 1u];
        """);

    /// <summary>How many words one workgroup of <see cref="WriteBytes"/> writes.</summary>
    public const int WordsInWrite = 256;

    // Words, pieces, places, first, second, third, input, output, bytes. All threads of a group look for the pieces of its first and its last
    // byte, each half at 32 places at a time, and then bring near by where those between them end. If there are too many without
    // bytes, those stay where they are.
    public static readonly string WriteBytes = Common + """
        const most_near = 512u;
        var<workgroup> lows: array<atomic<u32>, 2>;
        var<workgroup> highs: array<atomic<u32>, 2>;
        var<workgroup> near: array<u32, most_near>;
        var<workgroup> rounds: u32;

        fn end_of(piece: u32, from_: u32, is_near: bool) -> u32 {
            if (is_near) { return near[piece - from_]; }
            return heap[at(2u) + piece + 1u];
        }

        // The piece that a byte is in, which is one of these. Those without bytes are before others.
        fn piece_of(byte: u32, from_: u32, first: u32, last: u32, is_near: bool) -> u32 {
            var low = first;
            var high = last;
            while (low < high) {
                let middle = low + (high - low) / 2u;
                if (end_of(middle, from_, is_near) <= byte) { low = middle + 1u; } else { high = middle; }
            }
            return low;
        }

        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let first = (id.y * 32768u + id.x) * 256u;
            let words = at(0u);
            let bytes = at(8u);
            let places = at(2u);
            let side = member / 32u;
            let byte_ = min(4u * first + 1023u * side, bytes - 1u);
            if (member < 2u) { atomicStore(&highs[member], select(0u, at(1u) - 1u, first < words)); }

            // Each round leaves a 32nd of the pieces.
            if (member == 0u) { rounds = (36u - countLeadingZeros(at(1u))) / 5u; }
            for (var round = workgroupUniformLoad(&rounds); round > 0u; round--) {
                let low = atomicLoad(&lows[side]);
                let high = atomicLoad(&highs[side]);
                workgroupBarrier();
                let apart = (high - low + 31u) / 32u;
                let middle = low + (member & 31u) * apart;
                if (middle < high) {
                    if (heap[places + middle + 1u] <= byte_) { atomicMax(&lows[side], middle + 1u); } else { atomicMin(&highs[side], middle); }
                }
                workgroupBarrier();
            }
            var piece = atomicLoad(&lows[0]);
            let from_piece = piece;
            let last = atomicLoad(&lows[1]);
            let is_near = last - piece < most_near;
            if (is_near) { for (var i = member; i <= last - piece; i += 64u) { near[i] = heap[places + piece + i + 1u]; } }
            workgroupBarrier();
            for (var row = first + member; row < min(first + 256u, words); row += 64u) {
                var word = 0u;
                var filled = 0u;
                let wanted = min(4u, bytes - 4u * row);
                while (filled < wanted) {
                    let byte = 4u * row + filled;
                    piece = piece_of(byte, from_piece, piece, last, is_near);
                    let size = min(wanted - filled, end_of(piece, from_piece, is_near) - byte);
                    let source = heap[at(3u) + piece];
                    var from_ = byte - heap[places + piece];
                    var value = 0u;
                    if (heap[at(5u) + piece] == 0xffffffffu) {
                        from_ += source;
                        let by = 8u * (from_ & 3u);
                        value = heap[at(6u) + from_ / 4u] >> by;
                        if (by + 8u * size > 32u) { value |= heap[at(6u) + from_ / 4u + 1u] << (32u - by); }
                    } else {
                        let by = 8u * (from_ & 3u);
                        value = source;
                        if (from_ >= 4u) { value = heap[at(3u + from_ / 4u) + piece]; }
                        value = value >> by;
                        if (by + 8u * size > 32u) { value |= heap[at(4u + from_ / 4u) + piece] << (32u - by); }
                    }
                    word |= (value & (0xffffffffu >> (32u - 8u * size))) << (8u * filled);
                    filled += size;
                }
                heap[at(7u) + row] = word;
            }
        }
        """;

    // Words, column, place in the result.
    public static readonly string Publish = ForEach("result[at(2u) + row] = heap[at(1u) + row];", """
        @group(1) @binding(0) var<storage, read_write> result: array<u32>;

        """);

    /// <summary>What there is besides on a device with subgroups.</summary>
    /// <summary>The kernels whose second group is where workgroups say what they have found.</summary>
    public static bool IsSaying(string? command) => command is not null && (command == ClearSaid || command == SweepCount || command == SweepCountWide || command == SweepStarts || command == SweepScatter || command == SweepScatterWide || command == KeepAtOnce || command == GroupsAtOnce
        || command == TotalsAtOnce || command == RunningAtOnce || command == BitTotalsAtOnce);

    public static readonly IReadOnlyList<string> WithSubgroups = [WideDigits.Count, WideDigits.Scatter, SweepScatter, SweepScatterWide, SweepCountWide, KeepAtOnce, GroupsAtOnce, TotalsAtOnce, RunningAtOnce, BitTotalsAtOnce];

    /// <summary>Every kernel that is not made for a pipeline.</summary>
    public static readonly IReadOnlyList<string> All =
    [
        Prepare, PrepareMore, PrepareAny, ReduceNarrow, ReduceBits, ReduceWide, TotalNarrow, TotalWide, SortRuns, SortMerge, Number, SortSample, SortRange, SortKey, SortCount, SortScatter, Keep, .. GpuHashing.All, Expand, Begins, Starts, Pick, PickBest.All, PickBest.Others, GroupTotal.All, GroupTotal.Others,
        Take, Append, Fill, Scatter, ScatterFar, ScatterWide, CountKeys, PlaceKeys, FindLongKeys, OrderKeys, Unpack, UnpackEach, ClearSaid, SweepCount, SweepStarts, WriteBytes, Publish, .. GpuGrowing.All, .. GpuAdvancing.All, .. GpuComponents.All, .. GpuLeaping.All, .. GpuShortcuts.All, .. GpuClosing.All,
    ];
}
