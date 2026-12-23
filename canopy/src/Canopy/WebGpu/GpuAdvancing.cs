namespace Canopy.WebGpu;

/// <summary>
/// The commands for a repeat whose rounds have the same few kernels however many rules and facts it has. What rules find is first a record: which
/// fact it is, for which rule it counts, and its words. The records of all facts go through one hash table, and those that are new get a place in a
/// log of all, and a row in the table of their fact.
/// </summary>
/// <remarks>
/// Threads of WebGPU may not wait for each other, so one kernel writes the records, the next one lets the first of equal ones claim their place, and
/// a third one gives those their rows.
/// </remarks>
static class GpuAdvancing
{
    /// <summary>The first word of a record: the fact's number and one more, then the rule's and one more. The highest bit says that the row is nested too deep.</summary>
    public const int RuleAt = 8;

    const string Common = """
        @group(0) @binding(0) var<storage, read_write> heap: array<atomic<u32>>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        const none = 0xffffffffu;
        const claim = 0x80000000u;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        fn hash_word(hash: u32, word: u32) -> u32 {
            let mixed = (hash ^ word) * 0x9E3779B1u;
            return mixed ^ (mixed >> 15u);
        }
        fn hash_of(record: u32, facts: u32) -> u32 {
            let fact = atomicLoad(&heap[record]) & 127u;
            let about = facts + 3u * (fact - 1u);
            var hash = hash_word(0u, fact);
            for (var i = 0u; i < script[about + 1u]; i++) { hash = hash_word(hash, atomicLoad(&heap[record + script[about] + i])); }
            return hash;
        }

        """;

    /// <summary>Items, places, first rows, lists, words of an item, members. For what is found one after another: writes down all of it. An item says where the state has the column that leads on, or zero.</summary>
    public static readonly string Walk = Common + """
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let item = (group.y * 32768u + group.x) * 64u + member;
            if (item >= at(0u)) { return; }
            let list = atomicLoad(&heap[at(3u) + item * script[4] + 2u]);
            if (list == 0u) { return; }
            var row = atomicLoad(&heap[at(2u) + item]);
            let end = atomicLoad(&heap[at(1u) + item + 1u]);
            for (var place = atomicLoad(&heap[at(1u) + item]); place < end; place++) {
                atomicStore(&heap[at(5u) + place], row);
                row = atomicLoad(&heap[state[list] + row]);
            }
        }
        """;

    /// <summary>Records in the log, slots, log, words of a record, facts. Finds a place for each. No two are equal.</summary>
    public static readonly string Rehash = Common + """
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row >= at(0u)) { return; }
            let size = state[script[1] + 1u];
            var place = hash_of(at(2u) + row * script[3], 4u) % size;
            loop {
                let result = atomicCompareExchangeWeak(&heap[at(1u) + place], none, row);
                if (result.exchanged) { break; }
                if (result.old_value == none) { continue; }
                place += 1u;
                if (place == size) { place = 0u; }
            }
        }
        """;

    /// <summary>
    /// Records, slots, log, words of a record, found, how many are new of each fact, how many each rule made, what is wrong with each fact, how many lists of
    /// records there are, how many facts, rules. Then for each fact where the words begin that tell facts apart, how many these are, and how many more there are
    /// that must be the same then. And then for each list how many records it has, and where it is.
    /// The first of equal records claims their place, if the log has none.
    /// </summary>
    public static readonly string Claim = Common + $$"""
        var<workgroup> news: array<atomic<u32>, 256>;
        var<workgroup> mades: array<atomic<u32>, 256>;
        fn record_of(number: u32) -> u32 {
            var left = number;
            var list = {{FactsAt}}u + 3u * script[9];
            loop {
                let count = at(list);
                if (left < count) { break; }
                left -= count;
                list += 2u;
            }
            return at(list + 1u) + left * script[3];
        }
        fn look(row: u32) {
            let record = record_of(row);
            let first = atomicLoad(&heap[record]);
            atomicStore(&heap[at(4u) + row], none);
            if (first == 0u) { return; }
            let fact = (first & 127u) - 1u;
            if ((first & claim) != 0u) {
                atomicMax(&heap[at(7u) + fact], 2u);
                return;
            }
            let rule = (first >> {{RuleAt}}u) & 0x7fffffu;
            if (rule != 0u) { atomicAdd(&mades[rule - 1u], 1u); }
            let about = {{FactsAt}}u + 3u * fact;
            let begin = script[about];
            let count = script[about + 1u];
            let size = state[script[1] + 1u];
            var place = hash_of(record, {{FactsAt}}u) % size;
            loop {
                let result = atomicCompareExchangeWeak(&heap[at(1u) + place], none, claim | row);
                if (result.exchanged) {
                    atomicAdd(&news[fact], 1u);
                    atomicStore(&heap[at(4u) + row], at(1u) + place);
                    return;
                }
                let held = result.old_value;
                if (held == none) { continue; }
                var other = at(2u) + held * script[3];
                if (held >= claim) { other = record_of(held ^ claim); }
                var is_same = ((atomicLoad(&heap[other]) ^ first) & 127u) == 0u;
                for (var i = 0u; i < count && is_same; i++) { is_same = atomicLoad(&heap[other + begin + i]) == atomicLoad(&heap[record + begin + i]); }
                if (is_same) {
                    for (var i = count; i < count + script[about + 2u]; i++) {
                        if (atomicLoad(&heap[other + begin + i]) != atomicLoad(&heap[record + begin + i])) { atomicMax(&heap[at(7u) + fact], 1u); }
                    }
                    return;
                }
                place += 1u;
                if (place == size) { place = 0u; }
            }
        }
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let row = (group.y * 32768u + group.x) * 64u + member;
            if (row < at(0u)) { look(row); }
            workgroupBarrier();
            for (var i = member; i < script[9]; i += 64u) {
                let number = atomicLoad(&news[i]);
                if (number != 0u) { atomicAdd(&heap[at(5u) + i], number); }
            }
            for (var i = member; i < script[10]; i += 64u) {
                let number = atomicLoad(&mades[i]);
                if (number != 0u) { atomicAdd(&heap[at(6u) + i], number); }
            }
        }
        """;

    /// <summary>Where the script of <see cref="Claim"/> has the words of facts, and then the lists of records.</summary>
    const int FactsAt = 11;

    /// <summary>
    /// Whether this is before the first round, how many are new of each fact, how many of these have rows, where the records of each begin in the log, records in the log, how many
    /// were there before, columns of a source's numbers in the state: before, first row, rows, and facts, sources. Then for each source how many uses it has,
    /// and for a fact: known, whether its table must grow, one of its columns and how many words a row has there, or for what is there from the beginning, how many rows.
    /// Every new row is one of the next round. Says how much there is to do before each source, and after the last one in all.
    /// </summary>
    public static readonly string Settle = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        var<workgroup> amounts: array<u32, 256>;
        var<workgroup> news: array<u32, 256>;
        @compute @workgroup_size(256)
        fn main(@builtin(local_invocation_index) member: u32) {
            let is_first = script[0] != 0u;
            let facts = script[9];
            let sources = script[10];
            if (member < sources) {
                let about = 11u + 5u * member;
                var rows = 0u;
                var first = 0u;
                if (member < facts) {
                    let added = state[script[1]] + member;
                    rows = select(heap[added], 0u, is_first);
                    heap[added] = 0u;
                    heap[state[script[2]] + member] = 0u;
                    first = select(state[script[about + 1u]], 0u, is_first);
                    state[script[about + 1u]] = first + rows;
                    let column = script[about + 3u];
                    state[script[about + 2u]] = select(0u, 1u, is_first || first + rows > state[column + 1u] / script[about + 4u]);
                    news[member] = rows;
                } else if (is_first) {
                    rows = state[script[about + 1u]];
                }
                state[script[7] + member] = first;
                state[script[8] + member] = rows;
                amounts[member] = rows * script[about];
            }
            workgroupBarrier();
            if (member == 0u) {
                var before = 0u;
                for (var i = 0u; i < sources; i++) {
                    state[script[6] + i] = before;
                    before += amounts[i];
                    if (before >= 0x40000000u) {
                        state[0] = 1u;
                        state[6] = 0x40000000u;
                        break;
                    }
                }
                state[script[6] + sources] = before;
                var logged = select(state[script[4]], 0u, is_first);
                state[script[5]] = logged;
                for (var i = 0u; i < facts; i++) {
                    heap[state[script[3]] + i] = logged;
                    logged += news[i];
                }
                state[script[4]] = logged;
            }
        }
        """;

    /// <summary>
    /// Words in all, columns, and for each of these: old, new, what new words are, or that the old ones are there again and again. Goes on in larger columns with what
    /// was in the old ones. Columns that did not get larger have no new place.
    /// </summary>
    public static readonly string Enlarge = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            var word = (group.y * 32768u + group.x) * 64u + member;
            for (var i = 0u; i < script[1]; i++) {
                let new_ = script[3u + 3u * i];
                let size = state[new_ + 1u];
                if (word >= size) {
                    word -= size;
                    continue;
                }
                let old = script[2u + 3u * i];
                let had = state[old + 1u];
                let how = script[4u + 3u * i];
                var value = select(how, 0xffffffffu, how == AGAIN);
                if (word < had) { value = heap[state[old] + word]; }
                else if (how == AGAIN && had != 0u) { value = heap[state[old] + word % had]; }
                heap[state[new_] + word] = value;
                return;
            }
        }
        """.Replace("AGAIN", $"{Again}u");

    /// <summary>In place of a value for new words: each gets what the word had that it follows from, because there are a number of times as many lists now.</summary>
    public const int Again = 2;

    public static IReadOnlyList<string> All { get; } = [Walk, Rehash, Claim, Settle, Enlarge];
}
