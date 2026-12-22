using System.Text;
using Canopy.Compiler.Division;

namespace Canopy.Compiler.Cuda;

/// <summary>The CUDA back end's kernels for facts that spread from row to row.</summary>
sealed partial class CudaKernels
{
    /// <summary>The functions that mark a row of each fact.</summary>
    string Marks(IReadOnlyList<Spreading> facts, int changed)
    {
        var text = new StringBuilder();
        pointers.Add(changed);
        foreach (var fact in facts)
        {
            pointers.UnionWith([fact.Known, .. fact.Next]);
            var enlist = fact.Uses.Count == 0 ? "" : $"    atomicOr(&(phase == 0u ? c{fact.Next.ElementAtOrDefault(1)} : c{fact.Next.ElementAtOrDefault(0)})[word], bit);\n    write(c{changed}, 1u);\n";
            var isKnown = $"    if ((read(&c{fact.Known}[word]) & bit) != 0u) {{ return; }}\n    if ((atomicOr(&c{fact.Known}[word], bit) & bit) != 0u) {{ return; }}\n";
            if (fact.Words >= 0)
            {
                // A row may have its bit a little before its value is seen. Until then the value is the worst there is, and whoever
                // reads it goes over the row again once the better one is there.
                pointers.Add(fact.Words);
                isKnown = $"    var before = atomic{(fact.IsSmallest ? "Min" : "Max")}(&c{fact.Words}[row], value);\n"
                    + $"    var had = (atomicOr(&c{fact.Known}[word], bit) & bit) != 0u;\n    if (had && before {(fact.IsSmallest ? "<=" : ">=")} value) {{ return; }}\n";
            }

            text.Append($"void mark{fact.Known}(uint row{(fact.Words >= 0 ? ", uint value" : "")}) {{\n    if (row >= (uint){CountAt(fact.Rows)}) {{ return; }}\n")
                .Append($"    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n{isKnown}{enlist}}}\n");
        }

        return text.ToString();
    }

    public override KernelReads AddFirst(IReadOnlyList<(int Rows, Action<KernelWriter> Body)> parts, IReadOnlyList<Spreading> facts, int changed, int rows)
    {
        Begin();
        var writers = new List<CudaWriter>();
        var body = Parts(parts, writers);
        var marks = Marks(facts, changed);
        Finish("const uint phase = 1u;\n", marks + body + Canopy.Cuda.CudaLibrary.RowsOf(CountAt(rows), before: Find));
        return ReadsOf(writers, [.. parts.Select(p => p.Rows)]);
    }

    /// <summary>
    /// Adds a kernel in which each lane of a warp takes 32 rows of a fact as one word of bits. Each lane that has a new row
    /// offers it, and the warp shares out evenly what waits for all of them. That takes a few exchanges between registers and
    /// no memory. Where only one row waits for what a thread just found, the thread goes on with that one at once, so a chain
    /// does not need a round for each of its steps.
    /// </summary>
    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed)
    {
        Begin();
        var facts = given.Where(f => f.Uses.Count > 0).ToList();
        List<Spreading> all = [.. facts, .. given.Except(facts)];
        var (reads, looked) = (new SortedSet<int>(), new SortedSet<int>(given.Select(f => f.Rows)));
        var degrees = new StringBuilder("uint waiting(uint part, uint row) {\n");
        var alone = new StringBuilder("ulong only(uint part, uint row) {\n");
        var bodies = new StringBuilder("void spread(uint part, uint row, uint first) {\n    var left = first;\n");
        for (var i = 0; i < facts.Count; i++)
        {
            degrees.Append($"    if (part == {i}u) {{\n        if (row >= (uint){CountAt(facts[i].Rows)}) {{ return 0u; }}\n        return 0u");
            bodies.Append($"    if (part == {i}u) {{\n");
            alone.Append($"    if (part == {i}u) {{\n");
            foreach (var use in facts[i].Uses)
            {
                var known = new[] { use.Start, use.Members }.Where(c => c >= 0).ToList();
                reads.UnionWith(known);
                pointers.UnionWith(known);
                var value = use.Members < 0 ? "row" : $"c{use.Members}[place]";
                degrees.Append(use.Start < 0 ? " + 1u" : $" + c{use.Start}[row + 1u] - c{use.Start}[row]");
                bodies.Append(use.Start < 0 ? "        {\n            var begin = row;\n            uint count = 1u;\n" : $"        {{\n            var begin = c{use.Start}[row];\n            var count = c{use.Start}[row + 1u] - begin;\n")
                    .Append("            if (left < count) {\n                var place = begin + left;\n");
                if (use.Target >= 0)
                {
                    var target = all.FindIndex(f => f.Known == use.Target);
                    bodies.Append($"                chase({target}u, {value});\n");
                    alone.Append(use.Start < 0
                        ? $"        {{ var place = row; return ((ulong){target}u << 32) | {value}; }}\n"
                        : $"        {{ var place = c{use.Start}[row]; if (c{use.Start}[row + 1u] != place) {{ return ((ulong){target}u << 32) | {value}; }} }}\n");
                }
                else
                {
                    alone.Append(use.Start < 0 ? "        return nowhere;\n" : $"        if (c{use.Start}[row + 1u] != c{use.Start}[row]) {{ return nowhere; }}\n");
                    var writer = Written(use.Body!);
                    reads.UnionWith(writer.Reads);
                    looked.UnionWith(writer.Counts);
                    bodies.Append($"                var i = (int){value};\n{Lines(writer)}");
                }

                bodies.Append("                return;\n            }\n            left -= count;\n        }\n");
            }

            degrees.Append(";\n    }\n");
            bodies.Append("        return;\n    }\n");
            alone.Append("        return nowhere;\n    }\n");
        }

        degrees.Append("    return 0u;\n}\n");
        bodies.Append("}\n");
        alone.Append("    return nowhere;\n}\n");
        var chase = new StringBuilder("bool fresh(uint part, uint row) {\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n");
        for (var i = 0; i < all.Count; i++)
        {
            pointers.Add(all[i].Known);
            chase.Append($"    if (part == {i}u) {{\n        if (row >= (uint){CountAt(all[i].Rows)}) {{ return false; }}\n        if ((read(&c{all[i].Known}[word]) & bit) != 0u) {{ return false; }}\n")
                .Append($"        return (atomicOr(&c{all[i].Known}[word], bit) & bit) == 0u;\n    }}\n");
        }

        chase.Append("    return false;\n}\nvoid enlist(uint part, uint row) {\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n");
        for (var i = 0; i < facts.Count; i++) chase.Append($"    if (part == {i}u) {{ atomicOr(&(phase == 0u ? c{facts[i].Next[1]} : c{facts[i].Next[0]})[word], bit); }}\n");
        chase.Append($$"""
                write(c{{changed}}, 1u);
            }
            void chase(uint first_part, uint first_row) {
                var part = first_part;
                var row = first_row;
                for (uint step = 0u; ; step++) {
                    if (!fresh(part, row)) { return; }
                    var count = waiting(part, row);
                    if (count == 0u) { return; }
                    if (count > 1u || step == 4095u) { break; }
                    var next = only(part, row);
                    if (next == nowhere) { break; }
                    part = (uint)(next >> 32);
                    row = (uint)next;
                }
                enlist(part, row);
            }

            """);
        var marks = Marks(all, changed);

        // The words of every fact are taken 32 at a time, so all lanes of a warp are always at the same fact.
        var find = string.Concat(facts.Select((f, i) => $$"""
                    if (part == none) {
                        var rows = (uint){{CountAt(f.Rows)}};
                        var own_ = (rows + 1023u) / 1024u;
                        if (share < own_) {
                            part = {{i}}u;
                            next = phase == 1u ? c{{f.Next[1]}} : c{{f.Next[0]}};
                            words_ = (rows + 31u) / 32u;
                        } else { share -= own_; }
                    }

            """));
        Finish("own uint phase;\nconst ulong nowhere = 0xfffffffffffffffful;\n", marks + degrees + alone + chase + bodies + $$"""
            kernel(256) {
                var all_ = {{string.Join(" + ", facts.Select(f => $"((uint){CountAt(f.Rows)} + 1023u) / 1024u"))}};
                if (is_idle()) { all_ = 0u; }
                phase = arg(0u);
                find_columns();
                while (true) {
                    var number = next_share();
                    if (number >= (ulong)all_) { break; }
                    var share = (uint)number;
                    var part = none;
                    var next = c{{facts[0].Next[0]}};
                    uint words_ = 0u;
            {{find}}
                    var word = share * 32u + lane;
                    uint bits = 0u;
                    if (word < words_) { bits = next[word]; }
                    if (bits != 0u) { next[word] = 0u; }
                    while (any(bits != 0u)) {
                        uint row = 0u;
                        uint degree = 0u;
                        if (bits != 0u) {
                            row = word * 32u + ctz(bits);
                            bits = bits & (bits - 1u);
                            degree = waiting(part, row);
                        }
                        var sum = warp_sum(degree);
                        var total = shuffle(sum, 31u);
                        var start = sum - degree;
                        for (uint done = 0u; done < total; done += 32u) {
                            var mine = done + lane;
                            uint low = 0u;
                            for (uint step = 16u; step > 0u; step = step / 2u) { if (shuffle(sum, low + step - 1u) <= mine) { low += step; } }
                            var from = shuffle(row, low);
                            var before = shuffle(start, low);
                            if (mine < total) { spread(part, from, mine - before); }
                        }
                    }
                }
            }
            """);
        return new(reads, looked);
    }
}
