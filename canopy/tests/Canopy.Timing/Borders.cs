using System.Text;

/// <summary>
/// For each number, a made program that sits on its border, with how far it is on either side as a parameter. Where today's programs stay
/// far from a number, these say from where on dividing begins to pay.
/// </summary>
static class Borders
{
    /// <summary>
    /// Rules over the same rows that together write <paramref name="columns"/> columns, four each, with nothing carried from row to row.
    /// </summary>
    public static string Columns(int columns)
    {
        var rules = columns / 4;
        var text = new StringBuilder("[Table] public readonly partial record struct N(int X, int Y);\n");
        for (var i = 0; i < rules; i++) text.Append($"[Fact(Combine.Only)] public readonly partial record struct F{i}(Ref<N> N, int A, int B, int C, int D);\n");
        text.Append("[Stage(Reads = [typeof(N)])] public static class Rules\n{\n");
        for (var i = 0; i < rules; i++)
            text.Append($"    [Rule] static Facts<F{i}> R{i}(Table<N> ns) => from n in ns.Rows select new F{i}(n, n.X + {4 * i}, n.Y * {4 * i + 3}, n.X ^ (n.Y + {i}), n.X * 5 + {i});\n");
        text.Append("}\n");
        return text.Append(Rest(string.Join(", ", Enumerable.Range(0, rules).Select(i => $"typeof(F{i})")))).ToString();
    }

    /// <summary>Two rules with the same long body over different columns, of <paramref name="steps"/> steps of two operations.</summary>
    public static string Shared(int steps)
    {
        var text = new StringBuilder("[Table] public readonly partial record struct N(int X, int Y);\n");
        foreach (var name in (string[])["F", "G"]) text.Append($"[Fact(Combine.Only)] public readonly partial record struct {name}(Ref<N> N, int A);\n");
        text.Append("[Stage(Reads = [typeof(N)])] public static class Rules\n{\n");
        foreach (var (name, one, other) in ((string, string, string)[])[("F", "n.X", "n.Y"), ("G", "n.Y", "n.X")])
        {
            text.Append($"    [Rule] static Facts<{name}> Of{name}(Table<N> ns) => from n in ns.Rows\n        let v0 = {one} * 31 + {other}\n");
            for (var i = 1; i < steps; i++) text.Append($"        let v{i} = (v{i - 1} ^ (v{i - 1} >> {1 + i % 13})) * {2 * i + 3}\n");
            text.Append($"        select new {name}(n, v{steps - 1});\n");
        }

        text.Append("}\n");
        return text.Append(Rest("typeof(F), typeof(G)")).ToString();
    }

    static string Rest(string outputs) => $$"""
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Rules)], Outputs = [{{outputs}}])] public static partial class P;
        public static class Timed
        {
            public static Func<double> On(string program, Device device)
            {
                var input = new P.Input();
                for (var i = 0; i < 1 << 20; i++) input.N.Add(new(i % 97, i));
                return Once.Of(options => P.Run(input, device, options), program, device);
            }
        }
        """;
}
