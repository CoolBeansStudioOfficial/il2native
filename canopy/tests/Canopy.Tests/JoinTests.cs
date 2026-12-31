using System.Reflection;
using System.Text;
using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using Canopy.Parallel;

namespace CanopyTests;

/// <summary>
/// Rules that join several tables in random ways: in a row, all with one, and in circles. Solving puts these joins in
/// another order, leaves some out and splits some, and none of that may change a result.
/// </summary>
public class JoinTests
{
    const string Tables = """
        [Table] public readonly partial record struct N(int X);
        [Table] public readonly partial record struct P(int A, int B, Ref<N> N, Range<N> Some);
        [Table] public readonly partial record struct Q(int A, int B, Ref<N> N, Range<N> Some);
        [Table] public readonly partial record struct R(int A, int B, Ref<N> N, Range<N> Some);

        """;

    static string Program(Random random, int rules)
    {
        var (facts, body) = (new StringBuilder(), new StringBuilder());
        for (var i = 0; i < rules; i++)
        {
            string[] tables = [.. Enumerable.Range(0, random.Next(2, 5)).Select(_ => "PQR"[random.Next(3)].ToString())];
            string Column(int last) => $"t{random.Next(last)}.{"AB"[random.Next(2)]}";
            var computed = new List<int>();
            string Simple(int last) => computed.Count > 0 && random.Next(2) == 0 ? $"v{computed[random.Next(computed.Count)]}" : Column(last);

            // A key may come from several of the rows before it.
            string Key(int last) => random.Next(4) == 0 ? $"({Column(last)} < {random.Next(4)} ? {Simple(last)} : {Simple(last)})" : Simple(last);
            var query = new StringBuilder($"from t0 in t{tables[0].ToLowerInvariant()}");
            if (random.Next(3) == 0)
            {
                query.Append(" from e in t0.Some.Rows let v0 = e.X + t0.A");
                computed.Add(0);
            }

            for (var j = 1; j < tables.Length; j++)
            {
                var both = random.Next(2) == 0;
                var name = $"t{tables[j].ToLowerInvariant()}";
                query.Append(both
                    ? $" join t{j} in {name} on new {{ X = {Key(j)}, Y = {Key(j)} }} equals new {{ X = t{j}.A, Y = t{j}.B }}"
                    : $" join t{j} in {name} on {Key(j)} equals t{j}.{"AB"[random.Next(2)]}");
                if (random.Next(4) == 0)
                {
                    query.Append($" let v{j} = {Column(j + 1)} + 1 where v{j} != {random.Next(4)}");
                    computed.Add(j);
                }

                if (random.Next(3) == 0) query.Append($" where {Column(j + 1)} {(random.Next(2) == 0 ? "!=" : "<=")} {(random.Next(2) == 0 ? Column(j + 1) : random.Next(5))}");
            }

            string Any() => computed.Count > 0 && random.Next(4) == 0 ? $"v{computed[^1]}" : Column(tables.Length);
            var (combine, columns, values) = random.Next(5) switch
            {
                0 => ("Any", "int A", Any()),
                1 => ("Any", "int A, int B", $"{Any()}, {Any()}"),
                2 => ("Max", "int A, int B", $"{Any()}, {Any()}"),
                3 => ("Min", "Ref<N> N, int B", $"t{random.Next(tables.Length)}.N, {Any()}"),
                _ => ("Sum", "Ref<N> N, long B", $"t{random.Next(tables.Length)}.N, {Any()}"),
            };
            facts.Append($"[Fact(Combine.{combine})] public readonly partial record struct F{i}({columns});\n");
            body.Append($"    [Rule] static Facts<F{i}> Rule{i}(Table<P> tp, Table<Q> tq, Table<R> tr) => {query} select new F{i}({values});\n");
        }

        return Wrap(facts, body, rules);
    }

    /// <summary>A program of some rules over the tables, with what fills them.</summary>
    static string Wrap(StringBuilder facts, StringBuilder body, int rules)
    {
        // A rule may be given only what it reads.
        foreach (var name in "PQR")
            body = new(string.Join("\n", body.ToString().Split('\n').Select(line => line.Contains($"in t{char.ToLowerInvariant(name)}") ? line : line.Replace($"Table<{name}> t{char.ToLowerInvariant(name)}, ", "").Replace($", Table<{name}> t{char.ToLowerInvariant(name)}", ""))));
        return Tables + facts + "static class Rules\n{\n" + body + "}\n"
            + "[Stage(Reads = [typeof(N), typeof(P), typeof(Q), typeof(R)], Rules = [typeof(Rules)])] public static class S;\n"
            + $"[Pipeline(Inputs = [typeof(N), typeof(P), typeof(Q), typeof(R)], Stages = [typeof(S)], Outputs = [{string.Join(", ", Enumerable.Range(0, rules).Select(i => $"typeof(F{i})"))}])] public static partial class Joined;\n"
            + """
            public static class Host
            {
                public static object Fill(int seed, int rows, int values)
                {
                    var random = new Random(seed);
                    var input = new Joined.Input();
                    var ns = input.N.AddRange([.. Enumerable.Range(0, 5).Select(i => new N(i))]);
                    for (var i = random.Next(rows + 1); i > 0; i--) input.P.Add(new(random.Next(values), random.Next(values), ns[random.Next(5)], ns.Part(random.Next(5), random.Next(3))));
                    for (var i = random.Next(rows + 1); i > 0; i--) input.Q.Add(new(random.Next(values), random.Next(values), ns[random.Next(5)], ns.Part(random.Next(5), random.Next(3))));
                    for (var i = random.Next(rows + 1); i > 0; i--) input.R.Add(new(random.Next(values), random.Next(values), ns[random.Next(5)], ns.Part(random.Next(5), random.Next(3))));
                    return input;
                }
            }
            """.Replace("Enumerable", "System.Linq.Enumerable").Replace(".Select(i => new N(i))", ".ToArray()").Replace("[.. System.Linq.Enumerable.Range(0, 5).ToArray()]", "[new(0), new(1), new(2), new(3), new(4)]");
    }

    /// <summary>
    /// Rules whose tables are the links of a random pattern of up to five variables: circles of three to five, a diamond, cliques and whatever
    /// else is in one piece. A link goes either way, and joins the rows before it on one variable or on both.
    /// </summary>
    static string Pattern(Random random, int rules)
    {
        var (facts, body) = (new StringBuilder(), new StringBuilder());
        for (var i = 0; i < rules; i++)
        {
            (int, int)[] links = random.Next(4) switch
            {
                0 => Circle(random.Next(3, 6)),
                1 => [(0, 1), (1, 2), (0, 2), (1, 3), (2, 3)],
                2 => [(0, 1), (1, 2), (0, 2), (2, 3), (0, 3), (1, 3)],
                _ => Connected(random.Next(3, 6), random.Next(3, 7)),
            };
            var bound = new Dictionary<int, string>();
            var names = new List<string>();
            var query = new StringBuilder();
            foreach (var (one, two) in links)
            {
                var (from, to) = random.Next(2) == 0 && !bound.ContainsKey(one) && !bound.ContainsKey(two) ? (two, one) : (one, two);
                // A link whose first end is new is read the other way round if that joins it by a variable that is there.
                var table = "PQR"[random.Next(3)];
                var t = $"t{names.Count}";
                var (a, b) = random.Next(2) == 0 ? ("A", "B") : ("B", "A");
                if (names.Count == 0) query.Append($"from {t} in t{char.ToLowerInvariant(table)}");
                else if (bound.TryGetValue(from, out var x) && bound.TryGetValue(to, out var y))
                    query.Append($" join {t} in t{char.ToLowerInvariant(table)} on new {{ X = {x}, Y = {y} }} equals new {{ X = {t}.{a}, Y = {t}.{b} }}");
                else if (bound.TryGetValue(from, out x)) query.Append($" join {t} in t{char.ToLowerInvariant(table)} on {x} equals {t}.{a}");
                else query.Append($" join {t} in t{char.ToLowerInvariant(table)} on {bound[to]} equals {t}.{b}");
                bound.TryAdd(from, $"{t}.{a}");
                bound.TryAdd(to, $"{t}.{b}");
                names.Add(t);
                if (random.Next(8) == 0) query.Append($" where {bound[from]} != {bound[to]}");
            }

            string Any() => bound.Values.ElementAt(random.Next(bound.Count));
            var (combine, columns, values) = random.Next(5) switch
            {
                0 => ("Any", "int A", Any()),
                1 => ("Any", "int A, int B, int C", $"{Any()}, {Any()}, {Any()}"),
                2 => ("Max", "int A, int B", $"{Any()}, {Any()}"),
                3 => ("Sum", "int A, long B", $"{Any()}, {Any()}"),
                _ => ("Sum", "Ref<N> N, long B", $"{names[random.Next(names.Count)]}.N, 1"),
            };
            facts.Append($"[Fact(Combine.{combine})] public readonly partial record struct F{i}({columns});\n");
            body.Append($"    [Rule] static Facts<F{i}> Rule{i}(Table<P> tp, Table<Q> tq, Table<R> tr) => {query} select new F{i}({values});\n");
        }

        return Wrap(facts, body, rules);

        static (int, int)[] Circle(int length) => [.. Enumerable.Range(0, length).Select(v => (v, (v + 1) % length))];

        // Each link after the first one meets a variable of those before it, and no two are between the same two.
        (int, int)[] Connected(int variables, int count)
        {
            List<(int, int)> links = [(0, 1)];
            var there = 2;
            count = Math.Min(count, variables * (variables - 1) / 2);
            while (links.Count < count)
            {
                var one = random.Next(there);
                var other = random.Next(Math.Min(variables, there + 1));
                if (one == other || links.Contains((one, other)) || links.Contains((other, one))) { if (there == 2 && variables == 2) break; continue; }
                links.Add((one, other));
                there = Math.Max(there, other + 1);
            }

            return [.. links];
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Takes", "Long")]
    public void Random_joins_agree(int part) => Agree(Program, 10 * part);

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [Trait("Takes", "Long")]
    public void Joins_of_patterns_agree(int part) => Agree(Pattern, 100 + 10 * part);

    /// <summary>Rules that add something up for each pair of what two joined rows say: a number, something of either row, or something of both.</summary>
    static string Totals(Random random, int rules)
    {
        var (facts, body) = (new StringBuilder(), new StringBuilder());
        for (var i = 0; i < rules; i++)
        {
            var type = random.Next(2) == 0 ? "int" : "long";
            var (first, last) = (random.Next(2) == 0 ? ("int", "p.A - 2") : ("Ref<N>", "p.N"), random.Next(2) == 0 ? ("int", "1 - q.B") : ("Ref<N>", "q.N"));
            if (random.Next(3) == 0) (first, last) = (last, first);
            var amount = random.Next(8) switch { 0 => "1", 1 => "-3", 2 => "p.A + 1", 3 => "q.B - 2", 4 => "p.A * q.B", 5 => $"({type})p.A * (q.B + 1)", 6 => $"({type})(q.B - p.A) * p.A", _ => "q.N.X * 5" };
            var some = random.Next(3) switch { 0 => " where p.A != 1", 1 => " where q.B <= 3", _ => "" };
            facts.Append($"[Fact(Combine.Sum)] public readonly partial record struct F{i}({first.Item1} First, {last.Item1} Last, {type} Total);\n");
            body.Append($"    [Rule] static Facts<F{i}> Rule{i}(Table<P> tp, Table<Q> tq, Table<R> tr) => from p in tp join q in tq on p.B equals q.A{some} select new F{i}({first.Item2}, {last.Item2}, {amount});\n");
        }

        return Wrap(facts, body, rules);
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    [Trait("Takes", "Long")]
    public void Totals_of_pairs_agree(int part) => Agree(Totals, 500 + 10 * part);

    static void Agree(Func<Random, int, string> program, int first)
    {
        for (var seed = first; seed < first + (Devices.Parallel.Count() > 2 ? 3 : 10); seed++)
        {
            var source = program(new Random(seed), 6);
            var assembly = Build.Load(source);
            var pipeline = assembly.GetType("Joined")!;
            var plan = PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!);
            for (var run = 0; run < 4; run++)
            {
                var input = assembly.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [seed + run, run * 12, 2 + run * 2])!;
                var expected = Agreement.Run(pipeline, input, Device.Scalar);
                SolverTests.Check(plan, Agreement.Inputs(pipeline, plan, expected), plan.Outputs, $"seed {seed}, run {run}\n{source}");
                foreach (var device in Devices.For(run * 12)) Agreement.SameSolved(pipeline, input, expected, device, $"seed {seed}, run {run}, {device.Name}\n{source}");
            }
        }
    }

    /// <summary>
    /// Keys of one word up to four, next to each other or as far apart as numbers can be, so that rows are found by the number itself or
    /// by a hash. Several rows have the same key, some rows are left out, and some keys have no row.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(200)]
    [InlineData(9000)]
    public void Keys_of_any_length_find_their_rows(int size)
    {
        const string Source = """
            [Table] public readonly partial record struct P(int A, int B, long C, long D);
            [Table] public readonly partial record struct Q(int A, int B, long C, long D, bool IsLeftOut);
            [Fact(Combine.Sum)] public readonly partial record struct One(Ref<P> P, long Rows);
            [Fact(Combine.Sum)] public readonly partial record struct Two(Ref<P> P, long Rows);
            [Fact(Combine.Sum)] public readonly partial record struct Three(Ref<P> P, long Rows);
            [Fact(Combine.Sum)] public readonly partial record struct Four(Ref<P> P, long Rows);
            [Fact(Combine.Sum)] public readonly partial record struct Some(Ref<P> P, long Rows);
            [Fact(Combine.Any)] public readonly partial record struct Found(Ref<P> P);
            [Fact(Combine.Any)] public readonly partial record struct FoundBoth(Ref<P> P);
            [Fact(Combine.Any)] public readonly partial record struct FoundLong(Ref<P> P);
            static class Rules
            {
                [Rule] static Facts<One> ByOne(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.A equals q.A select new One(p, q.B + 1);
                [Rule] static Facts<Two> ByTwo(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on new { p.A, p.B } equals new { q.A, q.B } select new Two(p, q.D + 1);
                [Rule] static Facts<Three> ByThree(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on new { p.A, p.C } equals new { q.A, q.C } select new Three(p, q.B + 1);
                [Rule] static Facts<Four> ByFour(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on new { p.C, p.D } equals new { q.C, q.D } select new Four(p, q.B + 1);
                [Rule] static Facts<Some> BySome(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.A equals q.A where !q.IsLeftOut select new Some(p, q.B + 1);
                [Rule] static Facts<Found> Finds(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.A equals q.A where !q.IsLeftOut select new Found(p);
                [Rule] static Facts<FoundBoth> FindsBoth(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on new { p.A, p.B } equals new { q.A, q.B } select new FoundBoth(p);
                [Rule] static Facts<FoundLong> FindsLong(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on new { p.C, p.D } equals new { q.C, q.D } select new FoundLong(p);
            }
            [Stage(Reads = [typeof(P), typeof(Q)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(P), typeof(Q)], Stages = [typeof(S)], Outputs = [typeof(One), typeof(Two), typeof(Three), typeof(Four), typeof(Some), typeof(Found), typeof(FoundBoth), typeof(FoundLong)])] public static partial class Finds;
            public static class Host
            {
                public static object Fill(int size, int apart)
                {
                    var random = new Random(size);
                    var input = new Finds.Input();
                    int Number() => unchecked(random.Next(size / 2 + 1) * apart);
                    for (var i = 0; i < size; i++) input.P.Add(new(Number(), random.Next(3), Number() * 5_000_000_019L, random.Next(2)));
                    for (var i = 0; i < size; i++) input.Q.Add(new(Number(), random.Next(3), Number() * 5_000_000_019L, random.Next(2), random.Next(3) == 0));
                    return input;
                }
            }
            """;
        var assembly = Build.Load(Source);
        var pipeline = assembly.GetType("Finds")!;
        foreach (var apart in (int[])[1, 40_503, -1_640_531_527])
        {
            var input = assembly.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [size, apart])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            foreach (var device in Devices.For(size)) Agreement.SameSolved(pipeline, input, expected, device, $"{size} rows, {apart} apart, {device.Name}");
        }
    }

    /// <summary>
    /// Rows that are only added up are added as a join makes them: all to one total, to few, and to as many as there are rows, where the
    /// adding up is given up. Pairs that meet many rows fill the room for rows many times over.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    [InlineData(60_000)]
    public void Totals_over_a_join_are_those_of_its_rows(int size)
    {
        const string Source = """
            [Table] public readonly partial record struct P(int Key, int Own);
            [Table] public readonly partial record struct Q(int Key, int V, int Few);
            [Fact(Combine.Sum)] public readonly partial record struct All(int Group, long Total);
            [Fact(Combine.Sum)] public readonly partial record struct ByFew(int Group, long Total);
            [Fact(Combine.Sum)] public readonly partial record struct ByOwn(int Group, long Total);
            [Fact(Combine.Min)] public readonly partial record struct Least(int Group, int Value);
            [Fact(Combine.Max)] public readonly partial record struct Most(int Group, long Value);
            static class Rules
            {
                [Rule] static Facts<All> One(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.Key equals q.Key select new All(0, q.V);
                [Rule] static Facts<ByFew> Some(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.Key equals q.Key select new ByFew(q.Few, q.V);
                [Rule] static Facts<ByOwn> Each(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.Key equals q.Key select new ByOwn(p.Own, q.V);
                [Rule] static Facts<Least> Low(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.Key equals q.Key select new Least(q.Few, q.V);
                [Rule] static Facts<Most> High(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.Key equals q.Key select new Most(q.Few, q.V + 3_000_000_000L);
            }
            [Stage(Reads = [typeof(P), typeof(Q)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(P), typeof(Q)], Stages = [typeof(S)], Outputs = [typeof(All), typeof(ByFew), typeof(ByOwn), typeof(Least), typeof(Most)])] public static partial class Totals;
            public static class Host
            {
                public static object Fill(int size)
                {
                    var random = new Random(size);
                    var input = new Totals.Input();
                    for (var i = 0; i < size; i++) input.P.Add(new(unchecked(random.Next(size / 2 + 1) * 40_503), i));
                    for (var i = 0; i < size; i++) input.Q.Add(new(unchecked(random.Next(size / 2 + 1) * 40_503), random.Next(-1000, 1000), random.Next(5)));
                    return input;
                }
            }
            """;
        var (compiled, errors) = Build.Compile(Source);
        Assert.Empty(errors);
        foreach (var written in (string[])["Folds: 1", "Folds: 2", "Folds: 3", ".IsTable"]) Assert.Contains(compiled.SyntaxTrees, t => t.ToString().Contains(written));
        var assembly = Build.Load(Source);
        var pipeline = assembly.GetType("Totals")!;
        var input = assembly.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [size])!;
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        foreach (var device in Devices.For(size)) Agreement.SameSolved(pipeline, input, expected, device, $"{size} rows, {device.Name}");
    }

    /// <summary>
    /// Pairs of what two sides of a join say, without what they were joined by: few keys that lead to many, many that lead to few, both, and
    /// numbers that are too far apart for a bit each. Each side may be a set, leave out rows or go over others.
    /// </summary>
    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(5, 3, 4)]
    [InlineData(400, 30, 40)]
    [InlineData(1000, 700, 12)]
    [InlineData(3000, 20, 3000)]
    [InlineData(6000, 900, 700)]
    [Trait("Takes", "Long")]
    public void Pairs_that_several_keys_lead_to_are_there_once(int size, int ends, int middles)
    {
        var assembly = Build.Load("""
            [Table] public readonly partial record struct N(int X);
            [Table] public readonly partial record struct P(Ref<N> A, int B, long C, bool D);
            [Table] public readonly partial record struct Q(int B, long C, Ref<N> A, Range<N> Some);
            [Fact(Combine.Any)] public readonly partial record struct Refs(Ref<N> A, Ref<N> Z);
            [Fact(Combine.Any)] public readonly partial record struct Turned(Ref<N> Z, Ref<N> A);
            [Fact(Combine.Any)] public readonly partial record struct Ints(int A, int Z);
            [Fact(Combine.Any)] public readonly partial record struct Far(int A, int Z);
            [Fact(Combine.Any)] public readonly partial record struct Wide(Ref<N> A, Ref<N> Z);
            [Fact(Combine.Any)] public readonly partial record struct Some(Ref<N> A, Ref<N> Z);
            [Fact(Combine.Any)] public readonly partial record struct More(Ref<N> A, Ref<N> Z);
            [Fact(Combine.Any)] public readonly partial record struct Twice(Ref<N> A, Ref<N> Z);
            static class Rules
            {
                [Rule] static Facts<Refs> ByInt(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.B equals q.B select new Refs(p.A, q.A);
                [Rule] static Facts<Turned> Back(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.B equals q.B select new Turned(q.A, p.A);
                [Rule] static Facts<Ints> OfInts(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.B equals q.B select new Ints(p.A.X - 7, 3 - q.A.X);
                [Rule] static Facts<Far> Apart(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.B equals q.B select new Far(p.A.X * 1_000_003, q.A.X * 77_777_777);
                [Rule] static Facts<Wide> ByWords(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on new { p.B, p.C } equals new { q.B, q.C } select new Wide(p.A, q.A);
                [Rule] static Facts<Some> OfSome(Table<P> ps, Table<Q> qs) => from p in ps.Rows where p.D join q in qs.Rows on p.C equals q.C where q.A.X != 1 select new Some(p.A, q.A);
                [Rule] static Facts<More> OfMore(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.B equals q.B from n in q.Some.Rows select new More(p.A, n);
                [Rule] static Facts<Twice> One(Table<P> ps, Table<Q> qs) => from p in ps.Rows join q in qs.Rows on p.B equals q.B where p.D select new Twice(p.A, q.A);
                [Rule] static Facts<Twice> Two(Table<P> ps, Table<Q> qs) => from q in qs.Rows join p in ps.Rows on q.C equals p.C select new Twice(q.A, p.A);
            }
            [Stage(Reads = [typeof(N), typeof(P), typeof(Q)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(N), typeof(P), typeof(Q)], Stages = [typeof(S)], Outputs = [typeof(Refs), typeof(Turned), typeof(Ints), typeof(Far), typeof(Wide), typeof(Some), typeof(More), typeof(Twice)])] public static partial class Pairs;
            public static class Host
            {
                public static object Fill(int size, int ends, int middles)
                {
                    var random = new Random(size + ends);
                    var input = new Pairs.Input();
                    var ns = input.N.Reserve(ends);
                    for (var i = 0; i < ends; i++) input.N[ns[i]] = new(random.Next(ends));

                    // Half of the rows have one of a few keys.
                    int Middle() => random.Next(2) == 0 ? random.Next(middles) : random.Next(middles / 20 + 1);
                    for (var i = 0; i < size; i++) input.P.Add(new(ns[random.Next(ends)], Middle(), Middle() * 1_000_000_007L, random.Next(3) == 0));
                    for (var i = 0; i < size; i++) input.Q.Add(new(Middle(), Middle() * 1_000_000_007L, ns[random.Next(ends)], ns.Part(random.Next(ends), random.Next(3))));
                    return input;
                }
            }
            """);
        var pipeline = assembly.GetType("Pairs")!;
        var input = assembly.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [size, ends, middles])!;
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        foreach (var device in Devices.For(size)) Agreement.SameSolved(pipeline, input, expected, device, $"{size} rows, {device.Name}");
    }

    /// <summary>Bits for pairs help where many rows of both sides have one key. A side whose keys tell its rows apart meets each row once at most.</summary>
    [Fact]
    public void Pairs_are_found_as_bits_only_where_keys_repeat_on_both_sides()
    {
        static int Composed(Combine combine, bool hasTotal = false)
        {
            var (compiled, errors) = Build.Compile($$"""
                [Table] public readonly partial record struct N(int X);
                [Table] public readonly partial record struct P(Ref<N> A);
                [Table] public readonly partial record struct Q(Ref<P> P, Ref<N> Z);
                [Fact(Combine.{{combine}})] public readonly partial record struct Of(Ref<P> P, Ref<N> Z);
                [Fact(Combine.{{(hasTotal ? "Sum" : "Any")}})] public readonly partial record struct Pairs(Ref<N> A, Ref<N> Z{{(hasTotal ? ", long Ways" : "")}});
                static class Rules
                {
                    [Rule] static Facts<Of> Each(Table<Q> qs) => from q in qs.Rows select new Of(q.P, q.Z);
                    [Rule] static Facts<Pairs> Pair(Table<P> ps, Table<Of> ofs) => from p in ps.Rows join o in ofs.Rows on p equals o.P select new Pairs(p.A, o.Z{{(hasTotal ? ", 1" : "")}});
                }
                [Stage(Reads = [typeof(N), typeof(P), typeof(Q)], Rules = [typeof(Rules)])] public static class S;
                [Pipeline(Inputs = [typeof(N), typeof(P), typeof(Q)], Stages = [typeof(S)], Outputs = [typeof(Pairs)])] public static partial class Joined;
                """);
            Assert.Empty(errors);
            return compiled.SyntaxTrees.Sum(t => t.ToString().Split("Canopy.Parallel.Compose(").Length - 1);
        }

        // A P has one Z at most if the fact is Only, and as many as rules give it if it is Any.
        Assert.NotEqual(0, Composed(Combine.Any));
        Assert.Equal(0, Composed(Combine.Only));
        Assert.NotEqual(0, Composed(Combine.Any, hasTotal: true));
    }

    /// <summary>
    /// A set of pairs of rows of a join is in the order of the first and then the second row without being sorted, where the card puts the rows
    /// of each key in order. Keys occur once, twice, never or many more times than are put in order one by one, and some rows are left out.
    /// </summary>
    [Theory]
    [InlineData(0, 2)]
    [InlineData(100, 2)]
    [InlineData(300000, 2)]
    [InlineData(300000, 64)]
    [InlineData(300000, 500)]
    public void Pairs_of_a_join_come_in_order(int rows, int most)
    {
        const string Source = """
            [Table] public readonly partial record struct P(int Key, bool IsLeftOut);
            [Table] public readonly partial record struct Q(int Key, bool IsLeftOut);
            [Fact(Combine.Any)] public readonly partial record struct Pairs(Ref<P> P, Ref<Q> Q);
            static class Rules
            {
                [Rule] static Facts<Pairs> Each(Table<P> ps, Table<Q> qs) =>
                    from p in ps.Rows where !p.IsLeftOut join q in qs.Rows on p.Key equals q.Key where !q.IsLeftOut select new Pairs(p, q);
            }
            [Stage(Reads = [typeof(P), typeof(Q)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(P), typeof(Q)], Stages = [typeof(S)], Outputs = [typeof(Pairs)])] public static partial class Joined;
            public static class Host
            {
                public static object Fill(int rows, int most)
                {
                    var random = new System.Random(rows + most);
                    var input = new Joined.Input();
                    var keys = System.Math.Max(rows / 3, 1);

                    // The first keys of Q occur as often as asked, and every fifth key of the others never.
                    for (var key = 0; input.Q.Count < rows; key++)
                    {
                        var times = key < 4 ? most : key % 5 == 0 ? 0 : 1 + random.Next(2);
                        for (var i = 0; i < times && input.Q.Count < rows; i++) input.Q.Add(new(key * 1234567, random.Next(10) == 0));
                    }

                    // Shuffled, so that the rows of a key are far apart.
                    for (var i = 0; i < rows; i++) input.P.Add(new(random.Next(keys) * 1234567, random.Next(10) == 0));
                    return input;
                }

                public static string Read(object input, Device device)
                {
                    var result = Joined.Run((Joined.Input)input, device);
                    var text = new System.Text.StringBuilder();
                    foreach (var pair in result.Output!.Pairs) text.Append(pair.P.GetHashCode()).Append(' ').Append(pair.Q.GetHashCode()).Append(';');
                    return result.Status + " " + text;
                }
            }
            """;
        var assembly = Build.Load(Source);

        // Nothing is sorted, and the card is asked for the rows of each key in order.
        var property = assembly.GetType("Joined")!.GetProperty("Solution", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var program = ((Func<ParallelProgram>)property.GetValue(null)!)();
        var commands = program.CudaSchedule.Commands;
        Assert.Empty(commands.OfType<Sort>());
        Assert.True(Assert.Single(commands.OfType<Gather>()).InOrder);
        Assert.Empty(program.WebGpuSchedule.Commands.OfType<Sort>());
        Assert.True(Assert.Single(program.WebGpuSchedule.Commands.OfType<Gather>()).InOrder);

        var host = assembly.GetType("Host")!;
        var input = host.GetMethod("Fill")!.Invoke(null, [rows, most])!;
        var expected = (string)host.GetMethod("Read")!.Invoke(null, [input, Device.Scalar])!;
        foreach (var device in Devices.For(rows)) Assert.Equal(expected, (string)host.GetMethod("Read")!.Invoke(null, [input, device])!);
    }

    // The pairs of a join of two tables come in the order of the first row and then of the second, on a processor as they are, so a fact of
    // them is not sorted. Many rows of the second have the key of each row of the first.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(40_000)]
    public void Pairs_of_a_join_are_in_order_as_they_come(int rows)
    {
        const string Source = """
            [Table] public readonly partial record struct A(int K, int V);
            [Table] public readonly partial record struct B(int K, int V);
            [Fact(Combine.Any)] public readonly partial record struct Pair(Ref<A> A, Ref<B> B);
            static class Rules
            {
                [Rule] static Facts<Pair> Met(Table<A> left, Table<B> right) => from a in left.Rows join b in right.Rows on a.K equals b.K where a.V + b.V != 3 select new Pair(a, b);
            }
            [Stage(Reads = [typeof(A), typeof(B)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(S)], Outputs = [typeof(Pair)])] public static partial class Met;
            public static class Host
            {
                public static object Fill(int rows)
                {
                    var random = new Random(rows);
                    var input = new Met.Input();
                    for (var i = 0; i < rows; i++)
                    {
                        input.A.Add(new(random.Next(rows / 8 + 1), random.Next(4)));
                        input.B.Add(new(random.Next(rows / 8 + 1), random.Next(4)));
                    }

                    return input;
                }
            }
            """;
        var assembly = Build.Load(Source);
        var pipeline = assembly.GetType("Met")!;
        // A card without ordered buckets still sorts them.
        var program = ((Func<ParallelProgram>)pipeline.GetProperty("Program", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(null)!)();
        Assert.DoesNotContain(CommandProgramTests.Inside(program.CpuSchedule.Commands), c => c is Sort);
        var input = assembly.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows])!;
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        foreach (var device in (Device[])[Device.SingleCore, Device.Cores]) Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}");
    }

    [Fact]
    public void Joins_go_over_no_more_than_they_must()
    {
        Pipeline Solve(string rule, string fact = "[Fact(Combine.Any)] public readonly partial record struct F(int A);") => Solver.Solve(PlanText.Read<Pipeline>((string)Build.Load(Tables + $$"""
            {{fact}}
            static class Rules { [Rule] static Facts<F> Rule(Table<P> ps, Table<Q> qs, Table<R> rs) => {{rule}}; }
            [Stage(Reads = [typeof(N), typeof(P), typeof(Q), typeof(R)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(N), typeof(P), typeof(Q), typeof(R)], Stages = [typeof(S)], Outputs = [typeof(F)])] public static partial class Joined;
            """).GetType("Joined")!.GetProperty("Plan")!.GetValue(null)!));
        (int Joins, int Asked, int Rules) Of(Pipeline plan)
        {
            var steps = plan.Contents.Stages[0].Steps.OfType<RunRule>().Select(r => r.Rule).ToList();
            return (steps.Sum(r => Nodes.All(r).OfType<Join>().Count()), steps.Sum(r => Nodes.All(r).OfType<Exists>().Count()), steps.Count);
        }

        // Nothing uses the rows of the others but that they are there.
        Assert.Equal((0, 2, 1), Of(Solve("from p in ps join q in qs on p.A equals q.A join r in rs on p.B equals r.B select new F(p.A)")));

        // Every row that is gone over leads to a fact.
        Assert.Equal((2, 1, 1), Of(Solve("from p in ps join q in qs on p.A equals q.A join r in rs on q.B equals r.A select new F(p.A + q.B + r.B)")));

        // In a circle, each row takes the shorter way.
        Assert.Equal(2, Of(Solve("from p in ps join q in qs on p.B equals q.A join r in rs on new { X = q.B, Y = p.A } equals new { X = r.A, Y = r.B } select new F(p.A + q.B)")).Rules);

        // But not if what it would look up depends on both others.
        Assert.Equal(1, Of(Solve("from p in ps join q in qs on p.B equals q.A join r in rs on new { X = p.A < 2 ? p.B : q.B, Y = p.A } equals new { X = r.A, Y = r.B } select new F(p.A + q.B)")).Rules);
    }

    /// <summary>What a join gives to a total of 64 bits may itself have 32, and be below zero.</summary>
    [Theory, InlineData(3), InlineData(5_000), InlineData(300_000)]
    public void Small_numbers_that_a_join_gives_are_added_up_as_large_ones(int rows)
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct A(int Key, int Value, int Group);
            [Table] public readonly partial record struct B(int Key, int Factor);
            [Fact(Combine.Sum)] public readonly partial record struct Total(int Group, long Value);
            [Fact(Combine.Sum)] public readonly partial record struct Count(int Group, long Rows);
            [Stage(Reads = [typeof(A), typeof(B)])] public static class S
            {
                [Rule] static Facts<Total> Add(Table<A> a, Table<B> b) => from x in a.Rows join y in b.Rows on x.Key equals y.Key where x.Value != 7 select new Total(x.Group, x.Value * y.Factor);
                [Rule] static Facts<Count> Less(Table<A> a, Table<B> b) => from x in a.Rows join y in b.Rows on x.Key equals y.Key where y.Factor > 0 select new Count(x.Group, -1);
            }
            [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(S)], Outputs = [typeof(Total), typeof(Count)])] public static partial class P;
            public static class Host
            {
                public static object Fill(int rows)
                {
                    var (random, input) = (new Random(rows), new P.Input());
                    for (var i = 0; i < rows; i++) input.A.Add(new(random.Next(rows), random.Next(-1000, 1000), random.Next(20)));
                    for (var i = 0; i < rows; i++) input.B.Add(new(i, random.Next(-9, 10)));
                    return input;
                }
            }
            """);
        var (pipeline, input) = (program.GetType("P")!, program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows])!);
        var expected = Agreement.Run(pipeline, input, Device.Scalar);
        Assert.All(Devices.Parallel, device => Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}"));
    }

    const string ManyPairs = """
        [Table] public readonly partial record struct A(int Key, int Value);
        [Table] public readonly partial record struct B(int Key, int Value);
        [Fact(Combine.Any)] public readonly partial record struct Met(int One, int Other);
        [Stage(Reads = [typeof(A), typeof(B)])] public static class S
        {
            [Rule] static Facts<Met> Meet(Table<A> a, Table<B> b) => from x in a.Rows join y in b.Rows on x.Key equals y.Key where (x.Value ^ y.Value) == 12345 select new Met(x.Value, y.Value);
        }
        [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(S)], Outputs = [typeof(Met)])] public static partial class P;
        public static class Host
        {
            static readonly System.Collections.Generic.HashSet<int> ones = new(), others = new();

            public static P.Input Fill(int rows, int more)
            {
                var (random, input) = (new System.Random(rows), new P.Input());
                ones.Clear();
                others.Clear();
                for (var i = 0; i < System.Math.Max(rows, more); i++)
                {
                    var (one, other) = (random.Next(1 << 20), random.Next(1 << 20));
                    if (i < rows) input.A.Add(new(5, one));
                    if (i < more) input.B.Add(new(5, other));
                    if (i < rows) ones.Add(one);
                    if (i < more) others.Add(other);
                }

                return input;
            }

            public static int Expected()
            {
                var met = 0;
                foreach (var one in ones) if (others.Contains(one ^ 12345)) met++;
                return met;
            }

            /// <summary>Runs one after another, each with what the one before says of the next.</summary>
            public static string Chain(P.Input first, P.Input second, P.Input third, P.Input fourth, Device device)
            {
                var options = new RunOptions { Memory = 1L << 30 };
                return $"{Run(first, device, ref options)}, {Run(second, device, ref options)}, {Run(third, device, ref options)}, {Run(fourth, device, ref options)}";
            }

            public static string Run(P.Input input, Device device)
            {
                var options = new RunOptions { Memory = 1L << 30 };
                return Run(input, device, ref options);
            }

            static string Run(P.Input input, Device device, ref RunOptions options)
            {
                for (var tries = 0; ; tries++)
                {
                    var result = P.Run(input, device, options);
                    if (result.Status == RunStatus.Done)
                    {
                        options = result.Next ?? options;
                        return $"{result.Output!.Met.Count}";
                    }

                    if (tries > 9 || result.Next is null) return $"{result.Status} {result.Problem}";
                    options = result.Next;
                }
            }
        }
        """;

    /// <summary>
    /// A pair has a number of 31 bits where nobody stores it. A join with more of them says that it does not fit, and never gives something else than all of its pairs. With 2^32
    /// of them a total of 32 bits is zero again, and with few rows that each have very many that is so for the first ones already that a card adds up together.
    /// </summary>
    [Theory, InlineData(65_536, 65_536), InlineData(70_000, 70_000), InlineData(4_096, 1_100_000)]
    [Trait("Needs", "Cards")]
    public void More_pairs_than_have_numbers_do_not_fit(int rows, int others)
    {
        var program = Build.Load(ManyPairs);
        var host = program.GetType("Host")!;
        var input = host.GetMethod("Fill")!.Invoke(null, [rows, others])!;
        var expected = $"{host.GetMethod("Expected")!.Invoke(null, [])}";
        foreach (var device in Devices.Parallel.Where(d => d.Backend != Backend.Cpu))
        {
            var said = (string)host.GetMethod("Run")!.Invoke(null, [input, device])!;
            Assert.True(said == expected || said.StartsWith("NeedsMoreRoom", StringComparison.Ordinal), $"{device.Name}: {said}, expected {expected}");
        }
    }

    /// <summary>A run records as few dispatches as the pairs of the one before needed. One with far more pairs says so before it begins with them, and the next one finds them all.</summary>
    [Fact, Trait("Needs", "Cards")]
    public void A_join_with_far_more_pairs_than_before_asks_for_another_run()
    {
        var program = Build.Load(ManyPairs);
        var host = program.GetType("Host")!;
        var few = host.GetMethod("Fill")!.Invoke(null, [300, 300])!;
        var fewExpected = $"{host.GetMethod("Expected")!.Invoke(null, [])}";
        var many = host.GetMethod("Fill")!.Invoke(null, [22_000, 22_000])!;
        var manyExpected = $"{host.GetMethod("Expected")!.Invoke(null, [])}";
        foreach (var device in Devices.Parallel.Where(d => d.Backend != Backend.Cpu))
            Assert.Equal($"{device.Name}: {fewExpected}, {fewExpected}, {manyExpected}, {fewExpected}", $"{device.Name}: {host.GetMethod("Chain")!.Invoke(null, [few, few, many, few, device])}");
    }

    /// <summary>
    /// Every row meets every other, and few pairs are kept. With 30,000 rows there are 900 million pairs, for which no card here has memory. So nothing may be stored for each.
    /// </summary>
    [Theory, InlineData(300), InlineData(5_000), InlineData(30_000)]
    [Trait("Takes", "Long")]
    public void Many_pairs_of_which_few_are_kept_are_found(int rows)
    {
        var program = Build.Load(ManyPairs);
        var host = program.GetType("Host")!;
        var input = host.GetMethod("Fill")!.Invoke(null, [rows, rows])!;
        var expected = $"{host.GetMethod("Expected")!.Invoke(null, [])}";

        // On WebGPU that needs subgroups, which all cards here have. Without them what each pair makes is counted first, in a word for each.
        Assert.All(Devices.Parallel, device => Assert.Equal((device.Name, expected), (device.Name, (string)host.GetMethod("Run")!.Invoke(null, [input, device])!)));
    }
}
