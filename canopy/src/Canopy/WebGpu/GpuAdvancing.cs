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
    /// Leaves out what a part of rules has found too much. Items, the totals of what they lead to, how many of these there may be, how many of the items are left, what they lead to, up to
    /// which item of the first part everything is done, how many items the first of those has led to, how many columns there are that say which item of the part before each comes from,
    /// and these, the last one first. The items are in the order of those that they come from, so what is left out comes from the last ones, which are gone over again. The first one
    /// is done whatever it leads to, because otherwise nobody would get on.
    /// </summary>
    public static readonly string Limit = """
        @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
        @group(0) @binding(1) var<storage, read_write> state: array<u32>;
        @group(0) @binding(2) var<storage, read> script: array<u32>;
        @compute @workgroup_size(1)
        fn main() {
            let items = state[script[0]];
            let places = state[script[1]];
            let most = state[script[2]];
            var low = min(state[script[6]], items);
            var high = items;
            while (low < high) {
                let middle = low + (high - low + 1u) / 2u;
                if (heap[places + middle] <= most) { low = middle; } else { high = middle - 1u; }
            }
            state[script[3]] = low;
            state[script[4]] = heap[places + low];
            state[script[6]] = heap[places + min(state[script[6]], items)];
            if (low < items) {
                var from_ = low;
                for (var i = 0u; i < script[7]; i++) { from_ = heap[state[script[8u + i]] + from_]; }
                state[script[5]] = min(state[script[5]], from_);
            }
        }
        """;

    /// <summary>
    /// Whether this is before the first round, how many are new of each fact, how many of these have rows, where the records of each begin in the log, records in the log, how many
    /// were there before, columns of a source's numbers in the state: before, first row, rows, and facts, sources. Then columns of the facts' numbers: where new
    /// rows are put, how many rows a part of the next round may find, which is decided here, and the most words that the run may use. Then up to which of the last round's items
    /// everything was done, and how many items of each source are done of the rows that are being gone over. Then for each source how many uses it has,
    /// and for a fact: known, whether its table must grow, one of its columns and how many words a row has there, or for what is there from the beginning, how many rows.
    /// New rows are gone over in the next round, but no more of a fact than the memory has room for what they lead to, which is as many as there are
    /// <see cref="BytesForRow"/> in it. The others wait for later rounds, so that memory follows the rows there are and not how many are new at once.
    /// Says how much there is to do before each source, and after the last one in all.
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
            let allowed = state[script[13]];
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

                // A round that was cut goes on with the same rows where it was, and new ones wait until these are done. An item of which something was left out is done again, which
                // gives some facts a second time and changes nothing.
                var first = 0u;
                var rows = 0u;
                var done = 0u;
                if (!is_first) {
                    let before = state[script[6] + member];
                    first = state[script[7] + member];
                    rows = state[script[8] + member];
                    done = state[script[15] + member];
                    done += min(max(state[script[14]], before) - before, rows * script[about] - done);
                }
                if (done >= rows * script[about]) {
                    first += rows;
                    rows = min(total - first, max(allowed / BYTES_FOR_ROW, 1024u));
                    done = 0u;
                }
                state[script[15] + member] = done;
                state[script[7] + member] = first;
                state[script[8] + member] = rows;
                amounts[member] = rows * script[about] - done;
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

                // As many as four times the facts that there are, so that memory and rounds follow from the facts and not from how much memory a run was given, and at least so many
                // that rounds are worth their while. Where even all that the host allows is short, as many as fit in that beside the facts. A run that has less asks for more. If next to
                // nothing fits beside them, the run is told that it lacks memory, which is better than rounds that get nothing done.
                let free = allowed - min(allowed, WORDS_FOR_FACT * min(logged, 0x1000000u));
                state[script[12]] = max(min(max(4u * logged, FOUND_AT_LEAST), free / WORDS_FOR_FOUND), FOUND_AT_LEAST / 4u);
            }
        }
        """.Replace("BYTES_FOR_ROW", $"{BytesForRow}u").Replace("WORDS_FOR_FOUND", $"{WordsForFound}u").Replace("WORDS_FOR_FACT", $"{WordsForFact}u").Replace("FOUND_AT_LEAST", $"{FoundAtLeast}u").Replace("FIRST_SOURCE", "16u");

    /// <summary>
    /// How many words a row takes at most that a part of rules finds for the next part or for a fact: its row, its place, what the next part needs, a record and two to four
    /// places in the table by which facts are found. What rows lead to beyond what a round may find is left for the next one.
    /// </summary>
    public const int WordsForFound = 40;

    /// <summary>
    /// About how many words a fact takes for good: its record, its columns, and what finds it, some of which may be twice as long as it must be. Points-to rules had 21, of 3.2 million
    /// facts with those that only help to find others.
    /// </summary>
    public const int WordsForFact = 32;

    /// <summary>How many a part may find in any round for which there is memory.</summary>
    public const int FoundAtLeast = 1 << 20;

    /// <summary>For how many bytes that a run may use one new row of a fact is gone over in a round.</summary>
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

    public static IReadOnlyList<string> All { get; } = [Walk, Limit, Settle, Enlarge];
}
