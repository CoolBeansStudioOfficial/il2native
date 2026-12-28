namespace Canopy.WebGpu;

/// <summary>
/// The commands for a repeat whose rounds have the same few kernels however many rules and facts it has. What rules find is first a record: which
/// fact it is, for which rule it counts, and its words. The records of all facts go through one hash table, and those that are new get a place in a
/// log of all, and a row in the table of their fact.
/// </summary>
/// <remarks>
/// Threads of WebGPU may not wait for each other, so one kernel writes the records, the next one lets the first of equal ones claim their place, and
/// a third one gives those their rows. What these do depends on the facts, so the generator writes them. Here is what is the same for all repeats.
/// </remarks>
static class GpuAdvancing
{
    /// <summary>The first word of a record: the fact's number and one more, then the rule's and one more. The highest bit says that the row is nested too deep.</summary>
    public const int RuleAt = 8;

    /// <summary>Items, places, first rows, lists, words of an item, members. For what is found one after another: writes down all of it. An item says where the state has the column that leads on, or zero.</summary>
    public static readonly string Walk = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
        @compute @workgroup_size(64)
        fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
            let item = (group.y * 32768u + group.x) * 64u + member;
            if (item >= at(0u)) { return; }
            let list = heap[at(3u) + item * script[4] + 2u];
            if (list == 0u) { return; }
            var row = heap[at(2u) + item];
            let end = heap[at(1u) + item + 1u];
            for (var place = heap[at(1u) + item]; place < end; place++) {
                heap[at(5u) + place] = row;
                row = heap[state[list] + row];
            }
        }
        """;

    /// <summary>
    /// Whether this is before the first round, how many are new of each fact, how many of these have rows, where the records of each begin in the log, records in the log, how many
    /// were there before, columns of a source's numbers in the state: before, first row, rows, and facts, sources. Then columns of the facts' numbers: where new
    /// rows are put, how many of each source have been gone over, and the most bytes that the run may use. Then how many rows of each source a round takes, and how many a part may
    /// find from them, which both are decided here. Then for each source how many uses it has,
    /// and for a fact: known, whether its table must grow, one of its columns and how many words a row has there, or for what is there from the beginning, how many rows.
    /// New rows are gone over in the next round, but no more of a fact than the memory has room for what they lead to, which is as many as there are
    /// <see cref="BytesForRow"/> in it. The others wait for later rounds, so that memory follows the rows there are and not how many are new at once. If a part of the last round has
    /// found more than it may, which the numbers after the sources say, the same rows are gone over again, but fewer of them at once.
    /// Says how much there is to do before each source, and after the last one in all.
    /// </summary>
    public static readonly string Settle = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        var<workgroup> amounts: array<u32, 256>;
        var<workgroup> news: array<u32, 256>;
        var<workgroup> portion: vec2<u32>;

        // How many rows of each source this round takes, and whether it takes those of the last one again, because they led to more than there is room for.
        fn decide(is_first: bool, sources: u32) -> vec2<u32> {
            // As many as four times the facts that there are, so that memory and rounds follow from the facts and not from how much memory a run was given, and at least so many
            // that rounds are worth their while. Where even all that the host allows is short, as many as fit in that beside the facts. A run that has less than this asks for more.
            let facts_there = select(state[script[4]], 0u, is_first);
            let allowed = state[script[13]];
            let free = allowed - min(allowed, WORDS_FOR_FACT * min(facts_there, 0x1000000u));
            let room = max(min(max(4u * facts_there, FOUND_AT_LEAST), free / WORDS_FOR_FOUND), 4096u);
            let largest = max(state[script[13]] / BYTES_FOR_ROW, 1024u);
            var limit = state[script[14]];
            var is_over = false;
            if (is_first) {
                limit = largest;
            } else {
                let parts = FIRST_SOURCE + 5u * sources;
                var most = 0u;
                for (var i = 0u; i < script[parts]; i++) { most = max(most, state[script[parts + 1u + i]]); }
                is_over = most > state[script[15]];
                if (is_over) {
                    var taken = 0u;
                    for (var i = 0u; i < sources; i++) { taken = max(taken, state[script[8] + i]); }
                    limit = max(u32(0.5 * f32(min(taken, limit)) * f32(room) / f32(most)), 1u);
                } else if (most < room / 4u) {
                    limit = min(2u * limit, largest);
                }
            }
            state[script[14]] = limit;
            // One row alone may lead to more. Then only the memory says whether it fits.
            state[script[15]] = select(room, 0xffffffffu, limit == 1u);
            return vec2<u32>(limit, select(0u, 1u, is_over));
        }

        @compute @workgroup_size(256)
        fn main(@builtin(local_invocation_index) member: u32) {
            let is_first = script[0] != 0u;
            let facts = script[9];
            let sources = script[10];
            if (member == 0u) { portion = decide(is_first, sources); }
            let taking = workgroupUniformLoad(&portion);
            if (member < sources) {
                let about = FIRST_SOURCE + 5u * member;
                var total = state[script[about + 1u]];
                if (member < facts) {
                    let added = state[script[1]] + member;
                    let rows = select(heap[added], 0u, is_first);
                    heap[added] = 0u;
                    heap[state[script[2]] + member] = 0u;
                    if (is_first) { total = 0u; }
                    state[script[11] + member] = total;
                    total += rows;
                    state[script[about + 1u]] = total;
                    let column = script[about + 3u];
                    state[script[about + 2u]] = select(0u, 1u, is_first || total > state[column + 1u] / script[about + 4u]);
                    news[member] = rows;
                }

                // Rows that are gone over again may give facts a second time, which changes nothing.
                var first = select(state[script[12] + member], state[script[7] + member], taking.y != 0u);
                if (is_first) { first = 0u; }
                let rows = min(total - first, taking.x);
                state[script[12] + member] = first + rows;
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
        """.Replace("BYTES_FOR_ROW", $"{BytesForRow}u").Replace("WORDS_FOR_FOUND", $"{WordsForFound}u").Replace("WORDS_FOR_FACT", $"{WordsForFact}u").Replace("FOUND_AT_LEAST", $"{FoundAtLeast}u").Replace("FIRST_SOURCE", "16u");

    /// <summary>
    /// How many words a row takes at most that a part of rules finds for the next part or for a fact: its row, its place, what the next part needs, a record and two to four
    /// places in the table by which facts are found. If rows lead to more of them than a round may find, it ends there, and the next one takes fewer of those rows.
    /// </summary>
    public const int WordsForFound = 40;

    /// <summary>
    /// About how many words a fact takes for good: its record, its columns, and what finds it, all of which may be twice as long as they must be. Points-to rules had 84.
    /// </summary>
    public const int WordsForFact = 100;

    /// <summary>How many a part may find in any round for which there is memory.</summary>
    public const int FoundAtLeast = 1 << 20;

    /// <summary>For how many bytes that a run may use one new row of a fact is gone over in the first round. After that, what rows have led to says how many are.</summary>
    public const int BytesForRow = 1 << 10;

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
                let new_ = script[3u + 4u * i];
                let made = script[5u + 4u * i];
                var size = state[new_ + 1u];
                if (made != 0u) { size = state[made + 2u]; }
                if (word >= size) {
                    word -= size;
                    continue;
                }
                let old = script[2u + 4u * i];
                var had = state[old + 1u];
                // A column of rows that got longer where it is has its old words already, and only the new ones are written.
                if (made != 0u) {
                    had = state[made + 1u];
                    if (state[new_ + 1u] == 0u) { word += had; }
                }
                let how = script[4u + 4u * i];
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

    public static IReadOnlyList<string> All { get; } = [Walk, Settle, Enlarge];
}
