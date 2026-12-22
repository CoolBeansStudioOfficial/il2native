using System.Text;
using Canopy.Compiler.Division;
using Canopy.Cuda;

namespace Canopy.Compiler.Cuda;

/// <summary>
/// The CUDA back end's kernel for facts that only say that something is so. It has no rounds: new rows go through a queue until
/// nothing is left.
/// </summary>
sealed partial class CudaKernels
{
    /// <summary>Whether facts can spread without rounds: each row then is in the queue once at most.</summary>
    static bool IsWithoutRounds(IReadOnlyList<Spreading> facts) => facts.All(f => f.Words < 0) && facts.Count(f => f.Uses.Count > 0) <= CudaLibrary.MostSpread;

    KernelReads AddSpread(IReadOnlyList<Spreading> given)
    {
        var facts = given.Where(f => f.Uses.Count > 0).ToList();
        List<Spreading> all = [.. facts, .. given.Except(facts)];
        var (reads, looked) = (new SortedSet<int>(), new SortedSet<int>(given.Select(f => f.Rows)));
        var degrees = new StringBuilder("uint waiting(uint part, uint row) {\n");
        var bodies = new StringBuilder("void spread(uint part, uint row, uint first) {\n    var left = first;\n");
        for (var i = 0; i < facts.Count; i++)
        {
            degrees.Append($"    if (part == {i}u) {{ return 0u");
            bodies.Append($"    if (part == {i}u) {{\n");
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
                    bodies.Append($"                mark{use.Target}({value});\n");
                }
                else
                {
                    var writer = Written(use.Body!);
                    reads.UnionWith(writer.Reads);
                    looked.UnionWith(writer.Counts);
                    bodies.Append($"                var i = (int){value};\n{Lines(writer)}");
                }

                bodies.Append("                return;\n            }\n            left -= count;\n        }\n");
            }

            degrees.Append("; }\n");
            bodies.Append("        return;\n    }\n");
        }

        degrees.Append("    return 0u;\n}\n");
        bodies.Append("}\n");
        var marks = new StringBuilder();
        for (var i = 0; i < all.Count; i++)
        {
            pointers.Add(all[i].Known);
            marks.Append($"void mark{all[i].Known}(uint row) {{\n    if (row >= (uint){CountAt(all[i].Rows)}) {{ return; }}\n    var bit = 1u << (row & 31u);\n    var word = row >> 5;\n")
                .Append($"    if ((read(&c{all[i].Known}[word]) & bit) != 0u) {{ return; }}\n    if ((atomicOr(&c{all[i].Known}[word], bit) & bit) != 0u) {{ return; }}\n")
                .Append(i < facts.Count ? $"    found(({i}u << 28) | row);\n}}\n" : "}\n");
        }

        foreach (var fact in facts) pointers.Add(fact.Next[0]);

        // Two rows that need each other may become known at the same time. Whoever comes later in the order of all fences sees both.
        var hasFences = facts.Any(f => f.Uses.Any(u => u.Target < 0));
        var shares = string.Concat(facts.Select((f, i) => $$"""
            if (part == none) {
                var rows = (uint){{CountAt(f.Rows)}};
                var own_ = (rows + 255u) / 256u;
                if (share < own_) {
                    part = {{i}}u;
                    if (share * 32u + lane < (rows + 7u) / 8u) { bits = ((byte*)c{{f.Next[0]}})[share * 32u + lane]; }
                } else { share -= own_; }
            }

            """));
        Finish("", $"{marks}{degrees}{bodies}" + CudaLibrary.Queue(
            string.Join(" + ", facts.Select(f => $"((uint){CountAt(f.Rows)} + 255u) / 256u")), $"var part = none;\nuint bits = 0u;\n{shares}{CudaLibrary.ListBits}", hasFences, Find));
        return new(reads, looked);
    }
}
