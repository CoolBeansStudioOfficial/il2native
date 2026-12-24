using System.Text;
using Canopy.Compiler.Division;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernel for facts that spread. It has no rounds: new rows, and those with a better value, go through a queue
/// until nothing is left.
/// </summary>
sealed partial class CudaKernels
{
    /// <summary>Whether there are few enough facts for an entry of the queue to say which it is of.</summary>
    static bool IsWithoutRounds(IReadOnlyList<Spreading> facts) => facts.Count(f => f.Uses.Count > 0) <= CudaLibrary.MostSpread;

    public override bool HasShortcuts(IReadOnlyList<Spreading> given) => IsWithoutRounds(given);

    public override KernelReads AddLinks(Func<KernelWriter, IReadOnlyList<Leaf>> link)
    {
        var writer = recorder.Record(link);
        return Later(() =>
        {
            var lines = Lines(writer);
            var leaves = writer.Lines.Given;
            Finish("", $$"""
                void each(uint row) {
                    var i = (int)row;
                {{lines}}    store_link(row, (uint)({{leaves[0].Text}}), (uint)({{leaves[1].Text}}), {{leaves[2].Text}}, {{leaves[3].Text}}, {{leaves[4].Text}});
                }

                """.Insert(0, CudaShortcuts.StoreLink) + CudaLibrary.RowsOf("at(0u)", before: Find));
        }, [writer]);
    }

    /// <param name="passing">How many lists of links shortcuts can be found from.</param>
    void AddSpread(IReadOnlyList<Spreading> given, Dictionary<Waiting, KernelWriter> writers, int passing)
    {
        var facts = given.Where(f => f.Uses.Count > 0).ToList();
        List<Spreading> all = [.. facts, .. given.Except(facts)];
        var degrees = new StringBuilder("uint waiting(uint part, uint row) {\n");
        var bodies = new StringBuilder("void spread(uint part, uint row, uint first) {\n    var left = first;\n");
        for (var i = 0; i < facts.Count; i++)
        {
            degrees.Append($"    if (part == {i}u) {{ return {(passing > 0 ? $"shortcuts_of({i}u, row)" : "0u")}");
            bodies.Append($"    if (part == {i}u) {{\n");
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
                    bodies.Append($"                mark{use.Target}({value});\n");
                }
                else
                {
                    bodies.Append($"                var i = (int){value};\n{Lines(writers[use])}");
                }

                bodies.Append("                return;\n            }\n            left -= count;\n        }\n");
            }

            degrees.Append("; }\n");
            var word = facts[i].Words < 0 ? "0u" : $"{(facts[i].IsSmallest ? "" : "~")}read(&c{facts[i].Words}[row])";
            bodies.Append(passing > 0 ? $"        go_far({i}u, row, left, {word});\n        return;\n    }}\n" : "        return;\n    }\n");
        }

        degrees.Append("    return 0u;\n}\n");
        bodies.Append("}\n");
        var marks = new StringBuilder();
        var keys = new StringBuilder("uint key_of(uint entry) {\n    var row = entry & 0xfffffffu;\n");
        var due = new StringBuilder("bool is_due(uint part, uint row) {\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n");
        var began = new StringBuilder("void began(uint entry) {\n    var row = entry & 0xfffffffu;\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n");
        for (var i = 0; i < all.Count; i++)
        {
            pointers.Add(all[i].Known);
            if (all[i].Words >= 0)
            {
                // A value that is the worst there can be says nothing about whether the row is known, but any other says that it is.
                // The bits of what is new say which rows are in the queue. A row whose value gets better while it is there is taken out
                // with the better one, because the bit is taken away first and the value read after that.
                pointers.Add(all[i].Words);
                var (isSmallest, known) = (all[i].IsSmallest, all[i].Known);
                marks.Append($"void mark{known}(uint row, uint value) {{\n    if (row >= (uint){CountAt(all[i].Rows)}) {{ return; }}\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n")
                    .Append($"    var best = read(&c{all[i].Words}[row]);\n    if (best {(isSmallest ? "<=" : ">=")} value && best != {(isSmallest ? "none" : "0u")}) {{ return; }}\n")
                    .Append($"    best = atomic{(isSmallest ? "Min" : "Max")}(&c{all[i].Words}[row], value);\n    var had = best != {(isSmallest ? "none" : "0u")};\n")
                    .Append($"    if (had) {{ if (best {(isSmallest ? "<=" : ">=")} value) {{ return; }} }} else {{ if ((atomicOr(&c{known}[word], bit) & bit) != 0u && best {(isSmallest ? "<=" : ">=")} value) {{ return; }} }}\n")
                    .Append(i >= facts.Count ? "}\n" : $$"""
                            if (had) { atomicAdd(&agains[warp], 1u); }
                            if (is_far({{(isSmallest ? "value" : "~value")}})) {
                                atomicOrOrdered(&c{{all[i].Next[1]}}[word], bit);
                                stays_far({{(isSmallest ? "value" : "~value")}});
                                return;
                            }
                            if ((atomicOrOrdered(&c{{all[i].Next[0]}}[word], bit) & bit) == 0u) { found(({{i}}u << 28) | row); }
                        }

                        """);
                if (i >= facts.Count) continue;
                pointers.Add(all[i].Next[1]);
                var key = $"{(isSmallest ? "" : "~")}read(&c{all[i].Words}[row])";
                keys.Append($"    if (entry >> 28 == {i}u) {{ return {key}; }}\n");
                began.Append($$"""
                        if (entry >> 28 == {{i}}u) {
                            atomicAndOrdered(&c{{all[i].Next[0]}}[word], ~bit);
                            if ((read(&c{{all[i].Next[1]}}[word]) & bit) != 0u) { atomicAndOrdered(&c{{all[i].Next[1]}}[word], ~bit); }
                        }

                    """);
                due.Append($$"""
                        if (part == {{i}}u) {
                            var own = {{key}};
                            if (is_far(own)) {
                                stays_far(own);
                                return false;
                            }
                            atomicAndOrdered(&c{{all[i].Next[1]}}[word], ~bit);
                            return (atomicOrOrdered(&c{{all[i].Next[0]}}[word], bit) & bit) == 0u;
                        }

                    """);
                continue;
            }

            marks.Append($"void mark{all[i].Known}(uint row) {{\n    if (row >= (uint){CountAt(all[i].Rows)}) {{ return; }}\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n")
                .Append($"    if ((read(&c{all[i].Known}[word]) & bit) != 0u) {{ return; }}\n    if ((atomicOr(&c{all[i].Known}[word], bit) & bit) != 0u) {{ return; }}\n")
                .Append(i < facts.Count ? $"    found(({i}u << 28) | row);\n}}\n" : "}\n");
        }

        foreach (var fact in facts) pointers.Add(fact.Next[0]);

        began.Append("}\n");
        keys.Append("    return 0u;\n}\n");
        due.Append("    return false;\n}\n");

        // Two rows that need each other may become known at the same time. Whoever comes later in the order of all fences sees both.
        var hasFences = facts.Any(f => f.Uses.Any(u => u.Target < 0));
        var isRing = all.Any(f => f.Words >= 0);
        var shares = string.Concat(facts.Select((f, i) => $$"""
            if (part == none) {
                var rows = (uint){{CountAt(f.Rows)}};
                var own_ = (rows + 255u) / 256u;
                if (share < own_) {
                    part = {{i}}u;
                    if (share * 32u + lane < (rows + 7u) / 8u) { bits = {{(f.Words >= 0 ? $"phase == 0u ? ((byte*)c{f.Next[0]})[share * 32u + lane] : ((byte*)c{f.Next[1]})[share * 32u + lane]" : isRing ? $"phase == 0u ? ((byte*)c{f.Next[0]})[share * 32u + lane] : 0u" : $"((byte*)c{f.Next[0]})[share * 32u + lane]")}}; }
                } else { share -= own_; }
            }

            """));
        if (isRing) shares += "if (phase != 0u) { for (uint i = 0u; i < 8u; i++) { if ((bits >> i & 1u) != 0u) { if (!is_due(part, share * 256u + lane * 8u + i)) { bits = bits & ~(1u << i); } } } }\n";
        var isStopped = passing > 0 || Spreading.LinksOf(given).Count > 0;
        var shortcuts = passing > 0 ? CudaShortcuts.Along(8 + passing, string.Concat(facts.Select((f, i) =>
            $"    if (to - (uint)state[arg({11 + passing + i}u)] < (uint){CountAt(f.Rows)}) {{ mark{f.Known}(to - (uint)state[arg({11 + passing + i}u)]{(f.Words < 0 ? "" : f.IsSmallest ? ", word" : ", ~word")}); return; }}\n"))) : "";
        Finish("", $"{marks}{shortcuts}{degrees}{bodies}{(isRing ? $"{began}{keys}{due}" : "")}" + CudaLibrary.Queue(
            string.Join(" + ", facts.Select(f => $"((uint){CountAt(f.Rows)} + 255u) / 256u")), $"var part = none;\nuint bits = 0u;\n{shares}{CudaLibrary.ListBits}", hasFences, passing > 0 ? $"{Find} find_shortcuts();" : Find, isRing, stop: isStopped ? 5 : -1, chains: passing == 0 ? "" : CudaShortcuts.HasChains(facts.Count, string.Concat(facts.Select((f, i) => $"if (part == {i}u) {{ rows = (uint){CountAt(f.Rows)}; }}\n")))));
    }
}
