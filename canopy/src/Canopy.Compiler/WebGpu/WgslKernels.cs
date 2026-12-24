using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.WebGpu;

/// <summary>
/// The WebGPU back end's kernels, as WGSL over one heap of 32-bit words. A second buffer holds the run's state: row
/// counts, and where each column is and how many words it has.
/// </summary>
sealed partial class WgslKernels(KernelRecorder recorder) : CardKernels
{
    /// <summary>Where row counts begin in the state. <c>Canopy.WebGpu.State</c> has the same number, and <c>WgslCode</c>.</summary>
    const int FirstCount = 16;

    /// <summary>What writes each kernel once the lines of all bodies are there.</summary>
    readonly List<Func<(CardText Text, bool IsShared)>> kernels = [];

    /// <summary>The functions that it calls, by the numbers of their bodies.</summary>
    readonly HashSet<int> functions = [];

    /// <summary>The sets that it has a function for.</summary>
    readonly SortedSet<int> sets = [];

    /// <summary>What a kernel begins with that has a thread for each row.</summary>
    const string Main = "@compute @workgroup_size(64)\nfn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n";

    const string RowOfMain = "    let row = (group.y * 32768u + group.x) * 64u + member;\n    if (row >= §r0§) { return; }\n";

    const string Script = "@group(0) @binding(2) var<storage, read> script: array<u32>;\n";

    /// <summary>Begins another kernel.</summary>
    /// <param name="isShared">Whether threads work with what others change. Then all it does with the heap is atomic.</param>
    CardText Begin(bool isShared = false)
    {
        functions.Clear();
        sets.Clear();
        isAtomic = isShared;
        return New();
    }

    bool isAtomic;

    CardText New() => new(isAtomic ? Atomic : null);

    KernelReads Later(Func<CardText> kernel, IEnumerable<KernelWriter> parts, IEnumerable<int>? counts = null, bool isShared = false)
    {
        kernels.Add(() => (kernel(), isShared));
        return recorder.Bodies.ReadsOf(parts, counts ?? []);
    }

    /// <summary>What a body does, with the functions that it calls among those of the kernel.</summary>
    IEnumerable<CodeLine> Code(KernelWriter body)
    {
        sets.UnionWith(body.Lines.Sets);
        functions.UnionWith(body.Lines.Functions);
        return body.Lines.Code.Select(l => l.Do == Act.Call ? l with { A = recorder.Bodies[l.A].Rank } : l);
    }

    /// <summary>Names the columns that a writer needs, and adds what it wrote.</summary>
    /// <param name="code">What <see cref="Code"/> gave for it before the kernel's text began, because functions come before that.</param>
    static void Body(CardText text, KernelWriter writer, IEnumerable<CodeLine> code, IEnumerable<int> also, int depth)
    {
        foreach (var column in writer.Lines.Names.Concat(also).Distinct()) text.Do(Act.NamePlace, column, depth: depth);
        foreach (var column in writer.Lines.Sizes) text.Do(Act.NameSize, column, depth: depth);
        text.Add(code, depth);
    }

    public override KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = recorder.Record(body);
        return Later(() =>
        {
            var text = Begin();
            var code = Code(writer).ToList();
            text.Add(Called()).Fill(Main + RowOfMain + "    let i = bitcast<i32>(row);\n", rows);
            Body(text, writer, code, writes, 1);
            return text.Fill("}\n");
        }, [writer]);
    }

    /// <summary>
    /// Adds a kernel that goes over the rows of several parts. Rows read what others mark meanwhile, so all it does with
    /// the heap is atomic.
    /// </summary>
    KernelReads AddSweep(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<int> marks, bool isCount, Action<CardText>? before = null)
    {
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return Later(() =>
        {
            var text = Begin(isShared: true);
            var codes = writers.ConvertAll(w => Code(w).ToList());

            // The rows of one workgroup are counted in its own memory first.
            text.Fill(Shared);
            before?.Invoke(text);
            text.Add(Called()).Fill(isCount ? "var<workgroup> numbers: array<atomic<u32>, §n0§>;\nfn look(group: vec3<u32>, member: u32) {\n" : Main, parts.Count)
                .Fill("    var row = (group.y * 32768u + group.x) * 64u + member;\n");
            for (var i = 0; i < parts.Count; i++)
            {
                text.Fill("    if (row < §r0§) {\n        let i = bitcast<i32>(row);\n", parts[i].Rows);
                Body(text, writers[i], codes[i], marks, 2);
                text.Fill("        return;\n    }\n    row -= §r0§;\n", parts[i].Rows);
            }

            text.Fill("}\n");
            if (isCount)
                text.Fill(Main + """
                        look(group, member);
                        workgroupBarrier();
                        if (member >= §n0§u) { return; }
                        let number = atomicLoad(&numbers[member]);
                        if (number != 0u) { atomicAdd(&heap[§p1§ + member], number); }
                    }

                    """, parts.Count, marks[0]);
            return text;
        }, writers, parts.Select(p => p.Rows), isShared: true);
    }

    public override KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows, IReadOnlyList<int>? changes = null, bool isShared = false) =>
        AddStage(body, writes, -1, rows, changes, isShared);

    /// <param name="made">If the body counts what it makes: the column for that.</param>
    KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int made, int rows, IReadOnlyList<int>? changes = null, bool isShared = false)
    {
        var writer = recorder.Record(body, changes);
        return Later(() =>
        {
            var text = Begin(isShared);
            if (isShared) text.Fill(Shared);
            Stage(text, writer, [.. writes, .. changes ?? []]);
            text.Fill(Main + RowOfMain, rows);
            foreach (var column in writes) text.Fill("    heap[§p0§ + row] = 0u;\n", column);
            text.Fill("    each(bitcast<i32>(row));\n");
            if (made >= 0) text.Fill("    heap[§p0§ + row] = made;\n", made);
            return text.Fill("}\n");
        }, [writer], isShared: isShared);
    }

    public override (KernelReads Counting, KernelReads Storing) AddEmplace(Func<KernelWriter, IReadOnlyList<Leaf>> body, IReadOnlyList<int> writes, int sizes, int rows)
    {
        var counting = AddStage(
            w =>
            {
                body(w);
                w.CountMade();
            }, [], sizes, rows);

        // Each row stores from the place that the script says on.
        var writer = recorder.Record(w =>
        {
            w.StoreMade(writes, body(w));
            w.CountMade();
        });
        return (counting, Later(() =>
        {
            var text = Begin().Fill(Script);
            Stage(text, writer, writes);
            return text.Fill(Main + RowOfMain + "    made = heap[state[script[0]] + row];\n    each(bitcast<i32>(row));\n}\n", rows);
        }, [writer]));
    }

    /// <summary>Adds a function that does what there is to do for a row.</summary>
    void Stage(CardText text, KernelWriter writer, IReadOnlyList<int> writes)
    {
        var code = Code(writer).ToList();
        text.Fill("var<private> made: u32;\n").Add(Called()).Fill("fn each(i: i32) {\n");
        Body(text, writer, code, writes, 1);
        text.Fill("}\n");
    }

    public override (bool LeavesOut, bool GoesOver) IsPartial(Action<KernelWriter> body)
    {
        var writer = recorder.Try(body);
        return (writer.HasRequired, writer.GoesOver);
    }

    public override KernelReads AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next)
    {
        var writer = recorder.Record(w => [w.StoreKey(columns, words(w))]);
        return Later(() =>
        {
            var text = Begin(isShared: true);
            var code = Code(writer).ToList();
            text.Fill(Shared + Script).Add(Called()).Fill(Main + """
                    let place = (group.y * 32768u + group.x) * 64u + member;
                    if (place >= state[script[0]]) { return; }
                    let row = place + state[script[1]];
                    let i = bitcast<i32>(row);

                """);
            Body(text, writer, code, columns, 1);
            return text.Fill("    let before = atomicExchange(&heap[§p0§ + ", heads).Do(Act.Put, operands: writer.Lines.Given[0]).Fill(" % §s0§], row);\n    atomicStore(&heap[§p1§ + row], before);\n}\n", heads, next);
        }, [writer], isShared: true);
    }

    const string Shared = "// shared\n";

    /// <summary>The functions that mark a row of each fact.</summary>
    static void Marks(CardText text, IReadOnlyList<Spreading> facts, int changed)
    {
        foreach (var fact in facts)
        {
            text.Fill(fact.Words >= 0 ? "fn mark§n0§(row: u32, value: u32) {\n" : "fn mark§n0§(row: u32) {\n", fact.Known)
                .Fill("    if (row >= §r0§) { return; }\n    let bit = 1u << (row & 31u);\n    let word = row >> 5u;\n", fact.Rows);

            // A row may have its bit a little before its value is seen. Until then the value is the worst there is, and whoever
            // reads it goes over the row again once the better one is there.
            if (fact.Words >= 0)
                text.Fill(
                    fact.IsSmallest
                        ? "    let before = atomicMin(&heap[§p0§ + row], value);\n    let had = (atomicOr(&heap[§p1§ + word], bit) & bit) != 0u;\n    if (had && before <= value) { return; }\n"
                        : "    let before = atomicMax(&heap[§p0§ + row], value);\n    let had = (atomicOr(&heap[§p1§ + word], bit) & bit) != 0u;\n    if (had && before >= value) { return; }\n",
                    fact.Words, fact.Known);
            else
                text.Fill("    if ((atomicLoad(&heap[§p0§ + word]) & bit) != 0u) { return; }\n    if ((atomicOr(&heap[§p0§ + word], bit) & bit) != 0u) { return; }\n", fact.Known);
            if (fact.Uses.Count > 0) text.Fill("    atomicOr(&heap[select(§p0§, §p1§, phase == 0u) + word], bit);\n    atomicOr(&heap[§p2§], 1u);\n", fact.Next[0], fact.Next[1], changed);
            text.Fill("}\n");
        }
    }

    public override KernelReads AddCount(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, int numbers, int rows) => AddSweep(parts, [numbers], isCount: true);

    public override KernelReads AddFirst(
        IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts, int changed, int rows) =>
        AddSweep(parts, [], isCount: false, text => Marks(text.Fill("const phase = 1u;\n"), facts, changed));

    /// <summary>
    /// How many rows a thread goes on with by itself in one round. Over a road graph of a million rows 32 to 64 took 10 ms, 128 took 14
    /// and 256 took 21, because others then wait for whoever has the most.
    /// </summary>
    const int StepsAlone = 64;

    /// <summary>
    /// Adds a kernel in which each workgroup takes 512 rows of a fact, counts what waits for those that are new, and
    /// shares that out evenly among its members. A thread then goes on with what it finds for a while, so that a round gets many
    /// steps ahead and not one. Rows that many wait for, and what a thread does not get to, are left to the next round.
    /// </summary>
    public override bool HasShortcuts(IReadOnlyList<Spreading> given) => true;

    public override KernelReads AddLinks(Func<KernelWriter, IReadOnlyList<Leaf>> link)
    {
        // Its script: links, where all links are, how many are before these, the numbers of the first rows of the fact that it waits for and of the one it
        // gives, and how many rows those have.
        var writer = recorder.Record(link);
        return Later(() =>
        {
            var text = Begin();
            var code = Code(writer).ToList();
            var leaves = writer.Lines.Given;
            text.Fill(Script).Add(Called()).Fill(Main + "    let row = (group.y * 32768u + group.x) * 64u + member;\n    if (row >= state[script[0]]) { return; }\n    let i = bitcast<i32>(row);\n");
            Body(text, writer, code, [], 1);
            text.Fill("    let link = state[script[1]] + 5u * (state[script[2]] + row);\n    let from_ = bitcast<u32>(").Do(Act.Put, operands: leaves[0]).Fill(");\n    let to_ = bitcast<u32>(").Do(Act.Put, operands: leaves[1])
                .Fill(");\n    let own = from_ + state[script[3]];\n    let other = to_ + state[script[4]];\n    heap[link] = own;\n")
                .Fill("    heap[link + 1u] = select(0xffffffffu, other, from_ < state[script[5]] && to_ < state[script[6]] && own != other);\n");
            for (var i = 2; i < 5; i++) text.Fill("    heap[link + §n0§u] = ", i).Do(Act.Put, operands: leaves[i]).Fill(";\n");
            return text.Fill("}\n");
        }, [writer]);
    }

    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing)
    {
        var facts = given.Where(f => f.Uses.Count > 0).ToList();
        List<Spreading> all = [.. facts, .. given.Except(facts)];
        var writers = facts.SelectMany(f => f.Uses).Where(u => u.Target < 0).ToDictionary(u => u, u => recorder.Record(u.Body!));
        var reads = Later(() =>
        {
            var text = Begin(isShared: true);
            CardText bodies = new(Atomic), degrees = new(Atomic);
            degrees.Fill("fn waiting(part: u32, row: u32) -> u32 {\n    switch (part) {\n");
            bodies.Fill("fn spread(part: u32, row: u32, first: u32) {\n    var left = first;\n    switch (part) {\n");
            for (var i = 0; i < facts.Count; i++)
            {
                degrees.Fill("        case §n0§u: {\n            if (row >= §r1§) { return 0u; }\n            return 0u", i, facts[i].Rows);
                bodies.Fill("        case §n0§u: {\n", i);
                foreach (var use in facts[i].Uses)
                {
                    var value = use.Members < 0 ? "row" : "heap[§p1§ + place]";
                    degrees.Fill(use.Start < 0 ? " + 1u" : " + heap[§p0§ + row + 1u] - heap[§p0§ + row]", use.Start);
                    bodies.Fill("            {\n")
                        .Fill(use.Start < 0
                            ? "                let begin = row;\n                let count = 1u;\n"
                            : "                let begin = heap[§p0§ + row];\n                let count = heap[§p0§ + row + 1u] - begin;\n", use.Start)
                        .Fill("                if (left < count) {\n                    let place = begin + left;\n");
                    if (use.Target >= 0)
                    {
                        var target = all.FindIndex(f => f.Known == use.Target);
                        bodies.Fill($"                    chase(§n0§u, {value});\n", target, use.Members);
                    }
                    else
                    {
                        var writer = writers[use];
                        var code = Code(writer).ToList();
                        bodies.Fill($"                    let i = bitcast<i32>({value});\n", 0, use.Members);
                        Body(bodies, writer, code, [], 5);
                    }

                    bodies.Fill("                    return;\n                }\n                left -= count;\n            }\n");
                }

                if (passing > 0)
                {
                    degrees.Fill(" + shortcuts_of(§n0§u, row)", i);
                    if (facts[i].Words < 0) bodies.Fill("            go_far(§n0§u, row, left, 0u);\n", i);
                    else bodies.Fill(facts[i].IsSmallest ? "            go_far(§n0§u, row, left, heap[§p1§ + row]);\n" : "            go_far(§n0§u, row, left, ~heap[§p1§ + row]);\n", i, facts[i].Words);
                }

                degrees.Fill(";\n        }\n");
                bodies.Fill("        }\n");
            }

            degrees.Fill("        default: { return 0u; }\n    }\n}\n");
            bodies.Fill("        default: { }\n    }\n}\n");
            bodies.Fill("fn fresh(part: u32, row: u32) -> bool {\n    let bit = 1u << (row & 31u);\n    let word = row >> 5u;\n    switch (part) {\n");
            for (var i = 0; i < all.Count; i++)
                bodies.Fill("""
                            case §n0§u: {
                                if (row >= §r1§) { return false; }
                                if ((atomicLoad(&heap[§p2§ + word]) & bit) != 0u) { return false; }
                                return (atomicOr(&heap[§p2§ + word], bit) & bit) == 0u;
                            }

                    """, i, all[i].Rows, all[i].Known);
            bodies.Fill("        default: { return false; }\n    }\n}\nfn enlist(part: u32, row: u32) {\n    let bit = 1u << (row & 31u);\n    let word = row >> 5u;\n    switch (part) {\n");
            for (var i = 0; i < facts.Count; i++)
                bodies.Fill("        case §n0§u: { atomicOr(&heap[select(§p1§, §p2§, phase == 0u) + word], bit); }\n", i, facts[i].Next[0], facts[i].Next[1]);
            bodies.Fill("        default: { }\n    }\n    atomicOr(&heap[§p0§], 1u);\n}\n", changed).Fill("""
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
                        if (step >= §n0§u) {
                            enlist(next.x, next.y);
                            continue;
                        }
                        let count = waiting(next.x, next.y);
                        for (var i = 0u; i < count; i++) { spread(next.x, next.y, i); }
                    }
                }

                """, StepsAlone);
            text.Fill(Shared + Script + "var<private> phase: u32;\n");
            Marks(text, all, changed);
            if (passing > 0)
            {
                text.Fill(Canopy.WebGpu.GpuShortcuts.Along + "fn come(to_: u32, word: u32) {\n");
                for (var i = 0; i < facts.Count; i++)
                {
                    text.Fill("    if (to_ - state[script[§n0§]] < §r1§) {\n", 4 + i, facts[i].Rows);
                    if (facts[i].Words < 0) text.Fill("        chase(§n0§u, to_ - state[script[§n1§]]);\n", i, 4 + i);
                    else text.Fill(facts[i].IsSmallest ? "        mark§n0§(to_ - state[script[§n1§]], word);\n" : "        mark§n0§(to_ - state[script[§n1§]], ~word);\n", facts[i].Known, 4 + i);
                    text.Fill("        return;\n    }\n");
                }

                text.Fill("}\n");
            }

            text.Add(Called()).Add(degrees).Add(bodies).Fill("""
                var<workgroup> before: array<u32, 512>;
                var<workgroup> sums: array<u32, 64>;
                var<workgroup> everything: u32;

                @compute @workgroup_size(64)
                fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
                    phase = script[0];

                """).Fill(passing > 0 ? Canopy.WebGpu.GpuShortcuts.FindShortcuts : "").Fill("""
                    var number = group.y * 32768u + group.x;
                    var part = 1000u;
                    var next = 0u;
                    var words = 0u;

                """);
            for (var i = 0; i < facts.Count; i++)
                text.Fill("""
                        if (part == 1000u) {
                            let rows = §r1§;
                            let groups = (rows + 511u) / 512u;
                            if (number < groups) {
                                part = §n0§u;
                                next = select(§p2§, §p3§, phase == 1u);
                                words = (rows + 31u) / 32u;
                            } else {
                                number -= groups;
                            }
                        }

                    """, i, facts[i].Rows, facts[i].Next[0], facts[i].Next[1]);
            text.Fill("""
                    let word = number * 16u + member / 4u;
                    let first = (member & 3u) * 8u;
                    var bits = 0u;
                    if (word < words) { bits = (heap[next + word] >> first) & 255u; }
                    var sum = 0u;
                    for (var i = 0u; i < 8u; i++) {
                        if ((bits & (1u << i)) != 0u) { sum += waiting(part, word * 32u + first + i); }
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
                        if (heap[next + word] != 0u) { atomicStore(&heap[next + word], 0u); }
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

                """);
            return text;
        }, writers.Values, given.Select(f => f.Rows), isShared: true);
        return reads with { Columns = reads.Columns.With(facts.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0)) };
    }

    /// <summary>The same text with every read of the heap atomic.</summary>
    internal static string Atomic(string text)
    {
        const string Read = "heap[";
        var result = new StringBuilder();
        var at = 0;
        while (text.IndexOf(Read, at, StringComparison.Ordinal) is >= 0 and var next)
        {
            result.Append(text, at, next - at);
            var (end, depth) = (next + Read.Length, 1);
            for (; depth > 0 && end < text.Length; end++) depth += text[end] switch { '[' => 1, ']' => -1, _ => 0 };

            // A frame may end inside a place. Then it says itself how that is used.
            if (depth > 0)
            {
                at = next;
                break;
            }

            var place = text.Substring(next, end - next);
            if (string.CompareOrdinal(text, end, " = ", 0, 3) == 0)
            {
                var stop = text.IndexOf(';', end);
                result.Append($"atomicStore(&{place}, {Atomic(text.Substring(end + 3, stop - end - 3))})");
                at = stop;
                continue;
            }

            result.Append(next > 0 && text[next - 1] == '&' ? place : $"atomicLoad(&{place})");
            at = end;
        }

        return result.Append(text, at, text.Length - at).ToString();
    }

    public override IReadOnlyList<string> Finish(int counts) => Generation.CardWriter.Write([.. kernels.Select(k => k()).Select(k => (k.Text.Lines, k.IsShared))], FirstCount + counts);

    /// <summary>What the kernel being written calls. All its bodies have to be known.</summary>
    CardText Called()
    {
        var all = recorder.Bodies.CalledBy(functions);
        var codes = all.Select(f => Code(f).ToList()).ToList();
        var called = New();
        foreach (var set in sets) AddHas(called, recorder.Sets[set]);
        for (var i = 0; i < all.Count; i++) AddFunction(called, all[i], codes[i]);
        return called;
    }

    static void AddFunction(CardText called, KernelWriter function, IReadOnlyList<CodeLine> code)
    {
        var number = function.Rank;
        var result = function.Results!;
        if (result.Count > 1)
        {
            called.Fill("struct R§n0§ { ", number);
            for (var i = 0; i < result.Count; i++) called.Fill(i == 0 ? "v§n0§: " : ", v§n0§: ", i).Do(Act.PutType, kind: result[i]);
            called.Fill(" }\n");
        }

        called.Fill("fn F§n0§(", number);
        var leaves = function.Parameters;
        for (var i = 0; i < leaves.Count; i++) called.Do(i == 0 ? Act.FirstOperand : Act.NextOperand, operands: leaves[i]).Fill(": ").Do(Act.PutType, kind: leaves[i].Kind);
        if (result.Count == 1) called.Fill(") -> ").Do(Act.PutType, kind: result[0]).Fill(" {\n");
        else called.Fill(") -> R§n0§ {\n", number);
        called.Add(code.Select(l => l.Do == Act.ReturnAll ? l with { A = number } : l), 1).Fill("}\n");
    }

    /// <summary>The function that says whether a growing set has a member.</summary>
    static void AddHas(CardText called, TableLayout layout)
    {
        var held = layout.Held;
        called.Fill("fn has§n0§(", layout.Grown);
        for (var i = 0; i < held.Count; i++) called.Fill(i == 0 ? "w§n0§: u32" : ", w§n0§: u32", i);
        called.Fill(") -> bool {\n    let size = §s0§;\n    if (size == 0u) { return false; }\n    var place = ", layout.Slots);
        foreach (var _ in held) called.Do(Act.Hash);
        called.Do(Act.NoHash);
        for (var i = 0; i < held.Count; i++) called.Fill(", w§n0§)", i);
        called.Fill(" % size;\n    loop {\n        let row = heap[§p0§ + place];\n        if (row == 0xffffffffu) { return false; }\n        if (", layout.Slots);
        for (var i = 0; i < held.Count; i++) called.Fill(i == 0 ? "heap[§p0§ + row] == w§n1§" : " && heap[§p0§ + row] == w§n1§", held[i], i);
        called.Fill(") { return true; }\n        place += 1u;\n        if (place == size) { place = 0u; }\n    }\n    return false;\n}\n");
    }
}
