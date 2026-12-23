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
    /// <summary>For each fact of a repeat: which word of its record says how deep the row is nested, and how deep it may be, or zero.</summary>
    IReadOnlyList<(int Word, int Most)> depths = [];

    /// <param name="first">What to do with the rows of rules that wait for no fact.</param>
    /// <param name="given">The row counts of all there is to begin with.</param>
    /// <param name="uses">What the rows of each fact are for, and then those of all that is given.</param>
    /// <param name="recordWords">How many words say all of a fact.</param>
    /// <param name="words">Which of these tell facts apart, and how many follow that must be the same then.</param>
    public KernelReads AddAdvance(
        IReadOnlyList<FlowFact> facts, IReadOnlyList<(int Rows, IReadOnlyList<FlowStage> Stages)> first,
        out IReadOnlyList<int> given, out IReadOnlyList<int> uses, out IReadOnlyList<WgslPart> parts, out int recordWords, out IReadOnlyList<(int First, int Count, int Others)> words)
    {
        int WordsOf(IEnumerable<int> columns) => columns.Sum(c => storage[c] == 'w' ? 2 : 1);

        // How deep a row is nested is after its columns, and says nothing about whether two are the same.
        words = [.. facts.Select(f => f.Keys.Count > 0
            ? (1, WordsOf(f.Keys.Take(f.KeyColumns)), WordsOf(f.Keys.Skip(f.KeyColumns)))
            : (1 + WordsOf(f.Known), f.Identity, f.Held.Count - f.Identity))];
        var record = recordWords = 1 + facts.Max(f => WordsOf(f.Known) + f.Held.Count);
        depths = [.. facts.Select(f => (WordsOf(f.Known), f.Nesting))];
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
        var (reads, looked) = (new SortedSet<int>(), new SortedSet<int>(given));
        for (var p = 0; p < most; p++) AddPart(p);
        AddRows();
        return new(reads, looked);

        void Note(WgslWriter writer)
        {
            reads.UnionWith(writer.Reads);
            looked.UnionWith(writer.Counts);
        }

        // An item is a use of a new row, or a row that a part before has found. It says which part of which rule it is for, and which rows were met before.
        void AddPart(int number)
        {
            var text = Begin();
            var bodies = new CardText();
            var members = Each(number - 1, m => $", m{m}: u32");
            for (var u = 0; u < all.Count; u++)
            {
                if (all[u].Count <= number) continue;
                var writer = new WgslWriter(layouts, this);
                all[u][number].Body(writer, [.. Enumerable.Range(0, number).Select(m => new Leaf($"g{m}", Primitive.I32))]);
                Note(writer);
                bodies.Fill($"fn run§n0§(row: u32{members}, one: u32) {{\n    let i = bitcast<i32>({(number == 0 ? "one" : "row")});\n", u);
                for (var m = 0; m < number; m++) bodies.Fill($"    let g{m} = bitcast<i32>({(m == number - 1 ? "one" : $"m{m}")});\n");
                Body(bodies, writer, [], 1);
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
            text.Add(called).Add(bodies);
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
            Finish(text.Fill("}\n"));
        }

        // Whoever claimed a place for a record gives the fact its row, and lets it be found.
        void AddRows()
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
                    if (storage[column] != 'w')
                    {
                        bodies.Fill("    heap[§p0§ + row] = heap[record + §n1§u];\n", column, at++);
                        continue;
                    }

                    bodies.Fill("    heap[§p0§ + 2u * row] = heap[record + §n1§u];\n    heap[§p0§ + 2u * row + 1u] = heap[record + §n2§u];\n", column, at, at + 1);
                    at += 2;
                }

                if (fact.Indexes.Count > 0) bodies.Fill("    let i = bitcast<i32>(row);\n");
                foreach (var index in fact.Indexes)
                {
                    var writer = new WgslWriter(layouts, this);
                    var hash = writer.Store(index.Columns, index.Words(writer));
                    Note(writer);
                    bodies.Fill("    {\n");
                    Body(bodies, writer, index.Columns, 2);
                    bodies.Fill("        let before = atomicExchange(&heap[§p0§ + ", index.Heads).Do(Act.Put, operands: hash).Fill(" % §s0§], row);\n        heap[§p1§ + row] = before;\n    }\n", index.Heads, index.Next);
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

            text.Fill(Shared + Script + "fn at(parameter: u32) -> u32 { return state[script[parameter]]; }\n").Add(called).Add(bodies);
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
                @compute @workgroup_size(64)
                fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
                    let item = (group.y * 32768u + group.x) * 64u + member;
                    if (item >= at(0u)) { return; }
                    let found = heap[at(2u) + item];
                    if (found == 0xffffffffu) { return; }
                    let record = record_of(item);
                    let fact = (heap[record] & 127u) - 1u;
                    let number = atomicAdd(&heap[at(3u) + fact], 1u);
                    let logged = heap[at(4u) + fact] + number;
                    let entry = at(6u) + logged * script[1];
                    for (var j = 0u; j < script[1]; j++) { heap[entry + j] = heap[record + j]; }
                    heap[found] = logged;
                    let row = state[script[5] + fact] + number;
                    switch (fact) {

                """);
            for (var k = 0; k < facts.Count; k++) text.Fill("        case §n0§u: { add§n0§(record, row); }\n", k);
            Finish(text.Fill("        default: { }\n    }\n}\n"), isShared: true);
        }

        static string Each(int count, Func<int, string> text) => string.Concat(Enumerable.Range(0, Math.Max(count, 0)).Select(text));
    }
}
