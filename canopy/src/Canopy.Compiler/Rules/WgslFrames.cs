using Canopy.WebGpu;

namespace Canopy.Compiler.Rules;

/// <summary>
/// The frames of WebGPU's kernels, as WGSL over one heap of 32-bit words. A second buffer holds the run's state: row counts, and where each
/// column is and how many words it has. <see cref="FrameReader"/> says what places mean.
/// </summary>
static class WgslFrames
{
    /// <summary>What a kernel's variants can be.</summary>
    public static IEnumerable<int> VariantsOf(Role kernel) => kernel switch
    {
        Role.None => [],
        Role.Stage or Role.Push or Role.Advance => [0, 1],
        _ => [0],
    };

    /// <param name="variant">Which of several a kernel needs. What it says depends on the kernel.</param>
    public static string Of(Role kernel, int variant)
    {
        var text = kernel switch
        {
            Role.Apply => Apply,
            Role.Stage => Stage,
            Role.Emplace => Emplace,
            Role.Compact => Compact(variant),
            Role.Chain => Chain,
            Role.Links => Links,
            Role.Count => Count,
            Role.Begin => Begin,
            Role.Push => Push(variant != 0),
            Role.Folding => Folding,
            Role.Carrying => Carrying,
            Role.Finishing => Finishing,
            Role.Advance => Advance,
            Role.Adding => Adding,
            Role.Claiming => Claiming,
            Role.Placing => Placing,

            // The others are not made for this back end.
            _ => "",
        };
        return text.TrimEnd('\n') + "\n\0";
    }

    /// <summary>Whether threads work with what others change. Then all that a kernel does with the heap is atomic.</summary>
    public static bool IsAtomic(Role kernel, int variant) =>
        kernel is Role.Chain or Role.Count or Role.Begin or Role.Push or Role.Adding or Role.Claiming or Role.Placing || (kernel == Role.Stage && variant != 0);

    /// <summary>What a kernel is given, and what it needs of the library.</summary>
    const string Given = """
        @group(0) @binding(0) var<storage, read_write> heap: array<§if atomic§atomic<u32>§else§u32§end§>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        const slots = §slots§u;
        §for library§§if atomic§§shared§§else§§text§§end§§end§

        """;

    const string Script = "@group(0) @binding(2) var<storage, read> script: array<u32>;\n";

    /// <summary>What a kernel calls.</summary>
    const string Called = """
        §for set§
        fn has§#grown§(§for held§§unless first§, §end§w§held§: u32§end§) -> bool {
            let size = §size slots_of§;
            if (size == 0u) { return false; }
            var place = §for held§hash_word(§end§0u§for held§, w§held§)§end§ % size;
            loop {
                let row = §if atomic§atomicLoad(&heap[§place slots_of§ + place])§else§heap[§place slots_of§ + place]§end§;
                if (row == 0xffffffffu) { return false; }
                if (§for held§§unless first§ && §end§§if atomic§atomicLoad(&heap[§place column§ + row])§else§heap[§place column§ + row]§end§ == w§held§§end§) { return true; }
                place += 1u;
                if (place == size) { place = 0u; }
            }
            return false;
        }
        §end§
        §for function§
        §if several§
        struct R§function§ { §for result§§unless first§, §end§v§result§: §kind§§end§ }
        §end§
        fn F§function§(§for parameter§§unless first§, §end§§text§: §kind§§end§) -> §if several§R§function§§else§§for result§§kind§§end§§end§ {
            §lines body§
        }
        §end§

        """;

    /// <summary>What a kernel begins with that has a thread for each row.</summary>
    const string Main = "@compute @workgroup_size(64)\nfn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n";

    /// <summary>
    /// The row of a thread. A command's kernel may run in parts, so the state says which groups of rows a dispatch takes, and the
    /// first of them is where its own group 0 is.
    /// </summary>
    const string RowOfMain = "    let part = state[9] + group.y * 32768u + group.x;\n    if (part >= state[10]) { return; }\n    let row = part * 64u + member;\n    if (row >= §rows§) { return; }\n";

    /// <summary>What a body does, after the names of its columns.</summary>
    const string Body = """
            §for body§
            §names§
            §sizes§
            §lines§
            §end§

        """;

    const string Apply = Given + Called + Main + RowOfMain + "    let i = bitcast<i32>(row);\n" + Body + "}\n";

    /// <summary>A function that does what there is to do for a row.</summary>
    const string Each = "var<private> made: u32;\n" + Called + "fn each(i: i32) {\n" + Body + "}\n";

    /// <summary>May stop early at a row, or go over others for it. Without doing so, the row leaves nothing. It may count what it makes.</summary>
    const string Stage = Given + Each + Main + RowOfMain + """
            §for cleared§
            §if atomic§
            atomicStore(&heap[§place column§ + row], 0u);
            §else§
            heap[§place column§ + row] = 0u;
            §end§
            §end§
            each(bitcast<i32>(row));
            §if counts§
            §if atomic§
            atomicStore(&heap[§place made§ + row], made);
            §else§
            heap[§place made§ + row] = made;
            §end§
            §end§
        }
        """;

    /// <summary>Each row stores from the place that the script says on.</summary>
    const string Emplace = Given + Script + Each + Main + RowOfMain + "    made = heap[state[script[0]] + row];\n    each(bitcast<i32>(row));\n}\n";

    /// <summary>
    /// Counts what rows make and stores it in one pass over them: each workgroup takes the next 4096 rows, keeps what they make, says how much
    /// that is, adds up what those before it said, and stores from there on. One that waits in vain for another goes over its rows itself,
    /// which leaves what they make in no place. A row makes at most one, of so many words. What all make is said in the second word of the
    /// place that the script says.
    /// </summary>
    static string Compact(int words) => "enable subgroups;\n" + Given + Script + """
        @group(1) @binding(0) var<storage, read_write> spine: array<atomic<u32>>;

        """ + $"const kept_words = {words}u;\nvar<private> record: array<u32, {16 * words}>;\n" + Each + $$"""
        var<workgroup> tile_: u32;
        var<workgroup> parts: array<u32, 64>;
        var<workgroup> before: u32;
        var<workgroup> looks_at: u32;
        var<workgroup> stalls: u32;
        var<workgroup> found: atomic<u32>;

        fn number(threads: vec4<u32>) -> u32 {
            let each_ = countOneBits(threads);
            return each_.x + each_.y + each_.z + each_.w;
        }

        fn say(tile: u32, sum: u32, kind: u32) {
            let place = 2u + 2u * tile;
            atomicMax(&spine[place], (sum & 0xffffu) | (kind << 16u));
            atomicMax(&spine[place + 1u], (sum >> 16u) | (kind << 16u));
        }

        @compute @workgroup_size(256)
        fn main(@builtin(local_invocation_index) member: u32, @builtin(subgroup_invocation_id) lane: u32, @builtin(subgroup_size) lanes: u32,
            @builtin(subgroup_id) subgroup: u32) {
            let rows = §rows§;
            if (member == 0u) {
                tile_ = atomicAdd(&spine[0], 1u);
                if (tile_ * 4096u >= rows) { tile_ = 0xffffffffu; }
            }
            let tile = workgroupUniformLoad(&tile_);
            if (tile == 0xffffffffu) { return; }
            var places: array<u32, 16>;
            var held = 0u;
            var ahead_in_group = 0u;
            if (lanes >= 32u) {
                // The lanes of a subgroup take rows next to each other at the same time, because a card reads and writes what is together at once. Which of them kept a row says where
                // each goes, so that what rows make stays in their order.
                let mine = tile * 4096u + subgroup * 16u * lanes + lane;
                let word_ = lane >> 5u;
                var lower = vec4<u32>(select(0u, 0xffffffffu, word_ > 0u), select(0u, 0xffffffffu, word_ > 1u), select(0u, 0xffffffffu, word_ > 2u), 0u);
                lower[word_] = (1u << (lane & 31u)) - 1u;
                // First each lane goes over its rows, and only when all have done that do they ask each other. A compiler may otherwise move the question into the branches of what a row does,
                // where not all lanes come: through D3D12 the answers on an AMD chip lacked rows (2026-12-28).
                var keeps = 0u;
                for (var k = 0u; k < 16u; k++) {
                    // What each row makes is kept after what the rows before it made.
                    let was = made;
                    let row_ = mine + k * lanes;
                    if (row_ < rows) { each(bitcast<i32>(row_)); }
                    keeps |= select(0u, 1u << k, made != was);
                }
                workgroupBarrier();
                var nth = 0u;
                for (var k = 0u; k < 16u; k++) {
                    let is_kept = ((keeps >> k) & 1u) != 0u;
                    let keeping = subgroupBallot(is_kept);
                    if (is_kept) {
                        places[nth] = held + number(keeping & lower);
                        nth++;
                    }
                    held += number(keeping);
                }
            } else {
                // Few lanes gain less from that than it takes them to ask each other after every row, so each has rows that follow each other: on an Intel Arc 140T a filter took 5 % less so.
                let mine = tile * 4096u + (subgroup * lanes + lane) * 16u;
                for (var k = 0u; k < 16u; k++) { if (mine + k < rows) { each(bitcast<i32>(mine + k)); } }
                ahead_in_group = subgroupExclusiveAdd(made);
                held = subgroupAdd(made);
            }

            let own = made;
            if (lane == 0u) { parts[subgroup] = held; }
            workgroupBarrier();
            var place_ = 0u;
            var all = 0u;
            for (var i = 0u; i < 256u / lanes; i++) {
                if (i == subgroup) { place_ = all; }
                all += parts[i];
            }
            let total = all;
            if (member == 0u) {
                before = 0u;
                looks_at = tile;
                say(tile, total, select(1u, 2u, tile == 0u));
            }
            loop {
                if (member == 0u) {
                    var spins = 0u;
                    while (looks_at > 0u && spins < 512u) {
                        let place = 2u * looks_at;
                        let x = atomicLoad(&spine[place]);
                        let y = atomicLoad(&spine[place + 1u]);
                        let kinds = vec2<u32>(x, y) >> vec2<u32>(16u);
                        if (kinds.x == 0u || kinds.y != kinds.x) {
                            spins++;
                            continue;
                        }
                        before += (x & 0xffffu) | ((y & 0xffffu) << 16u);
                        spins = 0u;
                        looks_at = select(looks_at - 1u, 0u, kinds.x == 2u);
                    }
                    stalls = looks_at;
                    atomicStore(&found, 0u);
                }
                let stalled = workgroupUniformLoad(&stalls);
                if (stalled == 0u) { break; }

                // Nobody knows whether that workgroup ever goes on.
                let theirs = (stalled - 1u) * 4096u + member * 16u;
                let kept = record;
                made = 0u;
                for (var k = 0u; k < 16u; k++) { if (theirs + k < rows) { each(bitcast<i32>(theirs + k)); } }
                let together = subgroupAdd(made);
                record = kept;
                if (lane == 0u) { atomicAdd(&found, together); }
                workgroupBarrier();
                if (member == 0u) {
                    let whole = atomicLoad(&found);
                    say(stalled - 1u, whole, select(1u, 2u, stalled == 1u));
                    before += whole;
                    looks_at = stalled - 1u;
                }
                workgroupBarrier();
            }
            let ahead = workgroupUniformLoad(&before);
            let through = ahead + total;
            if (member == 0u) { say(tile, through, 2u); }
            if ((tile + 1u) * 4096u >= rows && member == 0u) { heap[state[script[0]] + 1u] = through; }
            let first = ahead + place_;
            // Where each column begins is read once, not for every row, and so is how many words it has: there may be room for fewer rows than there are.
            §for delayed§
            let base§delayed§ = §place column§;
            let most§delayed§ = §size column§;
            §end§
            for (var j = 0u; j < own; j++) {
                var to_ = first + ahead_in_group + j;
                if (lanes >= 32u) { to_ = first + places[j]; }
                var from_ = j * {{words}}u;
                §for delayed§
                §if wide§
                if (2u * to_ + 1u < most§delayed§) {
                    heap[base§delayed§ + 2u * to_] = record[from_];
                    heap[base§delayed§ + 2u * to_ + 1u] = record[from_ + 1u];
                }
                from_ += 2u;
                §else§
                if (to_ < most§delayed§) { heap[base§delayed§ + to_] = record[from_]; }
                from_ += 1u;
                §end§
                §end§
            }
        }
        """;

    /// <summary>Makes rows findable by the hash of a key.</summary>
    const string Chain = Given + Script + Called + Main + """
            let place = (group.y * 32768u + group.x) * 64u + member;
            if (place >= state[script[0]]) { return; }
            let row = place + state[script[1]];
            let i = bitcast<i32>(row);

        """ + Body + """
            let before = atomicExchange(&heap[§place heads§ + §hash§ % §size heads§], row);
            atomicStore(&heap[§place next§ + row], before);
        }
        """;

    /// <summary>
    /// Writes links for shortcuts. Its script: links, where all links are, how many are before these, the numbers of the first rows of the fact
    /// that it waits for and of the one it gives, and how many rows those have.
    /// </summary>
    const string Links = Given + Script + Called + Main + """
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row >= state[script[0]]) { return; }
            let i = bitcast<i32>(row);

        """ + Body + """
            let link = state[script[1]] + 5u * (state[script[2]] + row);
            let from_ = bitcast<u32>(§from§);
            let to_ = bitcast<u32>(§to§);
            let own = from_ + state[script[3]];
            let other = to_ + state[script[4]];
            heap[link] = own;
            heap[link + 1u] = select(0xffffffffu, other, from_ < state[script[5]] && to_ < state[script[6]] && own != other);
            heap[link + 2u] = §first§;
            heap[link + 3u] = §least§;
            heap[link + 4u] = §most§;
        }
        """;

    /// <summary>Goes on with a row of whichever table it is in.</summary>
    const string OverParts = """
            var row = (group.y * 32768u + group.x) * 64u + member;
            §for part§
            if (row < §rows§) {
                let i = bitcast<i32>(row);
                §names§
                §sizes§
                §lines§
                return;
            }
            row -= §rows§;
            §end§
        }

        """;

    /// <summary>Counts for each table those rows that its body finds something true of. The rows of one workgroup are counted in its own memory first.</summary>
    const string Count = Given + Called + "var<workgroup> numbers: array<atomic<u32>, §tables§>;\nfn look(group: vec3<u32>, member: u32) {\n" + OverParts + Main + """
            look(group, member);
            workgroupBarrier();
            if (member >= §tables§u) { return; }
            let number = atomicLoad(&numbers[member]);
            if (number != 0u) { atomicAdd(&heap[§place numbers§ + member], number); }
        }
        """;

    /// <summary>
    /// Marks a row of a fact. A row may have its bit a little before its value is seen. Until then the value is the worst there is, and whoever
    /// reads it goes over the row again once the better one is there.
    /// </summary>
    const string Marks = """
        §for fact§
        fn mark§#known§(row: u32§if valued§, value: u32§end§) {
            if (row >= §rows§) { return; }
            let bit = 1u << (row & 31u);
            let word = row >> 5u;
            §if valued§
            let before = atomic§if least§Min§else§Max§end§(&heap[§place words§ + row], value);
            let had = (atomicOr(&heap[§place known§ + word], bit) & bit) != 0u;
            if (had && before §if least§<=§else§>=§end§ value) { return; }
            §else§
            if ((atomicLoad(&heap[§place known§ + word]) & bit) != 0u) { return; }
            if ((atomicOr(&heap[§place known§ + word], bit) & bit) != 0u) { return; }
            §end§
            §if awaited§
            atomicOr(&heap[select(§place next§, §place other§, phase == 0u) + word], bit);
            atomicOr(&heap[§place changed§], 1u);
            §end§
        }
        §end§

        """;

    /// <summary>Marks what is so before anything spreads.</summary>
    const string Begin = Given + "const phase = 1u;\n" + Marks + Called + Main + OverParts;

    /// <summary>
    /// How many rows a thread goes on with by itself in one round. Over a road graph of a million rows 32 to 64 took 10 ms, 128 took 14
    /// and 256 took 21, because others then wait for whoever has the most.
    /// </summary>
    const int StepsAlone = 64;

    /// <summary>
    /// From how many on a row that many wait for is shared out among all workgroups, and how many of those a thread takes at once. A
    /// workgroup shares only among its members, so a row with millions would keep the others waiting (Merrill, Garland and Grimshaw,
    /// "Scalable GPU Graph Traversal", PPoPP 2012, share such rows out among more threads too).
    /// </summary>
    const int FromHub = 4096, ShareOfHub = 256;

    /// <summary>
    /// Such rows go into a list: which fact, which row, and from where. Workgroups of their own in the next kernel of the loop take them,
    /// while the others fill the other list. A list is a ring: how many have been taken and put in ever, and then its entries of three
    /// words. Whoever finds nothing to take gives the number back, so nothing has to be cleared. A row that finds no room is shared by
    /// its own workgroup. Where no row has so many links, which is looked at once before the loop, the lists
    /// have no room and there are no such workgroups.
    /// </summary>
    const string Hubs = """
        fn heavy(part: u32, row: u32) -> bool {
            switch (part) {
                §for fact§
                §if awaited§
                case §fact§u: {
                    if (row >= §rows§) { return false; }
                    return 0u§for use§§if own§ + 1u§else§ + atomicLoad(&heap[§place start§ + row + 1u]) - atomicLoad(&heap[§place start§ + row])§end§§end§ > FROM_HUBu;
                }
                §end§
                §end§
                default: { return false; }
            }
        }
        fn defer(part: u32, row: u32, count: u32) -> bool {
            let number = script[select(2u, 1u, phase == 1u)];
            let list = state[number];
            let room = (state[number + 1u] - 2u) / 3u;
            if (room == 0u) { return false; }
            let chunks = (count + HUB_SHARE - 1u) / HUB_SHARE;

            // All of it was taken before this kernel, so what was put in since is all that is there.
            var first = atomicLoad(&heap[list + 1u]);
            loop {
                if (first + chunks - atomicLoad(&heap[list]) > room) { return false; }
                let swap = atomicCompareExchangeWeak(&heap[list + 1u], first, first + chunks);
                if (swap.exchanged) { break; }
                first = swap.old_value;
            }
            for (var k = 0u; k < chunks; k++) {
                let place = list + 2u + 3u * ((first + k) % room);
                atomicStore(&heap[place], part);
                atomicStore(&heap[place + 1u], row);
                atomicStore(&heap[place + 2u], k * HUB_SHARE);
            }
            atomicOr(&heap[§place changed§], 1u);
            return true;
        }
        fn take_hubs() {
            let number = script[select(1u, 2u, phase == 1u)];
            let list = state[number];
            let room = (state[number + 1u] - 2u) / 3u;
            let end = atomicLoad(&heap[list + 1u]);
            loop {
                let entry = atomicAdd(&heap[list], 1u);
                if (bitcast<i32>(entry - end) >= 0) {
                    atomicSub(&heap[list], 1u);
                    return;
                }
                let place = list + 2u + 3u * (entry % room);
                let part = atomicLoad(&heap[place]);
                let row = atomicLoad(&heap[place + 1u]);
                let from_ = atomicLoad(&heap[place + 2u]);
                let count = waiting(part, row);
                for (var i = from_; i < min(from_ + HUB_SHARE, count); i++) { spread(part, row, i); }
                go_on();
            }
        }

        """;

    /// <summary>
    /// Lets what is new spread, in rounds. Each workgroup takes 512 rows of a fact, counts what waits for those that are new, and
    /// shares that out evenly among its members. A thread then goes on with what it finds for a while, so that a round gets many
    /// steps ahead and not one. Rows that many wait for, and what a thread does not get to, are left to the next round.
    ///
    /// What is done with a link or a row stands once, after the facts were told apart, and not with each of them: a card has a copy of every
    /// function wherever it is called, so 40 facts that each do what may lead to any of the 40 would be a kernel of 1,600 such places.
    /// </summary>
    /// <param name="isPassing">Whether it goes along shortcuts too.</param>
    static string Push(bool isPassing) => Given + Script + "var<private> phase: u32;\nconst NONE = 0xffffffffu;\nconst MARKS = 0x40000000u;\n" + Marks + (isPassing ? GpuShortcuts.Along + """
        fn come(to_: u32, word: u32) {
            var part = NONE;
            var row = 0u;
            §for fact§
            §if awaited§
            if (part == NONE && to_ - state[script[6u + §fact§u]] < §rows§) {
                part = §fact§u;
                row = to_ - state[script[6u + §fact§u]];
            }
            §end§
            §end§
            switch (part) {
                case NONE: { }
                §for fact§
                §if awaited§
                §if valued§
                case §fact§u: { mark§#known§(row, §unless least§~§end§word); }
                §end§
                §end§
                §end§
                default: { chase(part, row); }
            }
        }

        """ : "") + Called + $$"""
        fn waiting(part: u32, row: u32) -> u32 {
            switch (part) {
                §for fact§
                §if awaited§
                case §fact§u: {
                    if (row >= §rows§) { return 0u; }
                    return {{(isPassing ? "shortcuts_of(§fact§u, row)" : "0u")}}§for use§§if own§ + 1u§else§ + atomicLoad(&heap[§place start§ + row + 1u]) - atomicLoad(&heap[§place start§ + row])§end§§end§;
                }
                §end§
                §end§
                default: { return 0u; }
            }
        }
        §for task§
        fn do§task§(i: i32, place: u32, row: u32) {
            §names§
            §sizes§
            §lines§
        }
        §end§
        fn spread(part: u32, row: u32, first: u32) {
            var left = first;
            // Which link it is, among those of the fact: what it leads to, its row, and its place.
            var to_ = NONE;
            var member = 0u;
            var place = 0u;
            var word = 0u;
            switch (part) {
                §for fact§
                §if awaited§
                case §fact§u: {
                    §for use§
                    if (to_ == NONE) {
                        §if own§
                        let begin = row;
                        let count = 1u;
                        §else§
                        let begin = atomicLoad(&heap[§place start§ + row]);
                        let count = atomicLoad(&heap[§place start§ + row + 1u]) - begin;
                        §end§
                        if (left < count) {
                            place = begin + left;
                            member = §if itself§row§else§atomicLoad(&heap[§place members§ + place])§end§;
                            to_ = §if marks§MARKS + §end§§to§u;
                        } else {
                            left -= count;
                        }
                    }
                    §end§
                    {{(isPassing ? "§if valued§if (to_ == NONE) { word = §unless least§~§end§atomicLoad(&heap[§place words§ + row]); }§end§" : "")}}
                }
                §end§
                §end§
                default: { return; }
            }
            if (to_ == NONE) {
                {{(isPassing ? "go_far(part, row, left, word);" : "")}}
                return;
            }
            if (to_ >= MARKS) {
                chase(to_ - MARKS, member);
                return;
            }
            switch (to_) {
                §for task§
                case §task§u: { do§task§(bitcast<i32>(member), place, row); }
                §end§
                default: { }
            }
        }
        fn fresh(part: u32, row: u32) -> bool {
            let bit = 1u << (row & 31u);
            let word = row >> 5u;
            switch (part) {
                §for fact§
                case §fact§u: {
                    if (row >= §rows§) { return false; }
                    if ((atomicLoad(&heap[§place known§ + word]) & bit) != 0u) { return false; }
                    return (atomicOr(&heap[§place known§ + word], bit) & bit) == 0u;
                }
                §end§
                default: { return false; }
            }
        }
        fn enlist(part: u32, row: u32) {
            let bit = 1u << (row & 31u);
            let word = row >> 5u;
            switch (part) {
                §for fact§
                §if awaited§
                case §fact§u: { atomicOr(&heap[select(§place next§, §place other§, phase == 0u) + word], bit); }
                §end§
                §end§
                default: { }
            }
            atomicOr(&heap[§place changed§], 1u);
        }
        var<private> kept: array<vec2<u32>, 32>;
        var<private> held: u32;
        fn chase(part: u32, row: u32) {
            if (!fresh(part, row)) { return; }
            let count = waiting(part, row);
            if (count == 0u) { return; }
            if (count <= 16u && held < 32u) {
                kept[held] = vec2<u32>(part, row);
                held++;
                return;
            }
            enlist(part, row);
        }
        fn go_on() {
            for (var step = 0u; held > 0u; step++) {
                held--;
                let next = kept[held];
                if (step >= {{StepsAlone}}u) {
                    enlist(next.x, next.y);
                    continue;
                }
                let count = waiting(next.x, next.y);
                for (var i = 0u; i < count; i++) { spread(next.x, next.y, i); }
            }
        }
        {{Hubs.Replace("HUB_SHARE", $"{ShareOfHub}u").Replace("FROM_HUB", $"{FromHub}")}}
        var<workgroup> before: array<u32, 512>;
        var<workgroup> sums: array<u32, 64>;
        var<workgroup> everything: u32;

        {{Main}}
            phase = script[0] & 1u;
        {{(isPassing ? GpuShortcuts.FindShortcuts : "")}}
            var number = group.y * 32768u + group.x;
            var part = 1000u;
            var next = 0u;
            var words = 0u;
            §for fact§
            §if awaited§
            if (part == 1000u) {
                let rows = §rows§;
                let groups = (rows + 511u) / 512u;
                if (number < groups) {
                    part = §fact§u;
                    next = select(§place next§, §place other§, phase == 1u);
                    words = (rows + 31u) / 32u;
                } else {
                    number -= groups;
                }
            }
            §end§
            §end§
            let word = number * 16u+ member / 4u;
            let first = (member & 3u) * 8u;

            // Before the loop: whether any row has so many links that the loop needs workgroups for them.
            if ((script[0] >> 31u) != 0u) {
                if (word < words) {
                    for (var i = 0u; i < 8u; i++) {
                        if (heavy(part, word * 32u + first + i)) { atomicStore(&heap[state[script[1]]], 1u); }
                    }
                }
                return;
            }
            var bits = 0u;
            if (word < words) { bits = (atomicLoad(&heap[next + word]) >> first) & 255u; }
            var sum = 0u;
            for (var i = 0u; i < 8u; i++) {
                if ((bits & (1u << i)) != 0u) {
                    let row = word * 32u + first + i;
                    let count = waiting(part, row);
                    if (count <= {{FromHub}}u || !defer(part, row, count)) { sum += count; }
                }
                before[member * 8u + i] = sum;
            }
            sums[member] = sum;
            workgroupBarrier();
            if (member == 0u) {
                var total = 0u;
                for (var i = 0u; i < 64u; i++) {
                    let own = sums[i];
                    sums[i] = total;
                    total += own;
                }
                everything = total;
            }
            let total = workgroupUniformLoad(&everything);
            if (first == 0u && word < words) {
                if (atomicLoad(&heap[next + word]) != 0u) { atomicStore(&heap[next + word], 0u); }
            }
            // The workgroups after those of the facts take the rows that many wait for.
            if (part == 1000u) {
                take_hubs();
                return;
            }
            if (total == 0u) { return; }
            for (var i = member; i < total; i += 64u) {
                var low = 0u;
                for (var step = 32u; step > 0u; step >>= 1u) {
                    if (sums[low + step] <= i) { low += step; }
                }
                var left = i - sums[low];
                var bit = 0u;
                while (before[low * 8u + bit] <= left) { bit++; }
                if (bit > 0u) { left -= before[low * 8u + bit - 1u]; }
                spread(part, (number * 16u + low / 4u) * 32u + (low & 3u) * 8u + bit, left);
            }
            go_on();
        }
        """;

    // The general form. A row is a map: from each state to the next one, with what it adds to each total. Maps are combined in any grouping, so
    // every thread takes a few rows, a workgroup combines its threads, and one more kernel combines the workgroups. Then every thread knows what
    // is carried to its rows, and makes the results.

    /// <summary>Does something for each state, or for the one that a loop is at.</summary>
    static string ForStates(string text) => "§for case§§if many§for (var i = 0u; i < §states§u; i++) §end§{ " + text + "} §end§";

    /// <summary>A field of a map by a state that is only known when it runs.</summary>
    static string Pick(string field) =>
        $"§for case§§unless many§§unless first§select(§end§§end§§end§§for case§§if many§map.{field}[state_]§else§§if first§map.{field}_0§else§, map.{field}_§case§, state_ == §case§u)§end§§end§§end§";

    static string Sum(string one, string other) => $"§if wide§add64({one}, {other})§else§{one} + {other}§end§";

    const string Load = "§if wide§vec2<u32>(heap[AT + §offset§u], heap[AT + §offset§u + 1u])§else§heap[AT + §offset§u]§end§";

    const string Store = "§if wide§heap[AT + §offset§u] = VALUE.x; heap[AT + §offset§u + 1u] = VALUE.y; §else§heap[AT + §offset§u] = VALUE; §end§";

    /// <summary>
    /// What all three kernels have. A few states are values of their own, and one of them is picked by comparing. Finding a place in an array that is
    /// not known in advance makes some drivers keep the whole array in slow memory.
    /// </summary>
    static readonly string Maps = Given + Script + $$"""
        // What is carried to a row, or what one row does to it.
        struct Carried { s: u32, §for total§a§total§: §kind§, §end§}
        struct Map { §for case§§if many§s: array<u32, §states§>, §else§s_§case§: u32, §end§§end§§for total§§for case§§if many§a§total§: array<§kind§, §states§>, §else§a§total§_§case§: §kind§, §end§§end§§end§}
        fn pick_s(map_: Map, state_: u32) -> u32 {
            var map = map_;
            return {{Pick("s")}};
        }
        §for total§
        fn pick_a§total§(map_: Map, state_: u32) -> §kind§ {
            var map = map_;
            return {{Pick("a§total§")}};
        }
        §end§
        fn after(before: Carried, map: Map) -> Carried {
            var result: Carried;
            result.s = pick_s(map, before.s);
            §for total§result.a§total§ = {{Sum("before.a§total§", "pick_a§total§(map, before.s)")}}; §end§
            return result;
        }
        fn both(first_: Map, second: Map) -> Map {
            var first = first_;
            var result: Map;
            {{ForStates($"let s = first.s§at§; result.s§at§ = pick_s(second, s); §for total§result.a§total§§at§ = {Sum("first.a§total§§at§", "pick_a§total§(second, s)")}; §end§")}}
            return result;
        }
        fn load_map(place: u32) -> Map {
            var result: Map;
            {{ForStates($"let at = place + §which§ * §words§u; result.s§at§ = heap[at]; §for total§result.a§total§§at§ = {Load.Replace("AT", "at")}; §end§")}}
            return result;
        }
        fn nothing() -> Map {
            var result: Map;
            {{ForStates("result.s§at§ = §which§; ")}}
            return result;
        }

        """ + Called + """
        §names§
        §sizes§
        fn find_columns() {
            §find names§
            §find sizes§
        }

        """;

    /// <summary>What a body gives, as what is carried.</summary>
    const string Returned = "return Carried(bitcast<u32>(§RESULT§), §for total§§if wide§§RESULT§§else§bitcast<u32>(§RESULT§)§end§, §end§);";

    /// <summary>What a row does, and the rows of one thread as one map.</summary>
    static readonly string Advancing = $$"""
        fn advance(i: i32, state_: u32) -> Carried {
            let s = bitcast<i32>(state_);
            §lines fold§
            {{Returned.Replace("RESULT", "moved")}}
        }
        fn rows_of(first: u32, rows: u32) -> Map {
            var map = nothing();
            for (var row = first; row < min(first + {{Fold.WgslRowsInThread}}u, rows); row++) {
                {{ForStates($"let step = advance(bitcast<i32>(row), map.s§at§); map.s§at§ = step.s; §for total§map.a§total§§at§ = {Sum("map.a§total§§at§", "step.a§total§")}; §end§")}}
            }
            return map;
        }
        var<workgroup> maps: array<Map, §threads§>;

        """;

    const string Entry = "@compute @workgroup_size(§threads§)\nfn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n    find_columns();\n";

    /// <summary>Over rows: the map of each workgroup.</summary>
    static readonly string Folding = Maps + Advancing + Entry + $$"""
            let group = id.y * 32768u + id.x;
            maps[member] = rows_of((group * §threads§u + member) * {{Fold.WgslRowsInThread}}u, §rows§);
            workgroupBarrier();
            for (var step = 1u; step < §threads§u; step *= 2u) {
                if (member % (2u * step) == 0u) { maps[member] = both(maps[member], maps[member + step]); }
                workgroupBarrier();
            }
            if (member != 0u) { return; }
            let place = state[script[0]] + group * §states§u * §words§u;
            {{ForStates($"let at = place + §which§ * §words§u; heap[at] = maps[0].s§at§; §for total§{Store.Replace("AT", "at").Replace("VALUE", "maps[0].a§total§§at§")}§end§")}}
        }
        """;

    /// <summary>
    /// Over workgroups: what is carried to each. Drivers write a loop out as many times as it runs if they know how often, which takes them up to a
    /// second here.
    /// </summary>
    static readonly string Carrying = Maps + $$"""
        var<workgroup> maps: array<Map, §threads§>;
        var<workgroup> starts: array<Carried, §threads§>;
        fn store_start(number: u32, value: Carried) {
            let place = state[script[1]] + number * §words§u;
            heap[place] = value.s;
            §for total§{{Store.Replace("AT", "place").Replace("VALUE", "value.a§total§")}}§end§
        }
        fn first_state() -> u32 {
            let i = 0i;
            §lines start§
            return bitcast<u32>(§first§);
        }
        {{Entry}}
            let blocks = (§rows§ + §group§u - 1u) / §group§u;
            let share = (blocks + §threads§u - 1u) / §threads§u;
            let from_ = min(member * share, blocks);
            let end = min(from_ + share, blocks);
            var map = nothing();
            for (var block = from_; block < end; block++) { map = both(map, load_map(state[script[0]] + block * §states§u * §words§u)); }
            maps[member] = map;
            workgroupBarrier();
            if (member == 0u) {
                var carried: Carried;
                carried.s = first_state();
                for (var i = 0u; i < min(blocks, §threads§u); i++) {
                    starts[i] = carried;
                    carried = after(carried, maps[i]);
                }
                store_start(blocks, carried);
            }
            workgroupBarrier();
            var carried = starts[member];
            for (var block = from_; block < end; block++) {
                store_start(block, carried);
                carried = after(carried, load_map(state[script[0]] + block * §states§u * §words§u));
            }
        }
        """;

    /// <summary>Over rows again, to make the results.</summary>
    static readonly string Finishing = Maps + Advancing + $$"""
        fn finish(i: i32, state_: u32, §for total§total§total§: §kind§, §end§) -> Carried {
            let s = bitcast<i32>(state_);
            §for total§
            let sum§total§ = §if wide§total§total§§else§bitcast<i32>(total§total§)§end§;
            §end§
            §lines body§
            {{Returned.Replace("RESULT", "made")}}
        }
        var<workgroup> starts: array<Carried, §threads§>;
        {{Entry}}
            let group = id.y * 32768u + id.x;
            let rows = §rows§;
            let first = (group * §threads§u + member) * {{Fold.WgslRowsInThread}}u;
            maps[member] = rows_of(first, rows);
            workgroupBarrier();
            if (member == 0u) {
                let place = state[script[1]] + group * §words§u;
                var carried: Carried;
                carried.s = heap[place];
                §for total§carried.a§total§ = {{Load.Replace("AT", "place")}}; §end§
                for (var i = 0u; i < min((rows - min(rows, first) + {{Fold.WgslRowsInThread - 1}}u) / {{Fold.WgslRowsInThread}}u, §threads§u); i++) {
                    starts[i] = carried;
                    carried = after(carried, maps[i]);
                }
            }
            workgroupBarrier();
            var carried = starts[member];
            for (var row = first; row < min(first + {{Fold.WgslRowsInThread}}u, rows); row++) {
                let step = finish(bitcast<i32>(row), carried.s, §for total§carried.a§total§, §end§);
                carried.s = step.s;
                §for total§carried.a§total§ = {{Sum("carried.a§total§", "step.a§total§")}}; §end§
            }
        }
        """;

    // A repeat whose rounds have the same few kernels for all rules. The first parts of rules are one kernel, which goes over every use of every
    // new row. How many rows it finds for the second parts is added up, and each gets a thread of the next kernel, and so on. So none
    // waits for another that has more to do.

    const string At = "fn at(parameter: u32) -> u32 { return state[script[parameter]]; }\n";

    /// <summary>
    /// One part of all rules. An item is a use of a new row, or a row that a part before has found. It says which part of which rule it is for, and
    /// which rows were met before. Of rows that are found one after another it is counted how many there are, and another kernel writes them down.
    /// </summary>
    const string Advance = Given + Script + """
        const uses = §uses§u;
        var<private> record: array<u32, §record§>;
        var<private> next_first: u32;
        var<private> next_count: u32;
        var<private> next_list: u32;

        """ + At + Called + """
        §for task§
        fn run§#label§(row: u32§for met§, m§met§: u32§end§, one: u32) {
            let i = bitcast<i32>(§if begins§one§else§row§end§);
            §for found§
            let g§found§ = bitcast<i32>(§text§);
            §end§
            §names§
            §sizes§
            §lines§
            §if lists§
            next_list = slots + 2u * §#after§u;
            for (var at_ = next_first; at_ != 0xffffffffu; at_ = heap[§place after§ + at_]) { next_count++; }
            §end§
        }
        §end§
        fn run(which: u32, row: u32§for met§, m§met§: u32§end§, one: u32) {
            switch (which) {
                §for task§
                case §#label§u: { run§#label§(row§for met§, m§met§§end§, one); }
                §end§
                default: { }
            }
        }
        §if begins§
        const firsts = array<u32, §sources§>(§for source§§unless first§, §end§§first_use§u§end§);
        §end§

        """ + Main + """
            let item = (group.y * 32768u + group.x) * 64u + member;
            if (item >= at(0u)) { return; }
            §if begins§
            // Every source of rows has as many items as it has rows, for each use. Rounds before may have done some of them.
            var low = 0u;
            var high = script[11];
            while (high - low > 1u) {
                let middle = (low + high) / 2u;
                if (state[script[8] + middle] <= item) { low = middle; } else { high = middle; }
            }
            let left = item - state[script[8] + low] + state[script[12] + low];
            let rows = state[script[10] + low];
            let which = firsts[low] + left / rows;
            let row = 0u;
            let one = state[script[9] + low] + left % rows;
            §else§
            let before = at(5u) + heap[at(6u) + item] * (§stage§u + 2u);
            let which = heap[before];
            let row = heap[before + 1u];
            let one = heap[at(7u) + item];
            §for met§
            let m§met§ = heap[before + 3u + §met§u];
            §end§
            §end§
            run(which, row§for met§, m§met§§end§, one);
            §if goes§
            heap[at(1u) + item] = next_first;
            heap[at(2u) + item] = next_count;
            if (next_count != 0u) {
                let next = at(3u) + item * (§stage§u + 3u);
                heap[next] = which;
                heap[next + 1u] = §if begins§one§else§row§end§;
                heap[next + 2u] = next_list;
                §for passed§
                heap[next + 3u + §passed§u] = §text§;
                §end§
            }
            §end§
            §if gives§
            let place = at(4u) + item * §record§u;
            if ((record[0] & 127u) == 0u) {
                heap[place] = 0u;
                return;
            }
            for (var j = 0u; j < §record§u; j++) { heap[place + j] = record[j]; }
            §end§
        }
        """;

    /// <summary>
    /// Whoever claimed a place for a record gives the fact its row, and lets it be found. The rows of a group are next to each other and in the
    /// order of their records.
    /// </summary>
    const string Adding = Given + Script + At + Called + """
        §for index§
        fn find§index§(row: u32) {
            let i = bitcast<i32>(row);
            §names§
            §sizes§
            §lines§
            let before = atomicExchange(&heap[§place heads§ + §hash§ % §size heads§], row);
            atomicStore(&heap[§place next§ + row], before);
        }
        §end§
        §for grown§
        fn add§grown§(record: u32, row: u32) {
            §for held§
            §if wide§
            atomicStore(&heap[§place column§ + 2u * row], atomicLoad(&heap[record + §register§u]));
            atomicStore(&heap[§place column§ + 2u * row + 1u], atomicLoad(&heap[record + §register§u + 1u]));
            §else§
            atomicStore(&heap[§place column§ + row], atomicLoad(&heap[record + §register§u]));
            §end§
            §end§
            §for found§
            find§text§(row);
            §end§
            §if placed§
            let key = atomicLoad(&heap[record + 1u]);
            atomicStore(&heap[§place index§ + key], row);
            §end§
            §if listed§
            {
                let about = atomicLoad(&heap[record + 1u]);
                let before_ = atomicExchange(&heap[§place first§ + about], row);
                atomicStore(&heap[§place follower§ + row], before_);
                atomicAdd(&heap[§place count_of§ + about], 1u);
            }
            §end§
        }
        §end§
        // Records, words of a record, found, how many of each fact have rows, where the records of each begin in the log, first rows, log, lists of records, and for each how many there are and where.
        fn record_of(number: u32) -> u32 {
            var left = number;
            var list = 8u;
            loop {
                let count = at(list);
                if (left < count) { break; }
                left -= count;
                list += 2u;
            }
            return at(list + 1u) + left * script[1];
        }
        // The rows of a group are next to each other and in the order of their records. So they are in about the order in which rules went over theirs, which
        // makes less of a mess in memory, and less to do for whoever puts them in order.
        var<workgroup> kinds: array<u32, 64>;
        var<workgroup> begins: array<u32, 64>;
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let item = (group.y * 32768u + group.x) * 64u + member;
            var found = 0xffffffffu;
            if (item < at(0u)) { found = atomicLoad(&heap[at(2u) + item]); }
            var record = 0u;
            var kind = 0u;
            if (found != 0xffffffffu) {
                record = record_of(item);
                kind = atomicLoad(&heap[record]) & 127u;
            }
            kinds[member] = kind;
            workgroupBarrier();
            var before = 0u;
            var after = 0u;
            if (kind != 0u) {
                for (var i = 0u; i < member; i++) { if (kinds[i] == kind) { before++; } }
                if (before == 0u) {
                    for (var i = member; i < 64u; i++) { if (kinds[i] == kind) { after++; } }
                    begins[kind] = atomicAdd(&heap[at(3u) + kind - 1u], after);
                }
            }
            workgroupBarrier();
            if (kind == 0u) { return; }
            let fact = kind - 1u;
            let number = begins[kind] + before;
            let logged = atomicLoad(&heap[at(4u) + fact]) + number;
            let entry = at(6u) + logged * script[1];
            for (var j = 0u; j < script[1]; j++) { atomicStore(&heap[entry + j], atomicLoad(&heap[record + j])); }
            atomicStore(&heap[found], logged);
            let row = state[script[5] + fact] + number;
            switch (fact) {
                §for grown§
                case §grown§u: { add§grown§(record, row); }
                §end§
                default: { }
            }
        }
        """;

    /// <summary>What the kernels of the log have. Most often the words of all facts are at the same places. Then the loops over them are none.</summary>
    const string Records = Given + Script + """
        const none= 0xffffffffu;
        const claim = 0x80000000u;
        const stride = §record§u;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn mixed_with(hash: u32, word: u32) -> u32 {
            let mixed = (hash ^ word) * 0x9E3779B1u;
            return mixed ^ (mixed >> 15u);
        }
        fn hash_of(record: u32, fact: u32) -> u32 {
            let begin = record + §first§;
            let count = §count§;
            var hash = mixed_with(0u, fact);
            for (var i = 0u; i < count; i++) { hash = mixed_with(hash, atomicLoad(&heap[begin + i])); }
            return hash;
        }

        """;

    /// <summary>The first of equal records claims their place, if the log has none.</summary>
    static readonly string Claiming = Records + $$"""
        // Records, slots and how many, log, found, how many are new of each fact, how many each rule made, what is wrong with each fact, and for each list of records how many there are and where.
        var<workgroup> news: array<atomic<u32>, 64>;
        var<workgroup> mades: array<atomic<u32>, 256>;
        fn record_of(number: u32) -> u32 {
            var left = number;
            var list = 8u;
            loop {
                let count = at(list);
                if (left < count) { break; }
                left -= count;
                list += 2u;
            }
            return at(list + 1u) + left * stride;
        }
        fn look(row: u32) -> u32 {
            let record = record_of(row);
            let first = atomicLoad(&heap[record]);
            if (first == 0u) { return none; }
            let fact = (first & 127u) - 1u;
            if ((first & claim) != 0u) {
                atomicMax(&heap[at(7u) + fact], 2u);
                return none;
            }
            let rule = (first >> {{GpuAdvancing.RuleAt}}u) & 0x7fffffu;
            if (rule != 0u) { atomicAdd(&mades[rule - 1u], 1u); }
            let begin = §first§;
            let count = §count§;
            let others = §others§;
            let slots_ = at(1u);
            let size = state[script[1] + 1u];
            let log = at(2u);
            var place = hash_of(record, fact) % size;
            loop {
                var held = atomicLoad(&heap[slots_ + place]);
                if (held == none) {
                    let result = atomicCompareExchangeWeak(&heap[slots_ + place], none, claim | row);
                    if (result.exchanged) {
                        atomicAdd(&news[fact], 1u);
                        return slots_ + place;
                    }
                    held = result.old_value;
                    if (held == none) { continue; }
                }
                var other = log + held * stride;
                if (held >= claim) { other = record_of(held ^ claim); }
                var is_same = ((atomicLoad(&heap[other]) ^ first) & 127u) == 0u;
                for (var i = 0u; i < count && is_same; i++) { is_same = atomicLoad(&heap[other + begin + i]) == atomicLoad(&heap[record + begin + i]); }
                if (is_same) {
                    for (var i = count; i < count + others; i++) {
                        if (atomicLoad(&heap[other + begin + i]) != atomicLoad(&heap[record + begin + i])) { atomicMax(&heap[at(7u) + fact], 1u); }
                    }
                    return none;
                }
                place += 1u;
                if (place == size) { place = 0u; }
            }
            return none;
        }
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row < at(0u)) {
                let found = look(row);
                atomicStore(&heap[at(3u) + row], found);
            }
            workgroupBarrier();
            if (member < §facts§u) {
                let number = atomicLoad(&news[member]);
                if (number != 0u) { atomicAdd(&heap[at(4u) + member], number); }
            }
            for (var i = member; i < script[6]; i += 64u) {
                let number = atomicLoad(&mades[i]);
                if (number != 0u) { atomicAdd(&heap[at(5u) + i], number); }
            }
        }
        """;

    /// <summary>Puts all of the log into a larger table.</summary>
    const string Placing = Records + """
        // Records in the log, slots, log.
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row >= at(0u)) { return; }
            let slots_ = at(1u);
            let size = state[script[1] + 1u];
            let record = at(2u) + row * stride;
            var place = hash_of(record, (atomicLoad(&heap[record]) & 127u) - 1u) % size;
            loop {
                let result = atomicCompareExchangeWeak(&heap[slots_ + place], none, row);
                if (result.exchanged) { break; }
                if (result.old_value == none) { continue; }
                place += 1u;
                if (place == size) { place = 0u; }
            }
        }
        """;
}
