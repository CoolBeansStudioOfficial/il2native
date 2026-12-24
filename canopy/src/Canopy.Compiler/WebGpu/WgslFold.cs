using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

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

    public override FoldShape? ShapeOf(int states, IReadOnlyList<bool> totals)
    {
        var start = 1 + totals.Sum(isWide => isWide ? 2 : 1);
        var threads = new[] { 256, 64 }.FirstOrDefault(t => t * (states * start + start) <= WordsInGroup);
        return threads == 0 ? null : new(threads * RowsInThread, states * start, start);
    }

    /// <summary>Over rows, over workgroups, and over rows again to make the results.</summary>
    public override int KernelsInFold => 3;

    public override KernelReads AddFold(
        int rows, int states, IReadOnlyList<bool> totals, IReadOnlyList<int> writes, IReadOnlyList<int> counted, Func<KernelWriter, Leaf> start,
        Func<KernelWriter, Leaf, (Leaf State, IReadOnlyList<Leaf> Amounts)> advance,
        Func<KernelWriter, Leaf, IReadOnlyList<Leaf>, (Leaf State, IReadOnlyList<Leaf> Amounts)> finish)
    {
        var shape = ShapeOf(states, totals)!;
        var threads = shape.GroupRows / RowsInThread;
        var begin = recorder.Record(w => [start(w)]);
        var moving = recorder.Record(w => advance(w, w.Named("s", Primitive.I32)) is var (after, amounts) ? [after, .. amounts] : []);
        var making = recorder.Record(w =>
            finish(w, w.Named("s", Primitive.I32), [.. totals.Select((isWide, i) => w.Named($"sum{i}", isWide ? Primitive.I64 : Primitive.I32))]) is var (after, amounts) ? [after, .. amounts] : []);
        var texts = new CardText[3];
        var reads = Later(() =>
        {
            Write();
            return texts[0];
        }, [begin, moving, making], [rows]);
        Later(() => texts[1], []);
        Later(() => texts[2], []);
        return reads;

        void Write()
        {
            Begin();
            var codes = new[] { begin, moving, making }.Select(w => Code(w).ToList()).ToList();
            var called = Called();
            const int State = -1;

            Primitive KindOf(int total) => total >= 0 && totals[total] ? Primitive.U64 : Primitive.U32;
            void Each(Action<int> body)
            {
                for (var i = 0; i < totals.Count; i++) body(i);
            }

            // Where a total is among the words of what is carried: after the state and the totals before it.
            int OffsetOf(int total) => 1 + totals.Take(total).Sum(isWide => isWide ? 2 : 1);

            // A few states are values of their own, and one of them is picked by comparing. Finding a place in an array that is
            // not known in advance makes some drivers keep the whole array in slow memory.
            var isPicked = states <= MostPicked;
            void At(CardText text, string map, int total, int state) => text.Do(Act.MapFieldOf, total, state, operands: map);
            void Pick(CardText text, string map, int total, string state)
            {
                if (!isPicked)
                {
                    text.Do(Act.PickPlace, total, operands: [map, state]);
                    return;
                }

                for (var k = 1; k < states; k++) text.Do(Act.PickOpen);
                At(text, map, total, 0);
                for (var k = 1; k < states; k++) text.Do(Act.PickNext, total, k, operands: [map, state]);
            }

            // Does something for each state, or for the one that a loop is at, whose number is i.
            void ForStates(CardText text, Action<int, string> body)
            {
                if (!isPicked)
                {
                    text.Fill("for (var i = 0u; i < §n0§u; i++) { ", states);
                    body(-1, "i");
                    text.Fill("}");
                    return;
                }

                for (var k = 0; k < states; k++)
                {
                    text.Fill("{ ");
                    body(k, k.ToString(System.Globalization.CultureInfo.InvariantCulture) + "u");
                    text.Fill("} ");
                }
            }

            void Sum(CardText text, int total, Action one, Action other)
            {
                text.Do(Act.SumOpen, kind: KindOf(total));
                one();
                text.Do(Act.SumBetween, kind: KindOf(total));
                other();
                text.Do(Act.SumClose, kind: KindOf(total));
            }

            void Fields(CardText text, int total)
            {
                if (isPicked)
                    for (var k = 0; k < states; k++) text.Do(Act.DeclareField, total, k, KindOf(total));
                else text.Do(Act.DeclareArray, total, states, KindOf(total));
            }

            var common = new CardText().Fill(Script + "// What is carried to a row, or what one row does to it.\nstruct Carried { s: u32, ");
            Each(i => common.Do(Act.DeclareTotal, i, kind: KindOf(i)));
            common.Fill("}\nstruct Map { ");
            Fields(common, State);
            Each(i => Fields(common, i));
            common.Fill("}\nfn after(before: Carried, map_: Map) -> Carried {\n    var map = map_;\n    var result: Carried;\n    result.s = ");
            Pick(common, "map", State, "before.s");
            common.Fill(";\n    ");
            Each(i =>
            {
                common.Fill("result.a§n0§ = ", i);
                Sum(common, i, () => common.Fill("before.a§n0§", i), () => Pick(common, "map", i, "before.s"));
                common.Fill("; ");
            });
            common.Fill("\n    return result;\n}\nfn both(first_: Map, second_: Map) -> Map {\n    var first = first_;\n    var second = second_;\n    var result: Map;\n    ");
            ForStates(common, (k, _) =>
            {
                common.Fill("let s = ");
                At(common, "first", State, k);
                common.Fill("; ");
                At(common, "result", State, k);
                common.Fill(" = ");
                Pick(common, "second", State, "s");
                common.Fill("; ");
                Each(i =>
                {
                    At(common, "result", i, k);
                    common.Fill(" = ");
                    Sum(common, i, () => At(common, "first", i, k), () => Pick(common, "second", i, "s"));
                    common.Fill("; ");
                });
            });
            common.Fill("\n    return result;\n}\nfn load_map(place: u32) -> Map {\n    var result: Map;\n    ");
            ForStates(common, (k, number) =>
            {
                common.Fill($"let at = place + {number} * §n0§u; ", shape.StartWords);
                At(common, "result", State, k);
                common.Fill(" = heap[at]; ");
                Each(i =>
                {
                    At(common, "result", i, k);
                    common.Fill(" = ").Do(Act.LoadTotal, i, OffsetOf(i), KindOf(i), operands: "at").Fill("; ");
                });
            });
            common.Fill("\n    return result;\n}\nfn nothing() -> Map {\n    var result: Map;\n    ");
            ForStates(common, (k, number) =>
            {
                At(common, "result", State, k);
                common.Fill($" = {number}; ");
            });
            common.Fill("\n    return result;\n}\n");

            // The rows of one thread, as one map.
            var columns = new SortedSet<int>(moving.Lines.Names.Concat(making.Lines.Names).Concat(begin.Lines.Names).Concat(writes));
            var sizes = new SortedSet<int>(moving.Lines.Sizes.Concat(making.Lines.Sizes).Concat(begin.Lines.Sizes));
            var found = new CardText();
            foreach (var column in columns) found.Fill("var<private> c§n0§: u32;\n", column);
            foreach (var column in sizes) found.Fill("var<private> n§n0§: u32;\n", column);
            found.Fill("fn find_columns() {\n");
            foreach (var column in columns) found.Fill("    c§n0§ = §p0§;\n", column);
            foreach (var column in sizes) found.Fill("    n§n0§ = §s0§;\n", column);
            found.Fill("}\n");
            var advancing = new CardText().Fill("fn advance(i: i32, state_: u32) -> Carried {\n    let s = bitcast<i32>(state_);\n").Add(codes[1], 1);
            Returned(advancing, moving.Lines.Given);
            advancing.Fill("fn rows_of(first: u32, rows: u32) -> Map {\n    var map = nothing();\n    for (var row = first; row < min(first + §n0§u, rows); row++) {\n        ", RowsInThread);
            ForStates(advancing, (k, _) =>
            {
                advancing.Fill("let step = advance(bitcast<i32>(row), ");
                At(advancing, "map", State, k);
                advancing.Fill("); ");
                At(advancing, "map", State, k);
                advancing.Fill(" = step.s; ");
                Each(i =>
                {
                    At(advancing, "map", i, k);
                    advancing.Fill(" = ");
                    Sum(advancing, i, () => At(advancing, "map", i, k), () => advancing.Fill("step.a§n0§", i));
                    advancing.Fill("; ");
                });
            });
            advancing.Fill("\n    }\n    return map;\n}\nvar<workgroup> maps: array<Map, §n0§>;\n", threads);
            const string Entry = "@compute @workgroup_size(§n0§)\nfn main(@builtin(workgroup_id) id: vec3<u32>, @builtin(local_invocation_index) member: u32) {\n    find_columns();\n";

            var mapping = new CardText().Add(common).Add(called).Add(found).Add(advancing).Fill(Entry + """
                    let group = id.y * 32768u + id.x;
                    maps[member] = rows_of((group * §n0§u + member) * §n1§u, §r2§);
                    workgroupBarrier();
                    for (var step = 1u; step < §n0§u; step *= 2u) {
                        if (member % (2u * step) == 0u) { maps[member] = both(maps[member], maps[member + step]); }
                        workgroupBarrier();
                    }
                    if (member != 0u) { return; }
                    let place = state[script[0]] + group * §n3§u;

                """, threads, RowsInThread, rows, shape.MapWords).Fill("    ");
            ForStates(mapping, (k, number) =>
            {
                mapping.Fill($"let at = place + {number} * §n0§u; heap[at] = ", shape.StartWords);
                At(mapping, "maps[0]", State, k);
                mapping.Fill("; ");
                Each(i => mapping.Do(Act.StoreTotal, i, OffsetOf(i), KindOf(i), operands: ["at", isPicked ? $"maps[0].a{i}_{k}" : $"maps[0].a{i}[i]"]));
            });
            texts[0] = mapping.Fill("\n}\n");

            // Drivers write a loop out as many times as it runs if they know how often, which takes them up to a second here.
            var starting = new CardText().Add(common).Add(called).Add(found).Fill("""
                var<workgroup> maps: array<Map, §n0§>;
                var<workgroup> starts: array<Carried, §n0§>;
                fn store_start(number: u32, value: Carried) {
                    let place = state[script[1]] + number * §n1§u;
                    heap[place] = value.s;

                """, threads, shape.StartWords).Fill("    ");
            Each(i => starting.Do(Act.StoreTotal, i, OffsetOf(i), KindOf(i), operands: ["place", $"value.a{i}"]));
            starting.Fill("\n}\nfn first_state() -> u32 {\n    let i = 0i;\n").Add(codes[0], 1).Fill("    return bitcast<u32>(").Do(Act.Put, operands: begin.Lines.Given[0]).Fill(");\n}\n" + Entry, threads);
            texts[1] = starting.Fill("""
                    let blocks = (§r0§ + §n1§u) / §n2§u;
                    let share = (blocks + §n3§u) / §n4§u;
                    let from_ = min(member * share, blocks);
                    let end = min(from_ + share, blocks);
                    var map = nothing();
                    for (var block = from_; block < end; block++) { map = both(map, load_map(state[script[0]] + block * §n5§u)); }
                    maps[member] = map;
                    workgroupBarrier();
                    if (member == 0u) {
                        var carried: Carried;
                        carried.s = first_state();
                        for (var i = 0u; i < min(blocks, §n4§u); i++) {
                            starts[i] = carried;
                            carried = after(carried, maps[i]);
                        }
                        store_start(blocks, carried);
                    }
                    workgroupBarrier();
                    var carried = starts[member];
                    for (var block = from_; block < end; block++) {
                        store_start(block, carried);
                        carried = after(carried, load_map(state[script[0]] + block * §n5§u));
                    }
                }

                """, rows, shape.GroupRows - 1, shape.GroupRows, threads - 1, threads, shape.MapWords);

            var finishing = new CardText().Add(common).Add(called).Add(found).Add(advancing).Fill("fn finish(i: i32, state_: u32, ");
            Each(i => finishing.Fill("total§n0§: ", i).Do(Act.PutType, kind: KindOf(i)).Fill(", "));
            finishing.Fill(") -> Carried {\n    let s = bitcast<i32>(state_);\n");
            Each(i => finishing.Fill(totals[i] ? "    let sum§n0§ = total§n0§;\n" : "    let sum§n0§ = bitcast<i32>(total§n0§);\n", i));
            finishing.Add(codes[2], 1);
            Returned(finishing, making.Lines.Given);
            finishing.Fill("var<workgroup> starts: array<Carried, §n0§>;\n" + Entry + """
                    let group = id.y * 32768u + id.x;
                    let rows = §r2§;
                    let first = (group * §n0§u + member) * §n1§u;
                    maps[member] = rows_of(first, rows);
                    workgroupBarrier();
                    if (member == 0u) {
                        let place = state[script[1]] + group * §n3§u;
                        var carried: Carried;
                        carried.s = heap[place];

                """, threads, RowsInThread, rows, shape.StartWords).Fill("        ");
            Each(i => finishing.Fill("carried.a§n0§ = ", i).Do(Act.LoadTotal, i, OffsetOf(i), KindOf(i), operands: "place").Fill("; "));
            finishing.Fill("""

                        for (var i = 0u; i < min((rows - min(rows, first) + §n0§u) / §n1§u, §n2§u); i++) {
                            starts[i] = carried;
                            carried = after(carried, maps[i]);
                        }
                    }
                    workgroupBarrier();
                    var carried = starts[member];
                    for (var row = first; row < min(first + §n1§u, rows); row++) {
                        let step = finish(bitcast<i32>(row), carried.s, 
                """, RowsInThread - 1, RowsInThread, threads);
            Each(i => finishing.Fill("carried.a§n0§, ", i));
            finishing.Fill(");\n        carried.s = step.s;\n        ");
            Each(i =>
            {
                finishing.Fill("carried.a§n0§ = ", i);
                Sum(finishing, i, () => finishing.Fill("carried.a§n0§", i), () => finishing.Fill("step.a§n0§", i));
                finishing.Fill("; ");
            });
            texts[2] = finishing.Fill("\n    }\n}\n");
            void Returned(CardText text, IReadOnlyList<Spelled> result)
            {
                text.Fill("    return Carried(bitcast<u32>(").Do(Act.Put, operands: result[0]).Fill("), ");
                Each(i => text.Fill(totals[i] ? "" : "bitcast<u32>(").Do(Act.Put, operands: result[1 + i]).Fill(totals[i] ? ", " : "), "));
                text.Fill(");\n}\n");
            }
        }
    }
}
