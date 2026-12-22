using System.Text;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;

namespace Canopy.Compiler.WebGpu;

/// <summary>
/// The WebGPU back end's kernels for the general form. A row is a map: from each state to the next one, with what it adds
/// to each total. Maps are combined in any grouping, so every thread takes a few rows, a workgroup combines its threads,
/// and one more kernel combines the workgroups. Then every thread knows what is carried to its rows, and makes the results.
/// </summary>
sealed partial class WgslKernels
{
    /// <summary>
    /// How many rows one thread takes. All threads of a workgroup read at once, and what they read must fit in the first
    /// cache. On an AMD Radeon 890M, 16 rows took eleven times as long as 4.
    /// </summary>
    const int RowsInThread = 4;

    /// <summary>The most states among which one is picked by comparing with each.</summary>
    const int MostPicked = 8;

    /// <summary>The most memory a workgroup has on every device, in words.</summary>
    const int WordsInGroup = 4096;

    /// <summary>The sizes that a recording needs to know of a fold.</summary>
    /// <param name="GroupRows">How many rows one workgroup takes.</param>
    /// <param name="MapWords">How many words a map has.</param>
    /// <param name="StartWords">How many words say what is carried to a row: the state, and each total.</param>
    public sealed record FoldShape(int GroupRows, int MapWords, int StartWords);

    /// <summary>The shape of a fold, or null if a workgroup has no room for its maps.</summary>
    /// <param name="totals">For each total whether it has 64 bits.</param>
    public static FoldShape? ShapeOf(int states, IReadOnlyList<bool> totals)
    {
        var start = 1 + totals.Sum(isWide => isWide ? 2 : 1);
        var threads = new[] { 256, 64 }.FirstOrDefault(t => t * (states * start + start) <= WordsInGroup);
        return threads == 0 ? null : new(threads * RowsInThread, states * start, start);
    }

    /// <summary>Adds the three kernels of a fold: over rows, over workgroups, and over rows again to make the results.</summary>
    /// <param name="start">The state carried to the first row, as a number.</param>
    /// <param name="advance">Computes the next state and the amounts, from the number of the state.</param>
    /// <param name="finish">Makes a row's results too, from the state and the totals before it.</param>
    public (IReadOnlyCollection<int> Columns, IReadOnlyCollection<int> Counts) AddFold(
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        var shape = ShapeOf(states, totals)!;
        var threads = shape.GroupRows / RowsInThread;
        functions = [];
        called = new();
        WgslWriter begin = new(layouts, this), moving = new(layouts, this), making = new(layouts, this);
        var first = start(begin);
        var state = new Leaf("s", Primitive.I32);
        var next = advance(moving, state);
        var made = finish(making, state, [.. totals.Select((isWide, i) => new Leaf($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))]);

        string TypeOf(int i) => totals[i] ? "vec2<u32>" : "u32";
        string Sum(int i, string a, string b) => totals[i] ? $"add64({a}, {b})" : $"{a} + {b}";
        string Each(Func<int, string> text) => string.Concat(Enumerable.Range(0, totals.Count).Select(text));
        var offsets = Enumerable.Range(0, totals.Count).Select(i => 1 + totals.Take(i).Sum(w => w ? 2 : 1)).ToList();
        string LoadTotal(int i, string place) => totals[i]
            ? $"vec2<u32>(heap[{place} + {offsets[i]}u], heap[{place} + {offsets[i] + 1}u])"
            : $"heap[{place} + {offsets[i]}u]";
        string StoreTotal(int i, string place, string value) => totals[i]
            ? $"heap[{place} + {offsets[i]}u] = {value}.x; heap[{place} + {offsets[i] + 1}u] = {value}.y; "
            : $"heap[{place} + {offsets[i]}u] = {value}; ";

        // A few states are values of their own, and one of them is picked by comparing. Finding a place in an array that is
        // not known in advance makes some drivers keep the whole array in slow memory.
        var isPicked = states <= MostPicked;
        string At(string map, string field, string state) => isPicked ? $"{map}.{field}_{state}" : $"{map}.{field}[{state}]";
        string Pick(string map, string field, string state) => isPicked
            ? Enumerable.Range(1, states - 1).Aggregate(At(map, field, "0"), (before, k) => $"select({before}, {At(map, field, k.ToString())}, {state} == {k}u)")
            : $"{map}.{field}[{state}]";
        string ForStates(Func<string, string, string> text) => isPicked
            ? string.Concat(Enumerable.Range(0, states).Select(k => $"{{ {text(k.ToString(), $"{k}u")}}} "))
            : $"for (var i = 0u; i < {states}u; i++) {{ {text("i", "i")}}}";
        string Fields(string name, string type) => isPicked ? string.Concat(Enumerable.Range(0, states).Select(k => $"{name}_{k}: {type}, ")) : $"{name}: array<{type}, {states}>, ";

        var common = new StringBuilder("@group(0) @binding(2) var<storage, read> script: array<u32>;\n")
            .Append($"// What is carried to a row, or what one row does to it.\nstruct Carried {{ s: u32, {Each(i => $"a{i}: {TypeOf(i)}, ")}}}\n")
            .Append($"struct Map {{ {Fields("s", "u32")}{Each(i => Fields($"a{i}", TypeOf(i)))}}}\n")
            .Append($$"""
                fn after(before: Carried, map_: Map) -> Carried {
                    var map = map_;
                    var result: Carried;
                    result.s = {{Pick("map", "s", "before.s")}};
                    {{Each(i => $"result.a{i} = {Sum(i, $"before.a{i}", Pick("map", $"a{i}", "before.s"))}; ")}}
                    return result;
                }
                fn both(first_: Map, second_: Map) -> Map {
                    var first = first_;
                    var second = second_;
                    var result: Map;
                    {{ForStates((k, _) => $"let s = {At("first", "s", k)}; {At("result", "s", k)} = {Pick("second", "s", "s")}; "
                        + Each(i => $"{At("result", $"a{i}", k)} = {Sum(i, At("first", $"a{i}", k), Pick("second", $"a{i}", "s"))}; "))}}
                    return result;
                }
                fn load_map(place: u32) -> Map {
                    var result: Map;
                    {{ForStates((k, number) => $"let at = place + {number} * {shape.StartWords}u; {At("result", "s", k)} = heap[at]; "
                        + Each(i => $"{At("result", $"a{i}", k)} = {LoadTotal(i, "at")}; "))}}
                    return result;
                }
                fn nothing() -> Map {
                    var result: Map;
                    {{ForStates((k, number) => $"{At("result", "s", k)} = {number}; ")}}
                    return result;
                }

                """.Replace("\r", ""));

        // The rows of one thread, as one map.
        var columns = new SortedSet<int>(moving.OwnReads.Concat(making.OwnReads).Concat(begin.OwnReads).Concat(writes));
        var sizes = new SortedSet<int>(moving.Checked.Concat(making.Checked).Concat(begin.Checked));
        var found = new StringBuilder();
        foreach (var column in columns) found.Append($"var<private> c{column}: u32;\n");
        foreach (var column in sizes) found.Append($"var<private> n{column}: u32;\n");
        found.Append("fn find_columns() {\n");
        foreach (var column in columns) found.Append($"    c{column} = {Place(column)};\n");
        foreach (var column in sizes) found.Append($"    n{column} = {Size(column)};\n");
        found.Append("}\n");
        var advancing = new StringBuilder("fn advance(i: i32, state_: u32) -> Carried {\n    let s = bitcast<i32>(state_);\n");
        foreach (var line in moving.Body) advancing.Append("    ").Append(line).Append('\n');
        advancing.Append($"    return Carried({Returned(next)});\n}}\n").Append($$"""
            fn rows_of(first: u32, rows: u32) -> Map {
                var map = nothing();
                for (var row = first; row < min(first + {{RowsInThread}}u, rows); row++) {
                    {{ForStates((k, _) => $"let step = advance(bitcast<i32>(row), {At("map", "s", k)}); {At("map", "s", k)} = step.s; "
                        + Each(i => $"{At("map", $"a{i}", k)} = {Sum(i, At("map", $"a{i}", k), $"step.a{i}")}; "))}}
                }
                return map;
            }
            var<workgroup> maps: array<Map, {{threads}}>;

            """.Replace("\r", ""));
        var rowCount = $"state[{FirstCount + rows}]";
        const string Entry = "(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n";

        kernels.Add(($"{common}{called}{found}{advancing}" + $$"""
            @compute @workgroup_size({{threads}})
            fn main{{Entry}}    find_columns();
                let group = id.y * 32768u + id.x;
                maps[member] = rows_of((group * {{threads}}u + member) * {{RowsInThread}}u, {{rowCount}});
                workgroupBarrier();
                for (var step = 1u; step < {{threads}}u; step *= 2u) {
                    if (member % (2u * step) == 0u) { maps[member] = both(maps[member], maps[member + step]); }
                    workgroupBarrier();
                }
                if (member != 0u) { return; }
                let place = state[script[0]] + group * {{shape.MapWords}}u;
                {{ForStates((k, number) => $"let at = place + {number} * {shape.StartWords}u; heap[at] = {At("maps[0]", "s", k)}; "
                    + Each(i => StoreTotal(i, "at", At("maps[0]", $"a{i}", k))))}}
            }

            """.Replace("\r", ""), 0));

        kernels.Add(($"{common}{called}{found}" + $$"""
            var<workgroup> maps: array<Map, {{threads}}>;
            var<workgroup> starts: array<Carried, {{threads}}>;
            fn store_start(number: u32, value: Carried) {
                let place = state[script[1]] + number * {{shape.StartWords}}u;
                heap[place] = value.s;
                {{Each(i => StoreTotal(i, "place", $"value.a{i}"))}}
            }
            fn first_state() -> u32 {
                let i = 0i;
            {{string.Concat(begin.Body.Select(l => $"    {l}\n"))}}    return bitcast<u32>({{first.Text}});
            }
            @compute @workgroup_size({{threads}})
            fn main{{Entry}}    find_columns();
                let blocks = ({{rowCount}} + {{shape.GroupRows - 1}}u) / {{shape.GroupRows}}u;
                let share = (blocks + {{threads - 1}}u) / {{threads}}u;
                let from_ = min(member * share, blocks);
                let end = min(from_ + share, blocks);
                var map = nothing();
                for (var block = from_; block < end; block++) { map = both(map, load_map(state[script[0]] + block * {{shape.MapWords}}u)); }
                maps[member] = map;
                workgroupBarrier();
                if (member == 0u) {
                    var carried: Carried;
                    carried.s = first_state();
                    for (var i = 0u; i < {{threads}}u; i++) {
                        starts[i] = carried;
                        carried = after(carried, maps[i]);
                    }
                    store_start(blocks, carried);
                }
                workgroupBarrier();
                var carried = starts[member];
                for (var block = from_; block < end; block++) {
                    store_start(block, carried);
                    carried = after(carried, load_map(state[script[0]] + block * {{shape.MapWords}}u));
                }
            }

            """.Replace("\r", ""), 0));

        var finishing = new StringBuilder($"fn finish(i: i32, state_: u32, {Each(i => $"total{i}: {TypeOf(i)}, ")}) -> Carried {{\n    let s = bitcast<i32>(state_);\n")
            .Append(Each(i => totals[i] ? $"    let sum{i} = total{i};\n" : $"    let sum{i} = bitcast<i32>(total{i});\n"));
        foreach (var line in making.Body) finishing.Append("    ").Append(line).Append('\n');
        finishing.Append($"    return Carried({Returned(made)});\n}}\n");
        kernels.Add(($"{common}{called}{found}{advancing}{finishing}" + $$"""
            var<workgroup> starts: array<Carried, {{threads}}>;
            @compute @workgroup_size({{threads}})
            fn main{{Entry}}    find_columns();
                let group = id.y * 32768u + id.x;
                let rows = {{rowCount}};
                let first = (group * {{threads}}u + member) * {{RowsInThread}}u;
                maps[member] = rows_of(first, rows);
                workgroupBarrier();
                if (member == 0u) {
                    let place = state[script[1]] + group * {{shape.StartWords}}u;
                    var carried: Carried;
                    carried.s = heap[place];
                    {{Each(i => $"carried.a{i} = {LoadTotal(i, "place")}; ")}}
                    for (var i = 0u; i < {{threads}}u; i++) {
                        starts[i] = carried;
                        carried = after(carried, maps[i]);
                    }
                }
                workgroupBarrier();
                var carried = starts[member];
                for (var row = first; row < min(first + {{RowsInThread}}u, rows); row++) {
                    let step = finish(bitcast<i32>(row), carried.s, {{Each(i => $"carried.a{i}, ")}});
                    carried.s = step.s;
                    {{Each(i => $"carried.a{i} = {Sum(i, $"carried.a{i}", $"step.a{i}")}; ")}}
                }
            }

            """.Replace("\r", ""), 0));
        WgslWriter[] all = [begin, moving, making];
        return ([.. all.SelectMany(w => w.Reads).Distinct()], [.. all.SelectMany(w => w.Counts).Append(rows).Distinct()]);

        string Returned((Leaf State, IReadOnlyList<Leaf> Amounts) result) =>
            $"bitcast<u32>({result.State.Text}), " + Each(i => totals[i] ? $"{result.Amounts[i].Text}, " : $"bitcast<u32>({result.Amounts[i].Text}), ");
    }
}
