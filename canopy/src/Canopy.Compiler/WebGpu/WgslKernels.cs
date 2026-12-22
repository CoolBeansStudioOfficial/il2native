using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.WebGpu;

/// <summary>
/// The WebGPU back end's kernels, as WGSL over one heap of 32-bit words. A second buffer holds the run's state: row
/// counts, and where each column is and how many words it has.
/// </summary>
/// <param name="storage">How each column is stored.</param>
sealed partial class WgslKernels(Layouts layouts, IReadOnlyList<char> storage)
{
    /// <summary>Where row counts begin in the state. <c>Canopy.WebGpu.State</c> has the same number.</summary>
    const int FirstCount = 16;

    readonly IReadOnlyList<char> storage = storage;
    readonly List<(string Text, int Rows)> kernels = [];
    Dictionary<(string, string), WgslFunction> functions = [];
    StringBuilder called = new();
    int names;

    /// <summary>Adds a kernel, and returns the columns and the row counts it reads.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) Add(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        functions = [];
        called = new();
        var writer = new WgslWriter(layouts, this);
        body(writer);
        var text = called.Append("@compute @workgroup_size(64)\nfn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n")
            .Append("    let row = (group.y * 32768u + group.x) * 64u + member;\n")
            .Append($"    if (row >= state[{FirstCount + rows}]) {{ return; }}\n")
            .Append("    let i = bitcast<i32>(row);\n");
        foreach (var column in writer.OwnReads.Concat(writes).Distinct()) text.Append($"    let c{column} = {Place(column)};\n");
        foreach (var column in writer.Checked) text.Append($"    let n{column} = {Size(column)};\n");
        foreach (var line in writer.Body) text.Append("    ").Append(line).Append('\n');
        kernels.Add((text.Append("}\n").ToString(), rows));
        return (writer.Reads, writer.Counts);
    }

    /// <summary>
    /// Adds a kernel that goes over the rows of several parts. Rows read what others mark meanwhile, so all it does with
    /// the heap is atomic.
    /// </summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddSweep(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<int> marks, int rows, bool isCount, Action<StringBuilder>? before = null)
    {
        functions = [];
        called = new();
        before?.Invoke(called);
        var writers = parts.Select(p =>
        {
            var writer = new WgslWriter(layouts, this);
            p.Body(writer);
            return writer;
        }).ToList();

        // The rows of one workgroup are counted in its own memory first.
        if (isCount) called.Append($"var<workgroup> numbers: array<atomic<u32>, {parts.Count}>;\n");
        var text = called.Append($"{(isCount ? "fn look" : "@compute @workgroup_size(64)\nfn main")}(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {{\n")
            .Append("    var row = (group.y * 32768u + group.x) * 64u + member;\n");
        for (var i = 0; i < parts.Count; i++)
        {
            text.Append($"    if (row < state[{FirstCount + parts[i].Rows}]) {{\n        let i = bitcast<i32>(row);\n");
            foreach (var column in writers[i].OwnReads.Concat(marks).Distinct()) text.Append($"        let c{column} = {Place(column)};\n");
            foreach (var column in writers[i].Checked) text.Append($"        let n{column} = {Size(column)};\n");
            foreach (var line in writers[i].Body) text.Append("        ").Append(line).Append('\n');
            text.Append($"        return;\n    }}\n    row -= state[{FirstCount + parts[i].Rows}];\n");
        }

        text.Append("}\n");
        if (isCount)
        {
            text.Replace("fn look(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32)", "fn look(group: vec3<u32>, member: u32)")
                .Append("@compute @workgroup_size(64)\nfn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n")
                .Append("    look(group, member);\n    workgroupBarrier();\n")
                .Append($"    if (member >= {parts.Count}u) {{ return; }}\n    let number = atomicLoad(&numbers[member]);\n")
                .Append($"    if (number != 0u) {{ atomicAdd(&heap[{Place(marks[0])} + member], number); }}\n}}\n");
        }

        kernels.Add((Shared + text, rows));
        return ([.. writers.SelectMany(w => w.Reads).Distinct()], [.. writers.SelectMany(w => w.Counts).Concat(parts.Select(p => p.Rows)).Distinct()]);
    }

    /// <summary>
    /// Adds a kernel that may stop early at a row, or go over others for it. Without doing so, the row leaves nothing.
    /// </summary>
    /// <param name="writes">The columns with one entry for each row, which are zero unless the body stores something.</param>
    /// <param name="made">If the body counts what it makes: the column for that.</param>
    /// <param name="changes">Columns that exist already, in which the body changes something.</param>
    /// <param name="isShared">Whether threads work with what others change, so that all they do with the heap is atomic.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddStage(Action<KernelWriter> body, IReadOnlyList<int> writes, int made, int rows, IReadOnlyList<int>? changes = null, bool isShared = false)
    {
        var writer = Stage(body, [.. writes, .. changes ?? []]);
        called.Append(Main(rows));
        foreach (var column in writes) called.Append($"    heap[{Place(column)} + row] = 0u;\n");
        called.Append("    each(bitcast<i32>(row));\n");
        if (made >= 0) called.Append($"    heap[{Place(made)} + row] = made;\n");
        kernels.Add(((isShared ? Shared : "") + called.Append("}\n"), rows));
        return (writer.Reads, writer.Counts);
    }

    /// <summary>Adds a kernel that makes any number of rows from each, from the place that the script says on.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddEmplace(Action<KernelWriter> body, IReadOnlyList<int> writes, int rows)
    {
        var writer = Stage(body, writes);
        called.Insert(0, "@group(0) @binding(2) var<storage, read> script: array<u32>;\n");
        kernels.Add((called.Append(Main(rows)).Append("    made = heap[state[script[0]] + row];\n    each(bitcast<i32>(row));\n}\n").ToString(), rows));
        return (writer.Reads, writer.Counts);
    }

    static string Main(int rows) => "@compute @workgroup_size(64)\nfn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n"
        + $"    let row = (group.y * 32768u + group.x) * 64u + member;\n    if (row >= state[{FirstCount + rows}]) {{ return; }}\n";

    WgslWriter Stage(Action<KernelWriter> body, IReadOnlyList<int> writes)
    {
        functions = [];
        called = new("var<private> made: u32;\n");
        var writer = new WgslWriter(layouts, this);
        body(writer);
        writer.CloseLoops();
        called.Append("fn each(i: i32) {\n");
        foreach (var column in writer.OwnReads.Concat(writes).Distinct()) called.Append($"    let c{column} = {Place(column)};\n");
        foreach (var column in writer.Checked) called.Append($"    let n{column} = {Size(column)};\n");
        foreach (var line in writer.Body) called.Append("    ").Append(line).Append('\n');
        called.Append("}\n");
        return writer;
    }

    /// <summary>Whether a body may leave out rows or go over others.</summary>
    public bool IsPartial(Action<KernelWriter> body)
    {
        var (before, text) = (functions, called);
        (functions, called) = ([], new());
        var writer = new WgslWriter(layouts, this);
        body(writer);
        (functions, called) = (before, text);
        return writer.HasRequired || writer.IsInLoop;
    }

    /// <summary>
    /// Adds a kernel that makes rows findable by the words of a key. The script says how many rows and which is the first.
    /// </summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddChain(Func<KernelWriter, IReadOnlyList<Leaf>> words, IReadOnlyList<int> columns, int heads, int next)
    {
        functions = [];
        called = new("@group(0) @binding(2) var<storage, read> script: array<u32>;\n");
        var writer = new WgslWriter(layouts, this);
        var values = words(writer);
        var hash = writer.Store(columns, values);
        var text = called.Append("@compute @workgroup_size(64)\nfn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n")
            .Append("    let place = (group.y * 32768u + group.x) * 64u + member;\n    if (place >= state[script[0]]) { return; }\n")
            .Append("    let row = place + state[script[1]];\n    let i = bitcast<i32>(row);\n");
        foreach (var column in writer.OwnReads.Concat(columns).Distinct()) text.Append($"    let c{column} = {Place(column)};\n");
        foreach (var column in writer.Checked) text.Append($"    let n{column} = {Size(column)};\n");
        foreach (var line in writer.Body) text.Append("    ").Append(line).Append('\n');
        text.Append($"    let before = atomicExchange(&heap[{Place(heads)} + {hash} % {Size(heads)}], row);\n    atomicStore(&heap[{Place(next)} + row], before);\n}}\n");
        kernels.Add((Shared + text, 0));
        return (writer.Reads, writer.Counts);
    }

    const string Shared = "// shared\n";

    /// <summary>The functions that mark a row of each fact.</summary>
    static void Marks(StringBuilder text, IReadOnlyList<Spreading> facts, int changed)
    {
        foreach (var fact in facts)
        {
            if (fact.Words >= 0)
            {
                // A row may have its bit a little before its value is seen. Until then the value is the worst there is, and whoever
                // reads it goes over the row again once the better one is there.
                text.Append($"fn mark{fact.Known}(row: u32, value: u32) {{\n    if (row >= state[{FirstCount + fact.Rows}]) {{ return; }}\n")
                    .Append("    let bit = 1u << (row & 31u);\n    let word = row >> 5u;\n")
                    .Append($"    let before = atomic{(fact.IsSmallest ? "Min" : "Max")}(&heap[{Place(fact.Words)} + row], value);\n")
                    .Append($"    let had = (atomicOr(&heap[{Place(fact.Known)} + word], bit) & bit) != 0u;\n")
                    .Append($"    if (had && before {(fact.IsSmallest ? "<=" : ">=")} value) {{ return; }}\n");
                if (fact.Uses.Count > 0)
                    text.Append($"    atomicOr(&heap[select({Place(fact.Next[0])}, {Place(fact.Next[1])}, phase == 0u) + word], bit);\n")
                        .Append($"    atomicStore(&heap[{Place(changed)}], 1u);\n");
                text.Append("}\n");
                continue;
            }

            text.Append($"fn mark{fact.Known}(row: u32) {{\n    if (row >= state[{FirstCount + fact.Rows}]) {{ return; }}\n")
                .Append("    let bit = 1u << (row & 31u);\n    let word = row >> 5u;\n")
                .Append($"    if ((atomicLoad(&heap[{Place(fact.Known)} + word]) & bit) != 0u) {{ return; }}\n")
                .Append($"    if ((atomicOr(&heap[{Place(fact.Known)} + word], bit) & bit) != 0u) {{ return; }}\n");
            if (fact.Uses.Count > 0)
                text.Append($"    atomicOr(&heap[select({Place(fact.Next[0])}, {Place(fact.Next[1])}, phase == 0u) + word], bit);\n")
                    .Append($"    atomicStore(&heap[{Place(changed)}], 1u);\n");
            text.Append("}\n");
        }
    }

    /// <summary>Adds a kernel that marks what is so before anything spreads.</summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddFirst(
        IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts, int changed, int rows) =>
        AddSweep(parts, [], rows, isCount: false, text =>
        {
            text.Append("const phase = 1u;\n");
            Marks(text, facts, changed);
        });

    /// <summary>
    /// Adds a kernel in which each workgroup takes 512 rows of a fact, counts what waits for those that are new, and
    /// shares that out evenly among its members. Where only one row waits for what a thread just found, the thread goes on
    /// with that one at once, so a chain does not need a round for each of its steps.
    /// </summary>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddPush(IReadOnlyList<Spreading> given, int changed)
    {
        functions = [];
        called = new();
        var (reads, looked) = (new SortedSet<int>(), new SortedSet<int>(given.Select(f => f.Rows)));
        var facts = given.Where(f => f.Uses.Count > 0).ToList();
        List<Spreading> all = [.. facts, .. given.Except(facts)];
        var alone = new StringBuilder("fn only(part: u32, row: u32) -> vec2<u32> {\n    switch (part) {\n");
        var bodies = new StringBuilder();
        var degrees = new StringBuilder("fn waiting(part: u32, row: u32) -> u32 {\n    switch (part) {\n");
        bodies.Append("fn spread(part: u32, row: u32, first: u32) {\n    var left = first;\n    switch (part) {\n");
        for (var i = 0; i < facts.Count; i++)
        {
            degrees.Append($"        case {i}u: {{\n            if (row >= state[{FirstCount + facts[i].Rows}]) {{ return 0u; }}\n            return 0u");
            bodies.Append($"        case {i}u: {{\n");
            alone.Append($"        case {i}u: {{\n");
            foreach (var use in facts[i].Uses)
            {
                reads.UnionWith(new[] { use.Start, use.Members }.Where(c => c >= 0));
                var (start, value) = (use.Start < 0 ? "" : Place(use.Start), use.Members < 0 ? "row" : $"heap[{Place(use.Members)} + place]");
                degrees.Append(use.Start < 0 ? " + 1u" : $" + heap[{start} + row + 1u] - heap[{start} + row]");
                bodies.Append("            {\n")
                    .Append(use.Start < 0
                        ? "                let begin = row;\n                let count = 1u;\n"
                        : $"                let begin = heap[{start} + row];\n                let count = heap[{start} + row + 1u] - begin;\n")
                    .Append("                if (left < count) {\n                    let place = begin + left;\n");
                if (use.Target >= 0)
                {
                    var target = all.FindIndex(f => f.Known == use.Target);
                    bodies.Append($"                    chase({target}u, {value});\n");
                    alone.Append(use.Start < 0
                        ? $"            {{ let place = row; return vec2<u32>({target}u, {value}); }}\n"
                        : $"            {{ let place = heap[{start} + row]; if (heap[{start} + row + 1u] != place) {{ return vec2<u32>({target}u, {value}); }} }}\n");
                }
                else
                {
                    alone.Append(use.Start < 0 ? "            return vec2<u32>(none, 0u);\n" : $"            if (heap[{start} + row + 1u] != heap[{start} + row]) {{ return vec2<u32>(none, 0u); }}\n");
                    var writer = new WgslWriter(layouts, this);
                    use.Body!(writer);
                    reads.UnionWith(writer.Reads);
                    looked.UnionWith(writer.Counts);
                    bodies.Append($"                    let i = bitcast<i32>({value});\n");
                    foreach (var column in writer.OwnReads) bodies.Append($"                    let c{column} = {Place(column)};\n");
                    foreach (var column in writer.Checked) bodies.Append($"                    let n{column} = {Size(column)};\n");
                    foreach (var line in writer.Body) bodies.Append("                    ").Append(line).Append('\n');
                }

                bodies.Append("                    return;\n                }\n                left -= count;\n            }\n");
            }

            degrees.Append(";\n        }\n");
            bodies.Append("        }\n");
            alone.Append("        }\n");
        }

        degrees.Append("        default: { return 0u; }\n    }\n}\n");
        bodies.Append("        default: { }\n    }\n}\n");
        alone.Append("        default: { }\n    }\n    return vec2<u32>(none, 0u);\n}\n");
        bodies.Append(alone).Append("const none = 0xffffffffu;\nfn fresh(part: u32, row: u32) -> bool {\n    let bit = 1u << (row & 31u);\n    let word = row >> 5u;\n    switch (part) {\n");
        for (var i = 0; i < all.Count; i++)
            bodies.Append($"        case {i}u: {{\n            if (row >= state[{FirstCount + all[i].Rows}]) {{ return false; }}\n")
                .Append($"            if ((atomicLoad(&heap[{Place(all[i].Known)} + word]) & bit) != 0u) {{ return false; }}\n")
                .Append($"            return (atomicOr(&heap[{Place(all[i].Known)} + word], bit) & bit) == 0u;\n        }}\n");
        bodies.Append("        default: { return false; }\n    }\n}\nfn enlist(part: u32, row: u32) {\n    let bit = 1u << (row & 31u);\n    let word = row >> 5u;\n    switch (part) {\n");
        for (var i = 0; i < facts.Count; i++)
            bodies.Append($"        case {i}u: {{ atomicOr(&heap[select({Place(facts[i].Next[0])}, {Place(facts[i].Next[1])}, phase == 0u) + word], bit); }}\n");
        bodies.Append($"        default: {{ }}\n    }}\n    atomicStore(&heap[{Place(changed)}], 1u);\n}}\n").Append("""
            fn chase(first_part: u32, first_row: u32) {
                var part = first_part;
                var row = first_row;
                for (var step = 0u; ; step++) {
                    if (!fresh(part, row)) { return; }
                    let count = waiting(part, row);
                    if (count == 0u) { return; }
                    if (count > 1u || step == 4095u) { break; }
                    let next = only(part, row);
                    if (next.x == none) { break; }
                    part = next.x;
                    row = next.y;
                }
                enlist(part, row);
            }

            """.Replace("\r", ""));
        var text = new StringBuilder("@group(0) @binding(2) var<storage, read> script: array<u32>;\nvar<private> phase: u32;\n");
        Marks(text, all, changed);
        text.Append(called).Append(degrees).Append(bodies);
        text.Append("""
            var<workgroup> before: array<u32, 512>;
            var<workgroup> sums: array<u32, 64>;
            var<workgroup> everything: u32;

            @compute @workgroup_size(64)
            fn main(@builtin(workgroup_id) group: vec3<u32>, @builtin(local_invocation_index) member: u32) {
                phase = script[0];
                var number = group.y * 32768u + group.x;
                var part = 1000u;
                var next = 0u;
                var words = 0u;

            """.Replace("\r", ""));
        for (var i = 0; i < facts.Count; i++)
            text.Append($$"""
                    if (part == 1000u) {
                        let rows = state[{{FirstCount + facts[i].Rows}}];
                        let groups = (rows + 511u) / 512u;
                        if (number < groups) {
                            part = {{i}}u;
                            next = select({{Place(facts[i].Next[0])}}, {{Place(facts[i].Next[1])}}, phase == 1u);
                            words = (rows + 31u) / 32u;
                        } else {
                            number -= groups;
                        }
                    }

                """.Replace("\r", ""));
        text.Append("""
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
            }

            """.Replace("\r", ""));
        kernels.Add((Shared + text, 0));
        return (reads, looked);
    }

    /// <summary>The same text with every read of the heap atomic.</summary>
    static string Atomic(string text)
    {
        const string Read = "heap[";
        var result = new StringBuilder();
        var at = 0;
        while (text.IndexOf(Read, at, StringComparison.Ordinal) is >= 0 and var next)
        {
            result.Append(text, at, next - at);
            var (end, depth) = (next + Read.Length, 1);
            for (; depth > 0; end++) depth += text[end] switch { '[' => 1, ']' => -1, _ => 0 };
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

        return result.Append(text, at, text.Length - at).ToString().Replace("heap: array<u32>", "heap: array<atomic<u32>>");
    }

    /// <summary>The finished kernels, once it is known how many row counts there are.</summary>
    public IReadOnlyList<string> Finish(int counts)
    {
        var header = $$"""
            @group(0) @binding(0) var<storage, read_write> heap: array<u32>;
            @group(0) @binding(1) var<storage, read_write> state: array<u32>;
            const slots = {{FirstCount + counts}}u;

            """.Replace("\r", "");
        return [.. kernels.Select(k =>
        {
            var text = header + WgslLibrary.For(k.Text) + k.Text;
            return k.Text.StartsWith(Shared, StringComparison.Ordinal) ? Atomic(text) : text;
        })];
    }

    static string Place(int column) => $"state[slots + {2 * column}u]";

    static string Size(int column) => $"state[slots + {2 * column + 1}u]";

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
        var name = $"F{number}";
        writer.Write(function, parameters, $"R{number}");
        functions.Add(key, known = new(name, writer.Reads));
        if (result.Count > 1)
            called.Append($"struct R{number} {{ {string.Join(", ", result.Select((kind, i) => $"v{i}: {WgslWriter.Type(kind)}"))} }}\n");
        var type = result.Count == 1 ? WgslWriter.Type(result[0]) : $"R{number}";
        var list = string.Join(", ", parameters.SelectMany(p => p.Leaves).Select(l => $"{l.Text}: {WgslWriter.Type(l.Kind)}"));
        called.Append($"fn {name}({list}) -> {type} {{\n");
        foreach (var line in writer.Body) called.Append("    ").Append(line).Append('\n');
        called.Append("}\n");
        return known;
    }

    /// <summary>The function that says whether a growing set has a member.</summary>
    void AddHas(TableLayout layout)
    {
        var name = $"fn has{layout.Grown}(";
        if (called.ToString().Contains(name)) return;
        var held = layout.Held;
        called.Append(name).Append(string.Join(", ", held.Select((_, i) => $"w{i}: u32"))).Append(") -> bool {\n")
            .Append($"    let size = {Size(layout.Slots)};\n    if (size == 0u) {{ return false; }}\n")
            .Append($"    var place = {held.Select((_, i) => i).Aggregate("0u", (hash, i) => $"hash_word({hash}, w{i})")} % size;\n    loop {{\n")
            .Append($"        let row = heap[{Place(layout.Slots)} + place];\n        if (row == 0xffffffffu) {{ return false; }}\n")
            .Append($"        if ({string.Join(" && ", held.Select((column, i) => $"heap[{Place(column)} + row] == w{i}"))}) {{ return true; }}\n")
            .Append("        place += 1u;\n        if (place == size) { place = 0u; }\n    }\n    return false;\n}\n");
    }

    sealed record WgslFunction(string Name, IReadOnlyCollection<int> Reads);

    sealed class WgslWriter(Layouts layouts, WgslKernels kernels) : KernelWriter(layouts)
    {
        const string Wide = "vec2<u32>";

        string? resultType;

        public IReadOnlyList<string> Body => Lines;

        /// <summary>The columns this kernel reads itself.</summary>
        public SortedSet<int> OwnReads { get; } = [];

        /// <summary>The columns read at rows that may not exist.</summary>
        public SortedSet<int> Checked { get; } = [];

        protected override Leaf Row => new("i", Primitive.I32);

        public void Write(Function function, IReadOnlyList<Value> parameters, string result)
        {
            resultType = result;
            WriteFunction(function, parameters);
        }

        /// <summary>Floating point is held as its bits, because devices round and flush it as they like.</summary>
        public static string Type(Primitive kind) => kind switch
        {
            Primitive.Bool => "bool",
            Primitive.I8 or Primitive.I16 or Primitive.I32 => "i32",
            Primitive.I64 or Primitive.U64 or Primitive.F64 => Wide,
            _ => "u32",
        };

        static bool IsSigned(Primitive kind) => kind is Primitive.I8 or Primitive.I16 or Primitive.I32 or Primitive.I64;

        protected override string TypeName(Primitive kind) => Type(kind);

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

        static string WideLiteral(ulong value) => $"{Wide}({(uint)value}u, {(uint)(value >> 32)}u)";

        protected override Leaf LoadColumn(int column, string row, Primitive kind, bool mayBeMissing)
        {
            var stored = kernels.storage[column];
            var isWide = stored == 'w';
            string value;
            if (resultType is null)
            {
                OwnReads.Add(column);
                if (mayBeMissing) Checked.Add(column);
            }

            var (place, size) = resultType is null ? ($"c{column}", $"n{column}") : (Place(column), Size(column));
            if (stored == 'b')
            {
                if (resultType is null) Checked.Add(column);
                value = $"byte_at({place}, {size}, {row})";
            }
            else if (stored == 's')
            {
                if (resultType is null && mayBeMissing) Checked.Add(column);
                value = mayBeMissing || resultType is not null ? $"byte_at({place}, {size}, {row})" : $"((heap[{place} + bitcast<u32>({row}) / 4u] >> (8u * (bitcast<u32>({row}) & 3u))) & 255u)";
            }
            else if (mayBeMissing || resultType is not null)
            {
                value = $"{(isWide ? "wide_at" : "narrow_at")}({place}, {size}, {row})";
            }
            else
            {
                value = isWide
                    ? $"{Wide}(heap[{place} + 2u * bitcast<u32>({row})], heap[{place} + 2u * bitcast<u32>({row}) + 1u])"
                    : $"heap[{place} + bitcast<u32>({row})]";
            }

            if (Layouts.IsWide(kind)) return new(value, kind);
            if (isWide) return Fitted($"{Let(value, Primitive.U64)}.x", kind);
            return new(kind == Primitive.Bool ? $"{value} != 0u" : IsSigned(kind) ? $"bitcast<i32>({value})" : value, kind);
        }

        /// <summary>The low bits of a word as a small number.</summary>
        static Leaf Fitted(string word, Primitive kind) => new(kind switch
        {
            Primitive.Bool => $"{word} != 0u",
            Primitive.I8 => $"extractBits(bitcast<i32>({word}), 0u, 8u)",
            Primitive.I16 => $"extractBits(bitcast<i32>({word}), 0u, 16u)",
            Primitive.I32 => $"bitcast<i32>({word})",
            Primitive.U8 => $"({word} & 255u)",
            Primitive.U16 => $"({word} & 65535u)",
            _ => word,
        }, kind);

        protected override Leaf LoadRowCount(int rows) => new($"bitcast<i32>(state[{FirstCount + rows}])", Primitive.I32);

        protected override void StoreColumn(int column, string place, Leaf value)
        {
            if (kernels.storage[column] != 'w')
            {
                Line($"heap[c{column} + bitcast<u32>({place})] = {WordOf(value)};");
                return;
            }

            var wide = WideOf(value);
            Line($"heap[c{column} + 2u * bitcast<u32>({place})] = {wide}.x;");
            Line($"heap[c{column} + 2u * bitcast<u32>({place}) + 1u] = {wide}.y;");
        }

        /// <summary>Stores the words of a key, and gives their hash.</summary>
        public string Store(IReadOnlyList<int> columns, IReadOnlyList<Leaf> words)
        {
            for (var i = 0; i < words.Count; i++) Store(columns[i], words[i]);
            return Let(HashOf(words), Primitive.U32);
        }

        static string HashOf(IReadOnlyList<Leaf> words) => words.Aggregate("0u", (hash, word) => $"hash_word({hash}, {WordOf(word)})");

        protected override string HeadOf(int heads, IReadOnlyList<Leaf> words)
        {
            OwnReads.Add(heads);
            Checked.Add(heads);
            return $"bitcast<i32>(heap[c{heads} + {HashOf(words)} % n{heads}])";
        }

        protected override string NextOf(int next, string row)
        {
            OwnReads.Add(next);
            return $"bitcast<i32>(heap[c{next} + bitcast<u32>({row})])";
        }

        protected override string NextOfSet(int next, string row, Leaf isUnknown, Leaf everything) =>
            $"next_of_set({(resultType is null ? NextPlace(next) : Place(next))}, {row}, {isUnknown.Text}, {everything.Text})";

        string NextPlace(int next)
        {
            OwnReads.Add(next);
            return $"c{next}";
        }

        protected override string LoopText => "loop {";

        public override string NewArray(int count)
        {
            var name = NewName();
            Line($"var {name}: array<i32, {count}>;");
            return name;
        }

        public override void StopRow() => Line("return;");

        public override Leaf Await(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            var name = Variable("-1i", Primitive.I32);
            Line($"for (var i_ = 0u; i_ < 65536u && {row.Text} >= 0i && {name} < 0i; i_++) {{ {name} = bitcast<i32>(heap[c{column} + bitcast<u32>({row.Text})]); }}");
            return new(name, Primitive.I32);
        }

        public override Leaf TakeOne(int column, Leaf row)
        {
            Reads.Add(column);
            OwnReads.Add(column);
            return new(Let($"bitcast<i32>(atomicSub(&heap[c{column} + bitcast<u32>({row.Text})], 1u))", Primitive.I32), Primitive.I32);
        }

        public override void Mark(int column, Leaf row) => Line($"heap[c{column} + bitcast<u32>({row.Text})] = 1u;");

        public override void Raise(int column, Leaf row, Leaf word, bool isSmallest) =>
            Line($"{(isSmallest ? "atomicMin" : "atomicMax")}(&heap[c{column} + bitcast<u32>({row.Text})], {WordOf(word)});");

        public override void AddTo(int column, Leaf row, Leaf amount)
        {
            // Whoever makes the low word wrap also adds what that carries, and the order does not matter.
            var (wide, place) = (WideOf(amount), Let($"c{column} + 2u * bitcast<u32>({row.Text})", Primitive.U32));
            var before = Let($"atomicAdd(&heap[{place}], {wide}.x)", Primitive.U32);
            Line($"atomicAdd(&heap[{place} + 1u], {wide}.y + select(0u, 1u, {before} + {wide}.x < {wide}.x));");
        }

        public override Leaf IsSampled(Leaf row) => new(Let($"is_sampled({row.Text})", Primitive.Bool), Primitive.Bool);

        public override void CountMade() => Line("made += 1u;");

        public override void StoreMade(IReadOnlyList<int> columns, IReadOnlyList<Leaf> values) => StoreAt(columns, values, new("made", Primitive.U32));

        protected override string SkipText(bool isInLoop) => isInLoop ? "continue;" : "return;";

        /// <summary>The bucket of a key among as many as there are rows.</summary>
        public override Leaf Bucket(IReadOnlyList<Leaf> words, Leaf buckets) =>
            new(Let($"bitcast<i32>({HashOf(words)} % max(bitcast<u32>({buckets.Text}), 1u))", Primitive.I32), Primitive.I32);

        protected override Leaf Has(int grown, IReadOnlyList<Leaf> words)
        {
            var layout = Layouts.Tables.Values.First(t => t.Grown == grown);
            Reads.Add(layout.Slots);
            Reads.UnionWith(layout.Held);
            kernels.AddHas(layout);
            return new($"has{grown}({string.Join(", ", words.Select(WordOf))})", Primitive.Bool);
        }

        protected override Leaf LoadBit(int column, Leaf row)
        {
            if (resultType is not null) return new($"bit_at({Place(column)}, {Size(column)}, {row.Text})", Primitive.Bool);
            OwnReads.Add(column);
            Checked.Add(column);
            return new($"bit_at(c{column}, n{column}, {row.Text})", Primitive.Bool);
        }

        public override void SetBit(Leaf condition, int column, Leaf row) =>
            Line($"if ({condition.Text}) {{ mark{column}(bitcast<u32>({row.Text})); }}");

        public override Leaf Member => new("bitcast<i32>(place)", Primitive.I32);

        public override void SetWord(Leaf condition, int bits, Leaf row, Leaf word) =>
            Line($"if ({condition.Text}) {{ mark{bits}(bitcast<u32>({row.Text}), {WordOf(word)}); }}");

        public override void CountRow(Leaf condition, int column, int part) => Line($"if ({condition.Text}) {{ atomicAdd(&numbers[{part}], 1u); }}");

        static string WordOf(Leaf value) =>
            value.Kind == Primitive.Bool ? $"select(0u, 1u, {value.Text})"
            : Layouts.IsWide(value.Kind) ? $"{value.Text}.x"
            : IsSigned(value.Kind) ? $"bitcast<u32>({value.Text})"
            : value.Text;

        /// <summary>A number with 64 bits.</summary>
        static string WideOf(Leaf value) =>
            Layouts.IsWide(value.Kind) ? value.Text
            : IsSigned(value.Kind) ? $"widen({value.Text})"
            : $"{Wide}({WordOf(value)}, 0u)";

        protected override Leaf Select(Leaf condition, Leaf ifTrue, Leaf ifFalse) =>
            new($"select({ifFalse.Text}, {ifTrue.Text}, {condition.Text})", ifTrue.Kind);

        protected override Leaf Unary(UnaryKind kind, Leaf value, Primitive result)
        {
            var isWide = Layouts.IsWide(value.Kind);
            switch (kind)
            {
                case UnaryKind.Not: return new($"!{value.Text}", result);
                case UnaryKind.Negate when result == Primitive.F32: return new($"({value.Text} ^ 0x80000000u)", result);
                case UnaryKind.Negate when result == Primitive.F64: return new($"({value.Text} ^ {Wide}(0u, 0x80000000u))", result);
                case UnaryKind.Negate when isWide: return new($"sub64({Wide}(0u, 0u), {value.Text})", result);
                case UnaryKind.Negate: return Fitted($"(0u - {WordOf(value)})", result);
                case UnaryKind.Complement when isWide: return new($"(~{value.Text})", result);
                case UnaryKind.Complement: return Fitted($"(~{WordOf(value)})", result);
            }

            var count = (kind, isWide) switch
            {
                (UnaryKind.PopCount, true) => $"countOneBits({value.Text}.x) + countOneBits({value.Text}.y)",
                (UnaryKind.PopCount, false) => $"countOneBits({WordOf(value)})",
                (UnaryKind.LeadingZeros, true) => $"clz64({value.Text})",
                (UnaryKind.LeadingZeros, false) => $"countLeadingZeros({WordOf(value)})",
                (_, true) => $"ctz64({value.Text})",
                _ => $"countTrailingZeros({WordOf(value)})",
            };
            return new($"bitcast<i32>({count})", result);
        }

        protected override Leaf Binary(BinaryKind kind, Leaf left, Leaf right, Primitive result)
        {
            // The compiler rejects constants that overflow, even where they would never be used.
            if (IsLiteral(right) && (IsLiteral(left) || kind is BinaryKind.Divide or BinaryKind.Remainder)) right = right with { Text = Let(right.Text, right.Kind) };
            var (a, b) = (left.Text, right.Text);
            var type = left.Kind;
            if (type == Primitive.Bool)
                return new(kind switch
                {
                    BinaryKind.Equal => $"{a} == {b}",
                    BinaryKind.NotEqual or BinaryKind.Xor => $"{a} != {b}",
                    BinaryKind.And => $"{a} && {b}",
                    BinaryKind.Or => $"{a} || {b}",
                    _ => throw new NotSupportedException(kind.ToString()),
                }, result);

            if (type is Primitive.F32 or Primitive.F64) return new(Floating(kind, a, b, type), result);
            var isSigned = IsSigned(type);
            if (kind is BinaryKind.ShiftLeft or BinaryKind.ShiftRight or BinaryKind.ShiftRightUnsigned or BinaryKind.RotateLeft or BinaryKind.RotateRight)
                return Shifted(kind, left, WordOf(right), result);
            if (Layouts.IsWide(type))
                return new(kind switch
                {
                    BinaryKind.Equal => $"all({a} == {b})",
                    BinaryKind.NotEqual => $"any({a} != {b})",
                    BinaryKind.Less => Below(a, b),
                    BinaryKind.Greater => Below(b, a),
                    BinaryKind.LessOrEqual => "!" + Below(b, a),
                    BinaryKind.GreaterOrEqual => "!" + Below(a, b),
                    BinaryKind.And => $"({a} & {b})",
                    BinaryKind.Or => $"({a} | {b})",
                    BinaryKind.Xor => $"({a} ^ {b})",
                    BinaryKind.Add => $"add64({a}, {b})",
                    BinaryKind.Subtract => $"sub64({a}, {b})",
                    BinaryKind.Multiply => $"mul64({a}, {b})",
                    BinaryKind.Divide => $"{(isSigned ? "divs64" : "divu64")}({a}, {b}).quotient",
                    BinaryKind.Remainder => $"{(isSigned ? "divs64" : "divu64")}({a}, {b}).remainder",
                    BinaryKind.Min => $"select({b}, {a}, {Below(a, b)})",
                    BinaryKind.Max => $"select({a}, {b}, {Below(a, b)})",
                    BinaryKind.AddSaturating => $"add_sat_{(isSigned ? "i64" : "u64")}({a}, {b})",
                    BinaryKind.SubtractSaturating => $"sub_sat_{(isSigned ? "i64" : "u64")}({a}, {b})",
                    _ => throw new NotSupportedException(kind.ToString()),
                }, result);

            var isFull = type is Primitive.I32 or Primitive.U32;
            var text = kind switch
            {
                BinaryKind.Equal => $"{a} == {b}",
                BinaryKind.NotEqual => $"{a} != {b}",
                BinaryKind.Less => $"{a} < {b}",
                BinaryKind.LessOrEqual => $"{a} <= {b}",
                BinaryKind.Greater => $"{a} > {b}",
                BinaryKind.GreaterOrEqual => $"{a} >= {b}",
                BinaryKind.And => $"({a} & {b})",
                BinaryKind.Or => $"({a} | {b})",
                BinaryKind.Xor => $"({a} ^ {b})",
                BinaryKind.Add => $"({a} + {b})",
                BinaryKind.Subtract => $"({a} - {b})",
                BinaryKind.Multiply => $"({a} * {b})",
                BinaryKind.Divide => $"({a} / {b})",
                BinaryKind.Remainder => $"({a} % {b})",
                BinaryKind.Min => $"min({a}, {b})",
                BinaryKind.Max => $"max({a}, {b})",
                BinaryKind.AddSaturating when isFull => $"add_sat_{(isSigned ? "i32" : "u32")}({a}, {b})",
                BinaryKind.SubtractSaturating when isFull => $"sub_sat_{(isSigned ? "i32" : "u32")}({a}, {b})",
                BinaryKind.AddSaturating or BinaryKind.SubtractSaturating => Clamped(kind == BinaryKind.AddSaturating ? "+" : "-"),
                _ => throw new NotSupportedException(kind.ToString()),
            };
            return result is Primitive.Bool || isFull ? new(text, result) : Fitted(isSigned ? $"bitcast<u32>({text})" : text, result);

            string Below(string x, string y) => $"{(isSigned ? "lts64" : "ltu64")}({x}, {y})";

            string Clamped(string op)
            {
                var (least, most) = type switch
                {
                    Primitive.I8 => (-128, 127), Primitive.U8 => (0, 255), Primitive.I16 => (-32768, 32767), _ => (0, 65535),
                };
                var sum = $"clamp(bitcast<i32>({WordOf(left)}) {op} bitcast<i32>({WordOf(right)}), {least}i, {most}i)";
                return isSigned ? sum : $"bitcast<u32>({sum})";
            }
        }

        static Leaf Shifted(BinaryKind kind, Leaf left, string by, Primitive result)
        {
            var (a, isSigned) = (left.Text, IsSigned(left.Kind));
            if (Layouts.IsWide(left.Kind))
                return new(kind switch
                {
                    BinaryKind.ShiftLeft => $"shl64({a}, {by})",
                    BinaryKind.ShiftRight when isSigned => $"sar64({a}, {by})",
                    BinaryKind.RotateLeft => $"rotl64({a}, {by})",
                    BinaryKind.RotateRight => $"rotl64({a}, 0u - {by})",
                    _ => $"shr64({a}, {by})",
                }, result);
            var word = WordOf(left);
            return Fitted(kind switch
            {
                BinaryKind.ShiftLeft => $"({word} << ({by} & 31u))",
                BinaryKind.ShiftRight when isSigned => $"bitcast<u32>({a} >> ({by} & 31u))",
                BinaryKind.RotateLeft => $"rotl32({word}, {by})",
                BinaryKind.RotateRight => $"rotl32({word}, 0u - {by})",
                _ => $"({word} >> ({by} & 31u))",
            }, result);
        }

        /// <summary>Single precision goes through double. Its 53 bits are enough that rounding twice is rounding once.</summary>
        static string Floating(BinaryKind kind, string a, string b, Primitive type)
        {
            var isSingle = type == Primitive.F32;
            if (isSingle) (a, b) = ($"f64_from_f32({a})", $"f64_from_f32({b})");
            var text = kind switch
            {
                BinaryKind.Equal => $"eq_f64({a}, {b})",
                BinaryKind.NotEqual => $"!eq_f64({a}, {b})",
                BinaryKind.Less => $"lt_f64({a}, {b})",
                BinaryKind.LessOrEqual => $"le_f64({a}, {b})",
                BinaryKind.Greater => $"lt_f64({b}, {a})",
                BinaryKind.GreaterOrEqual => $"le_f64({b}, {a})",
                BinaryKind.Add => $"add_f64({a}, {b})",
                BinaryKind.Subtract => $"sub_f64({a}, {b})",
                BinaryKind.Multiply => $"mul_f64({a}, {b})",
                BinaryKind.Divide => $"div_f64({a}, {b})",
                _ => throw new NotSupportedException(kind.ToString()),
            };
            return isSingle && kind is BinaryKind.Add or BinaryKind.Subtract or BinaryKind.Multiply or BinaryKind.Divide && isSingle
                ? $"f32_from_f64({text})" : text;
        }

        protected override Leaf Convert(Leaf value, Primitive to)
        {
            var from = value.Kind;
            if (from == to) return value;
            if (from == Primitive.F32)
            {
                var wide = new Leaf(Let($"f64_from_f32({value.Text})", Primitive.F64), Primitive.F64);
                return to == Primitive.F64 ? wide : Convert(wide, to);
            }

            if (from == Primitive.F64)
                return to switch
                {
                    Primitive.F32 => new($"f32_from_f64({value.Text})", to),
                    Primitive.I64 => new($"i64_from_f64({value.Text})", to),
                    Primitive.U64 => new($"u64_from_f64({value.Text})", to),
                    Primitive.U32 => new($"u32_from_f64({value.Text})", to),
                    _ => Fitted($"bitcast<u32>(i32_from_f64({value.Text}))", to),
                };
            if (to is Primitive.F32 or Primitive.F64)
                return new($"{(to == Primitive.F32 ? "f32" : "f64")}_from_{(IsSigned(from) ? "i64" : "u64")}({WideOf(value)})", to);
            if (to == Primitive.Bool && Layouts.IsWide(from)) return new($"any({value.Text} != {Wide}(0u, 0u))", to);
            if (Layouts.IsWide(to)) return new(WideOf(value), to);
            return Fitted(WordOf(value), to);
        }

        protected override IReadOnlyList<Leaf> WordsOf(Leaf value)
        {
            var text = value.Text;
            IReadOnlyList<string> words = value.Kind switch
            {
                Primitive.U64 => [$"{text}.y", $"{text}.x"],
                Primitive.I64 or Primitive.F64 => [$"{text}.y ^ 0x80000000u", $"{text}.x"],
                Primitive.F32 => [$"{text} ^ 0x80000000u"],
                Primitive.I8 or Primitive.I16 or Primitive.I32 => [$"bitcast<u32>({text}) ^ 0x80000000u"],
                _ => [WordOf(value)],
            };
            return [.. words.Select(w => new Leaf(Let(w, Primitive.U32), Primitive.U32))];
        }

        protected override IReadOnlyList<Leaf> Leb(Leaf value, bool isSigned)
        {
            var name = NewName();
            Line($"let {name} = {(isSigned ? "leb_signed" : "leb_unsigned")}({value.Text});");
            return
            [
                new($"{name}.size", Primitive.I32), new($"{name}.first", Primitive.U32), new($"{name}.second", Primitive.U32),
                new($"{name}.third", Primitive.U32),
            ];
        }

        protected override string Let(string value, Primitive kind)
        {
            var name = NewName();
            Line($"let {name} = {value};");
            return name;
        }

        protected override string Variable(string? value, Primitive kind)
        {
            var name = NewName();
            Line(value is null ? $"var {name}: {Type(kind)};" : $"var {name} = {value};");
            return name;
        }

        protected override void While(string condition) => Line($"while ({condition}) {{");

        protected override string For(string counter, int count) => $"for (var {counter} = 0i; {counter} < {count}i; {counter}++) {{";

        protected override Value Call(Function function, IReadOnlyList<Value> arguments)
        {
            var called = kernels.Function(function, arguments);
            foreach (var column in called.Reads) Reads.Add(column);
            var result = Layouts.Leaves(function.Result);
            var name = NewName();
            Line($"let {name} = {called.Name}({string.Join(", ", arguments.SelectMany(a => a.Leaves).Select(l => l.Text))});");
            return new(function.Result, [.. result.Select((kind, i) => new Leaf(result.Count == 1 ? name : $"{name}.v{i}", kind))]);
        }

        protected override void ReturnLeaves(IReadOnlyList<Leaf> leaves) =>
            Line($"return {(leaves.Count == 1 ? leaves[0].Text : $"{resultType}({string.Join(", ", leaves.Select(l => l.Text))})")};");

        static bool IsLiteral(Leaf leaf) => char.IsDigit(leaf.Text[0]) || leaf.Text[0] == '(' || leaf.Text.StartsWith("bitcast<i32>(0x", StringComparison.Ordinal);
    }
}
