using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;
using Canopy.WebGpu;

namespace Canopy.Compiler.WebGpu;

/// <summary>What some part of all rules does, as the command says it.</summary>
readonly record struct WgslPart(bool HasFacts, bool GoesOn, bool HasLists);

/// <summary>
/// The kernels for a repeat whose rounds have the same few of them for all rules. The first parts of rules are one kernel, which goes over every use of every
/// new row. How many rows it finds for the second parts is added up, and each gets a thread of the next kernel, and so on. So none
/// waits for another that has more to do.
/// </summary>
sealed partial class WgslKernels
{
    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="given">The row counts of all there is to begin with.</param>
    /// <param name="uses">What the rows of each fact are for, and then those of all that is given.</param>
    /// <param name="recordWords">How many words say all of a fact.</param>
    public KernelReads AddAdvance(
        IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> first,
        out IReadOnlyList<int> given, out IReadOnlyList<int> uses, out IReadOnlyList<WgslPart> parts, out int recordWords)
    {
        int WordsOf(IEnumerable<int> columns) => columns.Sum(c => recorder.IsWide(c) ? 2 : 1);

        // Which words of a record tell facts apart, and how many follow that must be the same then. How deep a row is nested is after its columns, and says nothing about whether two are the same.
        List<(int First, int Count, int Others)> words = [.. facts.Select(f => f.Keys.Count > 0
            ? (1, WordsOf(f.Keys.Take(f.KeyColumns)), WordsOf(f.Keys.Skip(f.KeyColumns)))
            : (1 + WordsOf(f.Known), f.Identity, f.Held.Count - f.Identity))];
        var record = recordWords = 1 + facts.Max(f => WordsOf(f.Known) + f.Held.Count);
        recorder.Records = [.. facts.Select(f => new FactRecord(
            f.Known, [.. f.Known.Select((_, i) => 1 + WordsOf(f.Known.Take(i)))], [.. f.Held.Select((_, i) => 1 + WordsOf(f.Known) + i)], WordsOf(f.Known), f.Nesting))];
        given = [.. facts.Select(f => f.Candidates.Rows), .. first.Select(f => f.Rows)];
        List<IReadOnlyList<IReadOnlyList<FlowStage>>> sources =
        [
            .. facts.Select(f => (IReadOnlyList<IReadOnlyList<FlowStage>>)f.Uses),
            .. facts.Select((f, k) => (IReadOnlyList<IReadOnlyList<FlowStage>>)[[new((w, _) => { var (values, compared) = f.Candidate(w); w.Insert(k, values, compared); }, -1)]]),
            .. first.Select(f => (IReadOnlyList<IReadOnlyList<FlowStage>>)[f.Stages]),
        ];
        uses = [.. sources.Select(s => s.Count)];
        var all = sources.SelectMany(s => s).ToList();
        var most = all.Max(u => u.Count);
        parts = [.. Enumerable.Range(0, most).Select(p => new WgslPart(all.Any(u => u.Count == p + 1), all.Any(u => u.Count > p + 1), all.Any(u => u.Count > p + 1 && u[p + 1].Next >= 0)))];
        List<List<KernelWriter>> stages = [.. all.Select(u => u.Select((stage, number) => recorder.Record(w => stage.Body(w, [.. Enumerable.Range(0, number).Select(m => w.Named($"g{m}", Primitive.I32))]))).ToList())];
        List<List<KernelWriter>> indexes = [.. facts.Select(f => f.Indexes.ConvertAll(index => recorder.Record(w => [w.StoreKey(index.Columns, index.Words(w))])))];
        for (var p = 0; p < most; p++) AddPart(p);
        AddRows();
        AddClaims(words);
        return recorder.Bodies.ReadsOf([.. stages.SelectMany(s => s), .. indexes.SelectMany(i => i)], given);

        void Kernel(Func<CardText> text, bool isShared = false) => kernels.Add(() => (text(), isShared));

        // An item is a use of a new row, or a row that a part before has found. It says which part of which rule it is for, and which rows were met before.
        void AddPart(int number) => Kernel(() =>
        {
            var text = Begin();
            var bodies = new CardText();
            var members = Each(number - 1, m => $", m{m}: u32");
            for (var u = 0; u < all.Count; u++)
            {
                if (all[u].Count <= number) continue;
                var writer = stages[u][number];
                bodies.Fill($"fn run§n0§(row: u32{members}, one: u32) {{\n    let i = bitcast<i32>({(number == 0 ? "one" : "row")});\n", u);
                for (var m = 0; m < number; m++) bodies.Fill($"    let g{m} = bitcast<i32>({(m == number - 1 ? "one" : $"m{m}")});\n");
                Body(bodies, writer, Code(writer).ToList(), [], 1);
                if (all[u].Count == number + 1)
                {
                    bodies.Fill("}\n");
                    continue;
                }

                // Of rows that are found one after another it is counted how many there are, and another kernel writes them down.
                if (all[u][number + 1].Next is >= 0 and var next)
                    bodies.Fill("    next_list = slots + §n0§u;\n    for (var at_ = next_first; at_ != 0xffffffffu; at_ = heap[§p1§ + at_]) { next_count++; }\n", 2 * next, next);
                bodies.Fill("}\n");
            }

            text.Fill(Script + $"const uses = {all.Count}u;\nvar<private> record: array<u32, §n0§>;\nvar<private> next_first: u32;\nvar<private> next_count: u32;\nvar<private> next_list: u32;\nfn at(parameter: u32) -> u32 {{ return state[script[parameter]]; }}\n", record);
            text.Add(Called()).Add(bodies);
            text.Fill($"fn run(which: u32, row: u32{members}, one: u32) {{\n    switch (which) {{\n");
            for (var u = 0; u < all.Count; u++)
                if (all[u].Count > number) text.Fill($"        case §n0§u: {{ run§n0§(row{Each(number - 1, m => $", m{m}")}, one); }}\n", u);
            text.Fill("        default: { }\n    }\n}\n");
            if (number == 0) text.Fill($"const firsts = array<u32, {sources.Count}>({string.Join(", ", sources.Select((_, s) => $"{sources.Take(s).Sum(x => x.Count)}u"))});\n");
            text.Fill("""
                @compute @workgroup_size(64)
                fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
                    let item = (group.y * 32768u + group.x) * 64u + member;
                    if (item >= at(0u)) { return; }

                """);
            if (number == 0)
                text.Fill("""
                        // Every source of rows has as many items as it has rows, for each use.
                        var low = 0u;
                        var high = script[11];
                        while (high - low > 1u) {
                            let middle = (low + high) / 2u;
                            if (state[script[8] + middle] <= item) { low = middle; } else { high = middle; }
                        }
                        let left = item - state[script[8] + low];
                        let rows = state[script[10] + low];
                        let which = firsts[low] + left / rows;
                        let row = 0u;
                        let one = state[script[9] + low] + left % rows;

                    """);
            else
                text.Fill($$"""
                        let before = at(5u) + heap[at(6u) + item] * {{number + 2}}u;
                        let which = heap[before];
                        let row = heap[before + 1u];
                        let one = heap[at(7u) + item];
                    {{Each(number - 1, m => $"    let m{m} = heap[before + {3 + m}u];\n")}}
                    """);
            text.Fill($"    run(which, row{Each(number - 1, m => $", m{m}")}, one);\n");
            if (all.Any(u => u.Count > number + 1))
                text.Fill($$"""
                        heap[at(1u) + item] = next_first;
                        heap[at(2u) + item] = next_count;
                        if (next_count != 0u) {
                            let next = at(3u) + item * {{number + 3}}u;
                            heap[next] = which;
                            heap[next + 1u] = {{(number == 0 ? "one" : "row")}};
                            heap[next + 2u] = next_list;
                    {{Each(number, m => $"        heap[next + {3 + m}u] = {(m == number - 1 ? "one" : $"m{m}")};\n")}}
                        }

                    """);
            if (all.Any(u => u.Count == number + 1))
                text.Fill("""
                        let place = at(4u) + item * §n0§u;
                        if ((record[0] & 127u) == 0u) {
                            heap[place] = 0u;
                            return;
                        }
                        for (var j = 0u; j < §n0§u; j++) { heap[place + j] = record[j]; }

                    """, record);
            return text.Fill("}\n");
        });

        // Whoever claimed a place for a record gives the fact its row, and lets it be found.
        void AddRows() => Kernel(() =>
        {
            var text = Begin(isShared: true);
            var bodies = new CardText(Atomic);
            for (var k = 0; k < facts.Count; k++)
            {
                var (fact, layout) = (facts[k], facts[k].Layout);
                bodies.Fill("fn add§n0§(record: u32, row: u32) {\n", k);
                var at = 1;
                foreach (var column in fact.Known)
                {
                    if (!recorder.IsWide(column))
                    {
                        bodies.Fill("    heap[§p0§ + row] = heap[record + §n1§u];\n", column, at++);
                        continue;
                    }

                    bodies.Fill("    heap[§p0§ + 2u * row] = heap[record + §n1§u];\n    heap[§p0§ + 2u * row + 1u] = heap[record + §n2§u];\n", column, at, at + 1);
                    at += 2;
                }

                if (fact.Indexes.Count > 0) bodies.Fill("    let i = bitcast<i32>(row);\n");
                foreach (var (index, writer) in fact.Indexes.Zip(indexes[k]))
                {
                    bodies.Fill("    {\n");
                    Body(bodies, writer, Code(writer).ToList(), index.Columns, 2);
                    bodies.Fill("        let before = atomicExchange(&heap[§p0§ + ", index.Heads).Do(Act.Put, operands: writer.Lines.Given[0]).Fill(" % §s0§], row);\n        heap[§p1§ + row] = before;\n    }\n", index.Heads, index.Next);
                }

                if (layout.Index >= 0) bodies.Fill("    let key = heap[record + 1u];\n    heap[§p0§ + key] = row;\n", layout.Index);
                if (layout.First >= 0)
                    bodies.Fill("""
                            let key = heap[record + 1u];
                            let before_ = atomicExchange(&heap[§p0§ + key], row);
                            heap[§p1§ + row] = before_;
                            atomicAdd(&heap[§p2§ + key], 1u);

                        """, layout.First, layout.Next, layout.Count);
                bodies.Fill("}\n");
            }

            text.Fill(Shared + Script + "fn at(parameter: u32) -> u32 { return state[script[parameter]]; }\n").Add(Called()).Add(bodies);
            text.Fill("""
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
                    if (item < at(0u)) { found = heap[at(2u) + item]; }
                    var record = 0u;
                    var kind = 0u;
                    if (found != 0xffffffffu) {
                        record = record_of(item);
                        kind = heap[record] & 127u;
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
                    let logged = heap[at(4u) + fact] + number;
                    let entry = at(6u) + logged * script[1];
                    for (var j = 0u; j < script[1]; j++) { heap[entry + j] = heap[record + j]; }
                    heap[found] = logged;
                    let row = state[script[5] + fact] + number;
                    switch (fact) {

                """);
            for (var k = 0; k < facts.Count; k++) text.Fill("        case §n0§u: { add§n0§(record, row); }\n", k);
            return text.Fill("        default: { }\n    }\n}\n");
        }, isShared: true);

        // The first of equal records claims their place, if the log has none. Another kernel puts all of the log into a larger table.
        void AddClaims(IReadOnlyList<(int First, int Count, int Others)> about)
        {
            // Most often the words of all facts are at the same places. Then the loops over them are none.
            string Of(Func<(int First, int Count, int Others), int> which) =>
                about.All(w => which(w) == which(about[0])) ? $"{which(about[0])}u" : $"array<u32, {about.Count}>({string.Join(", ", about.Select(w => $"{which(w)}u"))})[fact]";
            var common = $$"""
                {{Script}}const none = 0xffffffffu;
                const claim = 0x80000000u;
                const stride = {{record}}u;
                fn at(parameter: u32) -> u32 { return state[script[parameter]]; }
                fn mixed_with(hash: u32, word: u32) -> u32 {
                    let mixed = (hash ^ word) * 0x9E3779B1u;
                    return mixed ^ (mixed >> 15u);
                }
                fn hash_of(record: u32, fact: u32) -> u32 {
                    let begin = record + {{Of(w => w.First)}};
                    let count = {{Of(w => w.Count)}};
                    var hash = mixed_with(0u, fact);
                    for (var i = 0u; i < count; i++) { hash = mixed_with(hash, atomicLoad(&heap[begin + i])); }
                    return hash;
                }

                """;
            var claims = Begin(isShared: true).Fill(Shared).Fill(common).Fill($$"""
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
                    let begin = {{Of(w => w.First)}};
                    let count = {{Of(w => w.Count)}};
                    let others = {{Of(w => w.Others)}};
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
                    if (member < {{facts.Count}}u) {
                        let number = atomicLoad(&news[member]);
                        if (number != 0u) { atomicAdd(&heap[at(4u) + member], number); }
                    }
                    for (var i = member; i < script[6]; i += 64u) {
                        let number = atomicLoad(&mades[i]);
                        if (number != 0u) { atomicAdd(&heap[at(5u) + i], number); }
                    }
                }

                """);
            Kernel(() => claims, isShared: true);
            Kernel(() => Begin(isShared: true).Fill(Shared).Fill(common).Fill("""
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

                """), isShared: true);
        }

        static string Each(int count, Func<int, string> text) => string.Concat(Enumerable.Range(0, Math.Max(count, 0)).Select(text));
    }
}
