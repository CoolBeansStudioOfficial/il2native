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

    /// <summary>
    /// A repeat whose rules go the same way through different tables of links, each with a condition of <paramref name="steps"/> steps of two
    /// operations. Its pairs are found one after the other without rounds on CUDA, where a kernel has a part for each step of each rule.
    /// </summary>
    public static string Shared(int steps)
    {
        string[] links = ["A", "B", "C"];
        var text = new StringBuilder("[Table] public readonly partial record struct N(int X, int Y);\n");
        foreach (var name in links) text.Append($"[Table] public readonly partial record struct {name}(Ref<N> From, Ref<N> To);\n");
        text.Append("[Fact(Combine.Any)] public readonly partial record struct Pair(Ref<N> Start, Ref<N> At);\n");
        text.Append("[Repeat(BoundedBy = \"how many pairs there are\")] static class Going\n{\n    [Rule] static Facts<Pair> First(Table<A> all) => from link in all.Rows select new Pair(link.From, link.To);\n");
        foreach (var name in links)
        {
            text.Append($"    [Rule] static Facts<Pair> Over{name}(Table<Pair> pairs, Table<{name}> all) => from pair in pairs join link in all.Rows on pair.At equals link.From\n        let v0 = pair.Start.X * 31 + link.To.Y\n");
            for (var i = 1; i < steps; i++) text.Append($"        let v{i} = (v{i - 1} ^ (v{i - 1} >> {1 + i % 13})) * {2 * i + 3}\n");
            text.Append($"        where (v{steps - 1} & 7) != 0 select new Pair(pair.Start, link.To);\n");
        }

        text.Append("}\n");
        return text.Append("""
            [Stage(Reads = [typeof(N), typeof(A), typeof(B), typeof(C)], Rules = [typeof(Going)])] public static class Rules;
            [Pipeline(Inputs = [typeof(N), typeof(A), typeof(B), typeof(C)], Stages = [typeof(Rules)], Outputs = [typeof(Pair)])] public static partial class P;
            public static class Timed
            {
                public static Func<double> On(string program, Device device)
                {
                    const int Rows = 1200;
                    var (random, input) = (new Random(1), new P.Input());
                    var rows = input.N.Reserve(Rows);
                    for (var i = 0; i < Rows; i++) input.N[rows[i]] = new(random.Next(1000), random.Next(1000));
                    for (var i = 0; i < 2 * Rows; i++)
                    {
                        input.A.Add(new(rows[random.Next(Rows)], rows[random.Next(Rows)]));
                        input.B.Add(new(rows[random.Next(Rows)], rows[random.Next(Rows)]));
                        input.C.Add(new(rows[random.Next(Rows)], rows[random.Next(Rows)]));
                    }

                    return Once.Of(options => P.Run(input, device, options), program, device);
                }
            }
            """).ToString();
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
