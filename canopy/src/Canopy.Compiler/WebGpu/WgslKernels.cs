using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace Canopy.Compiler.WebGpu;

/// <summary>
/// The WebGPU back end's kernels, as WGSL over one heap of 32-bit words. A second buffer holds the run's state: row
/// counts, and where each column is and how many words it has.
/// </summary>
/// <param name="storage">How each column is stored.</param>
sealed partial class WgslKernels(Layouts layouts, IReadOnlyList<char> storage) : CardKernels
{
    /// <summary>Where row counts begin in the state. <c>Canopy.WebGpu.State</c> has the same number, and <c>WgslCode</c>.</summary>
    const int FirstCount = 16;

    readonly IReadOnlyList<char> storage = storage;
    readonly List<(CardText Text, bool IsShared)> kernels = [];
    Dictionary<(string, string), WgslFunction> functions = [];

    /// <summary>The functions that the kernel being written calls.</summary>
    CardText called = new();

    int names;

    /// <summary>What a kernel begins with that has a thread for each row.</summary>
    const string Main = "@compute @workgroup_size(64)\nfn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n";

    const string RowOfMain = "    let row = (group.y * 32768u + group.x) * 64u + member;\n    if (row >= §r0§) { return; }\n";

    const string Script = "@group(0) @binding(2) var<storage, read> script: array<u32>;\n";

    /// <summary>Begins another kernel.</summary>
    /// <param name="isShared">Whether threads work with what others change. Then all it does with the heap is atomic.</param>
    CardText Begin(bool isShared = false)
    {
        functions = [];
        called = new(isShared ? Atomic : null);
        return new(isShared ? Atomic : null);
    }

    void Finish(CardText text, bool isShared = false) => kernels.Add((text, isShared));

    /// <summary>Names the columns that a writer needs, and adds what it wrote.</summary>
    static void Body(CardText text, WgslWriter writer, IEnumerable<int> also, int depth)
    {
        foreach (var column in writer.OwnReads.Concat(also).Distinct()) text.Do(Act.NamePlace, column, depth: depth);
        foreach (var column in writer.Checked) text.Do(Act.NameSize, column, depth: depth);
        text.Add(writer.Code, depth);
    }

    public override KernelReads Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        var text = Begin();
        var writer = new WgslWriter(layouts, this);
        body(writer);
        text.Add(called).Fill(Main + RowOfMain + "    let i = bitcast<i32>(row);\n", rows);
        Body(text, writer, writes, 1);
        Finish(text.Fill("}\n"));
        return new(writer.Reads, writer.Counts);
    }

    /// <summary>
    /// Adds a kernel that goes over the rows of several parts. Rows read what others mark meanwhile, so all it does with
    /// the heap is atomic.
    /// </summary>
    KernelReads AddSweep(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<int> marks, bool isCount, Action<CardText>? before = null)
    {
        var text = Begin(isShared: true);
        before?.Invoke(called);
        var writers = parts.Select(p =>
        {
            var writer = new WgslWriter(layouts, this);
            p.Body(writer);
            return writer;
        }).ToList();

        // The rows of one workgroup are counted in its own memory first.
        text.Fill(Shared).Add(called).Fill(isCount ? "var<workgroup> numbers: array<atomic<u32>, §n0§>;\nfn look(group: vec3<u32>, member: u32) {\n" : Main, parts.Count)
            .Fill("    var row = (group.y * 32768u + group.x) * 64u + member;\n");
        for (var i = 0; i < parts.Count; i++)
        {
            text.Fill("    if (row < §r0§) {\n        let i = bitcast<i32>(row);\n", parts[i].Rows);
            Body(text, writers[i], marks, 2);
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
        Finish(text, isShared: true);
        return new([.. writers.SelectMany(w => w.Reads).Distinct()], [.. writers.SelectMany(w => w.Counts).Concat(parts.Select(p => p.Rows)).Distinct()]);
    }

    public override KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows, IReadOnlyList<int>? changes = null, bool isShared = false) =>
        AddStage(body, writes, -1, rows, changes, isShared);

    /// <param name="made">If the body counts what it makes: the column for that.</param>
    KernelReads AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int made, int rows, IReadOnlyList<int>? changes = null, bool isShared = false)
    {
        var text = Begin(isShared);
        if (isShared) text.Fill(Shared);
        var writer = Stage(text, body, [.. writes, .. changes ?? []]);
        text.Fill(Main + RowOfMain, rows);
        foreach (var column in writes) text.Fill("    heap[§p0§ + row] = 0u;\n", column);
        text.Fill("    each(bitcast<i32>(row));\n");
        if (made >= 0) text.Fill("    heap[§p0§ + row] = made;\n", made);
        Finish(text.Fill("}\n"), isShared);
        return new(writer.Reads, writer.Counts);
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
        var text = Begin().Fill(Script);
        var writer = Stage(
            text,
            w =>
            {
                w.StoreMade(writes, body(w));
                w.CountMade();
            }, writes);
        Finish(text.Fill(Main + RowOfMain + "    made = heap[state[script[0]] + row];\n    each(bitcast<i32>(row));\n}\n", rows));
        return (counting, new(writer.Reads, writer.Counts));
    }

    /// <summary>Adds a function that does what there is to do for a row.</summary>
    WgslWriter Stage(CardText text, Action<KernelWriter> body, IReadOnlyList<int> writes)
    {
        var writer = new WgslWriter(layouts, this);
        body(writer);
        writer.CloseLoops();
        text.Fill("var<private> made: u32;\n").Add(called).Fill("fn each(i: i32) {\n");
        Body(text, writer, writes, 1);
        text.Fill("}\n");
        return writer;
    }

    public override (bool LeavesOut, bool GoesOver) IsPartial(Action<KernelWriter> body)
    {
        var (before, text) = (functions, called);
        (functions, called) = ([], new());
        var writer = new WgslWriter(layouts, this);
        body(writer);
        (functions, called) = (before, text);
        return (writer.HasRequired, writer.IsInLoop);
    }

    public override KernelReads AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next)
    {
        var text = Begin(isShared: true);
        var writer = new WgslWriter(layouts, this);
        var values = words(writer);
        var hash = writer.Store(columns, values);
        text.Fill(Shared + Script).Add(called).Fill(Main + """
                let place = (group.y * 32768u + group.x) * 64u + member;
                if (place >= state[script[0]]) { return; }
                let row = place + state[script[1]];
                let i = bitcast<i32>(row);

            """);
        Body(text, writer, columns, 1);
        Finish(text.Fill("    let before = atomicExchange(&heap[§p0§ + ", heads).Do(Act.Put, operands: hash).Fill(" % §s0§], row);\n    atomicStore(&heap[§p1§ + row], before);\n}\n", heads, next), isShared: true);
        return new(writer.Reads, writer.Counts);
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
        var text = Begin();
        var writer = new WgslWriter(layouts, this);
        var leaves = link(writer);
        text.Fill(Script).Add(called).Fill(Main + "    let row = (group.y * 32768u + group.x) * 64u + member;\n    if (row >= state[script[0]]) { return; }\n    let i = bitcast<i32>(row);\n");
        Body(text, writer, [], 1);
        text.Fill("    let link = state[script[1]] + 5u * (state[script[2]] + row);\n    let from_ = bitcast<u32>(").Do(Act.Put, operands: leaves[0]).Fill(");\n    let to_ = bitcast<u32>(").Do(Act.Put, operands: leaves[1])
            .Fill(");\n    let own = from_ + state[script[3]];\n    let other = to_ + state[script[4]];\n    heap[link] = own;\n")
            .Fill("    heap[link + 1u] = select(0xffffffffu, other, from_ < state[script[5]] && to_ < state[script[6]] && own != other);\n");
        for (var i = 2; i < 5; i++) text.Fill("    heap[link + §n0§u] = ", i).Do(Act.Put, operands: leaves[i]).Fill(";\n");
        Finish(text.Fill("}\n"));
        return new(writer.Reads, writer.Counts);
    }

    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing)
    {
        var text = Begin(isShared: true);
        CardText bodies = new(Atomic), degrees = new(Atomic);
        var (reads, looked) = (new SortedSet<int>(), new SortedSet<int>(given.Select(f => f.Rows)));
        var facts = given.Where(f => f.Uses.Count > 0).ToList();
        List<Spreading> all = [.. facts, .. given.Except(facts)];
        degrees.Fill("fn waiting(part: u32, row: u32) -> u32 {\n    switch (part) {\n");
        bodies.Fill("fn spread(part: u32, row: u32, first: u32) {\n    var left = first;\n    switch (part) {\n");
        for (var i = 0; i < facts.Count; i++)
        {
            degrees.Fill("        case §n0§u: {\n            if (row >= §r1§) { return 0u; }\n            return 0u", i, facts[i].Rows);
            bodies.Fill("        case §n0§u: {\n", i);
            foreach (var use in facts[i].Uses)
            {
                reads.UnionWith(new[] { use.Start, use.Members }.Where(c => c >= 0));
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
                    var writer = new WgslWriter(layouts, this);
                    use.Body!(writer);
                    reads.UnionWith(writer.Reads);
                    looked.UnionWith(writer.Counts);
                    bodies.Fill($"                    let i = bitcast<i32>({value});\n", 0, use.Members);
                    Body(bodies, writer, [], 5);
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

        text.Add(called).Add(degrees).Add(bodies).Fill("""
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
        Finish(text, isShared: true);
        return new(reads, looked);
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

    public override IReadOnlyList<string> Finish(int counts) => Generation.CardWriter.Write([.. kernels.Select(k => (k.Text.Lines, k.IsShared))], FirstCount + counts);

    /// <summary>A row function, written once for each choice of the facts its sets come from.</summary>
    WgslFunction Function(Function function, IReadOnlyList<Value> arguments)
    {
        var key = (function.Name, string.Join(",", arguments.Select(a => a.Set)));
        if (functions.TryGetValue(key, out var known)) return known;
        var writer = new WgslWriter(layouts, this);
        var parameters = arguments.Select((a, i) => new Value(
            function.Parameters[i].Type,
            [.. layouts.Leaves(function.Parameters[i].Type).Select((kind, j) => new Leaf($"p{i}_{j}", kind))], a.Set)).ToList();
        var result = layouts.Leaves(function.Result);
        var number = names++;
        writer.Write(function, parameters, number);
        functions.Add(key, known = new(number, writer.Reads));
        if (result.Count > 1)
        {
            called.Fill("struct R§n0§ { ", number);
            for (var i = 0; i < result.Count; i++) called.Fill(i == 0 ? "v§n0§: " : ", v§n0§: ", i).Do(Act.PutType, kind: result[i]);
            called.Fill(" }\n");
        }

        called.Fill("fn F§n0§(", number);
        var leaves = parameters.SelectMany(p => p.Leaves).ToList();
        for (var i = 0; i < leaves.Count; i++) called.Do(i == 0 ? Act.FirstOperand : Act.NextOperand, operands: leaves[i]).Fill(": ").Do(Act.PutType, kind: leaves[i].Kind);
        if (result.Count == 1) called.Fill(") -> ").Do(Act.PutType, kind: result[0]).Fill(" {\n");
        else called.Fill(") -> R§n0§ {\n", number);
        called.Add(writer.Code, 1).Fill("}\n");
        return known;
    }

    /// <summary>The sets that the kernel being written has a function for.</summary>
    readonly HashSet<(CardText, int)> had = [];

    /// <summary>The function that says whether a growing set has a member.</summary>
    void AddHas(TableLayout layout)
    {
        if (!had.Add((called, layout.Grown))) return;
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

    sealed record WgslFunction(int Number, IReadOnlyCollection<int> Reads);

    sealed class WgslWriter(Layouts layouts, WgslKernels kernels) : KernelWriter(layouts)
    {
        /// <summary>The number of the function that this is, or -1 in a kernel.</summary>
        int function = -1;

        bool InFunction => function >= 0;

        /// <summary>The columns this kernel reads itself.</summary>
        public SortedSet<int> OwnReads { get; } = [];

        /// <summary>The columns read at rows that may not exist.</summary>
        public SortedSet<int> Checked { get; } = [];

        protected override Leaf Row => new("i", Primitive.I32);

        public void Write(Function function, IReadOnlyList<Value> parameters, int number)
        {
            this.function = number;
            WriteFunction(function, parameters);
        }

        static bool IsSigned(Primitive kind) => kind is Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64;

        protected override Leaf Literal(Primitive kind, string value) => new(kind switch
        {
            Primitive.Bool => value == "0" ? "false" : value,
            Primitive.I8 or Primitive.I16 or Primitive.I32 =>
                value == "-2147483648" ? "bitcast<i32>(0x80000000u)" : value[0] == '-' ? $"({value}i)" : value + "i",
            Primitive.I64 or Primitive.U64 or Primitive.F64 => WideLiteral(
                value[0] == '-' ? unchecked((ulong)long.Parse(value, System.Globalization.CultureInfo.InvariantCulture))
                : ulong.Parse(value, System.Globalization.CultureInfo.InvariantCulture)),
            _ => value + "u",
        }, kind);

        static string WideLiteral(ulong value) => $"vec2<u32>({(uint)value}u, {(uint)(value >> 32)}u)";

        protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
        {
            var stored = kernels.storage[column];
            var isChecked = mayBeMissing || stored == 'b';
            if (!InFunction)
            {
                OwnReads.Add(column);
                if (isChecked) Checked.Add(column);
            }

            var from = stored switch { 'w' => Primitive.I64, 'b' or 's' => Primitive.U8, _ => Primitive.I32 };
            var how = InFunction ? 2 : isChecked ? 1 : 0;
            if (stored != 'w' || Layouts.IsWide(kind)) return Compute(Act.Load, kind, [row], from, column, how);
            return Compute(Act.Narrow, kind, [Compute(Act.Load, Primitive.U64, [row], from, column, how)]);
        }

        protected override Leaf LoadRowCount(int rows) => Compute(Act.RowCount, Primitive.I32, [], a: rows);

        protected override void StoreColumn(int column, string place, Leaf value) => Do(Act.Store, [place, value], a: column, b: kernels.storage[column] == 'w' ? 1 : 0);

        /// <summary>Stores the words of a key, and gives their hash.</summary>
        public Leaf Store(IReadOnlyList<int> columns, IReadOnlyList<Leaf> words)
        {
            for (var i = 0; i < words.Count; i++) Store(columns[i], words[i]);
            var name = NewName();
            Add(new(Act.HashedKey, 0, name, []));
            HashOf(words);
            Do(Act.EndOfLine);
            return new(name, Primitive.U32);
        }

        void HashOf(IReadOnlyList<Leaf> words)
        {
            foreach (var _ in words) Do(Act.Hash);
            Do(Act.NoHash);
            foreach (var word in words) Do(Act.Hashed, word);
        }

        protected override void BeginAlong(string row, int heads, int next, IReadOnlyList<Leaf> words)
        {
            OwnReads.Add(heads);
            Checked.Add(heads);
            OwnReads.Add(next);
            Add(new(Act.OverChain, 0, row, [], A: heads));
            HashOf(words);
            Add(new(Act.EndOfChain, 0, row, [], A: heads, B: next));
        }

        public override Leaf FirstOf(int heads, IReadOnlyList<Leaf> words)
        {
            Checked.Add(heads);
            return ColumnAt(heads, Bucket(words, new($"n{heads}", Primitive.U32)));
        }

        // The words of a value go into the record of a new fact, and what else a part of a rule leaves into variables of the thread.

        static string BitsOf(Leaf value) => value.Kind switch
        {
            Primitive.Bool => $"select(0u, 1u, {value.Text})",
            Primitive.I8 or Primitive.I16 or Primitive.I32 => $"bitcast<u32>({value.Text})",
            _ => value.Text,
        };

        public override void Go(Leaf start, Leaf count) => Do(Act.Put, $"next_first = {BitsOf(start)};\nnext_count = select(0u, {BitsOf(count)}, {count.Text} > 0);\n");

        public override void Follow(Leaf first) => Do(Act.Put, $"next_first = {BitsOf(first)};\n");

        public override void CountFor(int number) => Do(Act.Put, $"record[0] = {(uint)(number + 1) << Canopy.WebGpu.GpuAdvancing.RuleAt}u;\n");

        public override void Insert(int fact, IReadOnlyList<Leaf> values, IReadOnlyList<Leaf> words)
        {
            var at = 1;
            foreach (var value in values.Concat(words))
            {
                if (!Layouts.IsWide(value.Kind))
                {
                    Do(Act.Put, $"record[{at++}] = {BitsOf(value)};\n");
                    continue;
                }

                Do(Act.Put, $"record[{at++}] = {value.Text}.x;\nrecord[{at++}] = {value.Text}.y;\n");
            }

            Do(Act.Put, $"record[0] |= {fact + 1}u;\n");
            if (kernels.depths[fact] is (var word, > 0 and var most)) Do(Act.Put, $"if (bitcast<i32>(record[{word}]) > {most}) {{ record[0] |= 0x80000000u; }}\n");
        }

        protected override void BeginAlongSet(string row, int next, Leaf start, Leaf isUnknown, Leaf everything)
        {
            if (!InFunction) OwnReads.Add(next);
            Add(new(Act.OverSet, 0, row, [start, isUnknown, everything], A: next, B: InFunction ? 2 : 0));
        }

        public override string NewArray(int count)
        {
            var name = NewName();
            Add(new(Act.NewArray, 0, name, [], A: count));
            return name;
        }

        public override void StopRow() => Do(Act.StopRow);

        public override Leaf Await(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            var name = Variable("-1i", Primitive.I32);
            Do(Act.AwaitRow, [name, row], a: column);
            return new(name, Primitive.I32);
        }

        public override Leaf TakeOne(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            return Compute(Act.TakeOne, Primitive.I32, [row], a: column);
        }

        public override void Mark(int column, Leaf row) => Do(Act.Mark, [row], a: column);

        public override void Raise(int column, Leaf row, Leaf word, bool isSmallest) => Do(isSmallest ? Act.Lower : Act.Raise, [row, word], a: column);

        public override void AddTo(int column, Leaf row, Leaf amount)
        {
            // Whoever makes the low word wrap also adds what that carries, and the order does not matter.
            var place = Compute(Act.WidePlace, Primitive.U32, [row], a: column);
            Do(Act.AddHigh, place, amount, Compute(Act.AddLow, Primitive.U32, [place, amount]));
        }

        public override Leaf IsSampled(Leaf row) => Compute(Act.IsSampled, Primitive.Bool, [row]);

        public override void CountMade() => Do(Act.CountMade);

        public override void StoreMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => StoreAt(columns, values, new("made", Primitive.U32));

        protected override string SkipText(bool isInLoop) => isInLoop ? "continue;" : "return;";

        /// <summary>The bucket of a key among as many as there are rows.</summary>
        public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets)
        {
            var result = Compute(Act.Bucket, Primitive.I32, []);
            HashOf(words);
            Do(Act.EndOfBucket, buckets);
            return result;
        }

        protected override Leaf Has(int grown, IReadOnlyList<Leaf> words)
        {
            var layout = Layouts.Tables.Values.First(t => t.Grown == grown);
            Reads.Add(layout.Slots);
            Reads.UnionWith(layout.Held);
            kernels.AddHas(layout);
            var result = Compute(Act.Has, Primitive.Bool, [], a: grown);
            for (var i = 0; i < words.Count; i++) Do(i == 0 ? Act.FirstWord : Act.NextWord, words[i]);
            Do(Act.EndOfCall);
            return result;
        }

        protected override Leaf LoadBit(int column, Leaf row)
        {
            if (!InFunction)
            {
                OwnReads.Add(column);
                Checked.Add(column);
            }

            return Compute(Act.HasBit, Primitive.Bool, [row], a: column, b: InFunction ? 2 : 0);
        }

        public override void SetBit(Leaf condition, int column, Leaf row) => Do(Act.Reach, [condition, row], a: column);

        public override Leaf Member => new("bitcast<i32>(place)", Primitive.I32);

        public override void SetWord(Leaf condition, int bits, Leaf row, Leaf word) => Do(Act.SpreadLower, [condition, row, word], a: bits);

        public override void CountRow(Leaf condition, int column, int part) => Do(Act.CountRow, [condition], a: column, b: part);

        protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) => Compute(Act.Choose, ifTrue.Kind, [condition, ifTrue, ifFalse]);

        protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result) => Compute(Act.Unary, result, [value], a: (int)kind);

        protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result)
        {
            // The compiler rejects constants that overflow, even where they would never be used.
            if (IsLiteral(right) && (IsLiteral(left) || kind is BinaryKind.Divide or BinaryKind.Remainder)) right = right with { Text = Let(right.Text, right.Kind) };
            return Compute(Act.Binary, result, [left, right], a: (int)kind);
        }

        protected override Leaf Convert(Leaf value, Primitive to)
        {
            var from = value.Kind;
            if (from == to) return value;
            if (from == Primitive.F32)
            {
                var wide = Compute(Act.Convert, Primitive.F64, [value]);
                return to == Primitive.F64 ? wide : Convert(wide, to);
            }

            // Where the same bits stand for the value, there is nothing to do.
            var isSame = from != Primitive.F64 && to is not (Primitive.F32 or Primitive.F64) && (Layouts.IsWide(to) ? Layouts.IsWide(from) : to == Primitive.U32 && from is Primitive.U8 or Primitive.U16);
            return isSame ? value with { Kind = to } : Compute(Act.Convert, to, [value]);
        }

        protected override IReadOnlyList<Leaf> WordsOf(Leaf value) =>
            [.. (Layouts.IsWide(value.Kind) ? (int[])[1, 2] : [0]).Select(which => Compute(Act.Word, Primitive.U32, [value], a: which))];

        protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned)
        {
            var name = Compute(Act.Leb, Primitive.I32, [value], a: isSigned ? 1 : 0).Text;
            return
            [
                new($"{name}.size", Primitive.I32), new($"{name}.first", Primitive.U32), new($"{name}.second", Primitive.U32),
                new($"{name}.third", Primitive.U32),
            ];
        }

        protected override string Let(string value, Primitive kind) => Compute(Act.Copy, kind, [value]).Text;

        protected override string Variable(string? value, Primitive kind) => Compute(value is null ? Act.Declare : Act.Vary, kind, value is null ? [] : [value]).Text;

        protected override Value Call(Function function, IReadOnlyList<Value> arguments)
        {
            var called = kernels.Function(function, arguments);
            foreach (var column in called.Reads) Reads.Add(column);
            var result = Layouts.Leaves(function.Result);
            var name = Compute(Act.Call, default, [], a: called.Number).Text;
            var leaves = arguments.SelectMany(a => a.Leaves).ToList();
            for (var i = 0; i < leaves.Count; i++) Do(i == 0 ? Act.FirstOperand : Act.NextOperand, leaves[i]);
            Do(Act.EndOfCall);
            return new(function.Result, [.. result.Select((kind, i) => new Leaf(result.Count == 1 ? name : $"{name}.v{i}", kind))]);
        }

        protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves)
        {
            if (leaves.Count == 1)
            {
                Do(Act.Return, leaves[0]);
                return;
            }

            Do(Act.ReturnAll, [], a: function);
            for (var i = 0; i < leaves.Count; i++) Do(i == 0 ? Act.FirstOperand : Act.NextOperand, leaves[i]);
            Do(Act.EndOfCall);
        }

        static bool IsLiteral(Leaf leaf) => char.IsDigit(leaf.Text[0]) || leaf.Text[0] == '(' || leaf.Text.StartsWith("bitcast<i32>(0x", StringComparison.Ordinal);
    }
}
