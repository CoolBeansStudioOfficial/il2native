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
        var writers = parts.Select(p => recorder.Record(p.Body)).ToList();
        return Later(() =>
        {
            var body = Parts(parts, writers);
            var marks = Marks(facts, changed);
            Finish("const uint phase = 1u;\n", marks + body + Canopy.Cuda.CudaLibrary.RowsOf(CountAt(rows), before: Find));
        }, writers, parts.Select(p => p.Rows));
    }

    /// <summary>
    /// Adds a kernel in which each lane of a warp takes 8 rows of a fact as one byte of bits. A warp lists the new rows that it
    /// finds, and then its lanes share out evenly what waits for all of them. Where only one row waits for what a thread just found, the thread goes on with that one at once, so a chain
    /// does not need a round for each of its steps.
    /// </summary>
    public override KernelReads AddPush(IReadOnlyList<Spreading> given, int changed, int passing)
    {
        var writers = given.SelectMany(f => f.Uses).Where(u => u.Target < 0).ToDictionary(u => u, u => recorder.Record(u.Body!));
        var reads = Later(IsWithoutRounds(given) ? () => AddSpread(given, writers, passing) : Rounds, writers.Values, given.Select(f => f.Rows));
        return reads with { Columns = [.. reads.Columns, .. given.SelectMany(f => f.Uses).SelectMany(u => new[] { u.Start, u.Members }).Where(c => c >= 0).Distinct()] };

        void Rounds()
        {
            var facts = given.Where(f => f.Uses.Count > 0).ToList();
            List<Spreading> all = [.. facts, .. given.Except(facts)];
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
                        bodies.Append($"                var i = (int){value};\n{Lines(writers[use])}");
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

            // The rows of every fact are taken 256 at a time, as bytes of bits, so all lanes of a warp are always at the same fact.
            var find = string.Concat(facts.Select((f, i) => $$"""
                                if (part == none) {
                                    var rows = (uint){{CountAt(f.Rows)}};
                                    var own_ = (rows + 255u) / 256u;
                                    if (share < own_) {
                                        part = {{i}}u;
                                        var next = (byte*)(phase == 1u ? c{{f.Next[1]}} : c{{f.Next[0]}});
                                        word = share * 32u + lane;
                                        if (word < (rows + 7u) / 8u) {
                                            bits = next[word];
                                            if (bits != 0u) { next[word] = 0u; }
                                        }
                                    } else { share -= own_; }
                                }

                """));
            Finish("own uint phase;\nconst ulong nowhere = 0xfffffffffffffffful;\n", marks + degrees + alone + chase + bodies + $$"""
                // For each warp: rows that something waits for, of which fact, and how much waits for those before.
                shared uint listed[2048];
                shared uint parts[2048];
                shared uint starts[2048];

                // A row that very many wait for is a job that every warp helps with: the row and its part, then how many wait, and in
                // a number of its own which of them are taken. Its epoch says that it is there.
                void offer(uint number, ulong epoch, uint part, uint row, uint degree) {
                    var job = wides(2u) + 2u * number;
                    job[0] = ((ulong)(degree | (part << 28)) << 32) | row;
                    release(job + 1, epoch);
                }
                void help(ulong epoch) {
                    var jobs = wides(2u);
                    var count = lane == 0u ? min(read(counter + 1), {{Canopy.Cuda.CudaLibrary.MostJobs}}u) : 0u;
                    count = shuffle(count, 0u);
                    for (uint i = 0u; i < count; i++) {
                        var job = jobs + 2u * i;
                        while (true) {
                            ulong taken = 0ul;
                            ulong what = 0ul;
                            if (lane == 0u) {
                                taken = acquire(job + 1);
                                what = job[0];
                                if ((taken & EPOCH) == epoch && (uint)taken < ((uint)(what >> 32) & 0xfffffffu)) { taken = atomicAdd(job + 1, 256ul); }
                            }
                            taken = shuffle(taken, 0u);
                            what = shuffle(what, 0u);
                            var degree = (uint)(what >> 32) & 0xfffffffu;
                            if ((taken & EPOCH) != epoch || (uint)taken >= degree) { break; }
                            for (uint at_ = (uint)taken + lane; at_ < min((uint)taken + 256u, degree); at_ += 32u) { spread((uint)(what >> 60), (uint)what, at_); }
                            any(true);
                        }
                    }
                }
                kernel(256) {
                    var all_ = {{string.Join(" + ", facts.Select(f => $"((uint){CountAt(f.Rows)} + 255u) / 256u"))}};
                    if (is_idle()) { all_ = 0u; }
                    phase = arg(1u);
                    find_columns();
                    var epoch = epoch_of(arg(0u));
                    var list = warp * 256u;
                    var before = (1u << lane) - 1u;
                    var is_over = false;
                    uint part = none;
                    uint word = 0u;
                    uint bits = 0u;
                    while (true) {
                        uint count = 0u;
                        uint total = 0u;

                        // A warp gathers rows until its list is nearly full or there are no more.
                        while (count <= 224u) {
                            if (!any(bits != 0u)) {
                                if (is_over) { break; }
                                var number = next_share((ulong)all_);
                                if (number >= (ulong)all_) {
                                    is_over = true;
                                    break;
                                }
                                var share = (uint)number;
                                part = none;
                {{find}}
                                continue;
                            }
                            uint row = 0u;
                            uint degree = 0u;
                            if (bits != 0u) {
                                row = word * 8u + ctz(bits);
                                bits = bits & (bits - 1u);
                                degree = waiting(part, row);
                                if (degree >= {{Canopy.Cuda.CudaLibrary.LargeJob}}u && degree < 0x10000000u && part < 16u) {
                                    var number = atomicAdd(counter + 1, 1u);
                                    if (number < {{Canopy.Cuda.CudaLibrary.MostJobs}}u) {
                                        offer(number, epoch, part, row, degree);
                                        degree = 0u;
                                    }
                                }
                            }
                            var mask = ballot(degree != 0u);
                            var sum = warp_sum(degree);
                            if (degree != 0u) {
                                var at_ = list + count + popc(mask & before);
                                listed[at_] = row;
                                parts[at_] = part;
                                starts[at_] = total + sum - degree;
                            }
                            count += popc(mask);
                            total += shuffle(sum, 31u);
                        }
                        if (count == 0u) {
                            // Other warps may still find more, but whoever does helps with it to the end.
                            help(epoch);
                            break;
                        }
                        any(true);

                        // Each lane takes every 32nd of what waits, and none waits for another.
                        for (uint mine = lane; mine < total; mine += 32u) {
                            uint low = 0u;
                            for (uint step = 128u; step > 0u; step = step / 2u) {
                                if (low + step < count) { if (starts[list + low + step] <= mine) { low += step; } }
                            }
                            spread(parts[list + low], listed[list + low], mine - starts[list + low]);
                        }
                        any(true);
                    }
                }
                """);
        }
    }
}
