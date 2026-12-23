using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;

namespace CanopyTests;

/// <summary>
/// Facts are kept in the order of their columns, and those that are only asked for by a row have no table. Rules that make use
/// of that find the same as those that do not.
/// </summary>
public class OrderTests
{
    const string Source = """
        [Table] public readonly partial record struct N(int X);
        [Table] public readonly partial record struct M(Ref<N> N, int Slot, int V);
        public readonly record struct Pair(int A, long B);

        [Fact(Combine.Any)] public readonly partial record struct Use(Ref<N> At, int Slot, bool IsWrite, int V);
        [Fact(Combine.Union)] public readonly partial record struct Slots(Ref<N> At, int Slot);
        [Fact(Combine.Only)] public readonly partial record struct Before(Ref<Use> Use, int Count);
        [Fact(Combine.Only)] public readonly partial record struct Next(Ref<Use> Use, Ref<Use> Other);

        // These are asked for by a row and have no other use.
        [Fact(Combine.Only)] public readonly partial record struct Half(Ref<N> N, int Value);
        [Fact(Combine.Only)] public readonly partial record struct Both(Ref<N> N, Pair Value);
        [Fact(Combine.Only)] public readonly partial record struct Behind(Ref<N> N, Ref<N> Other);
        [Fact(Combine.Any)] public readonly partial record struct IsOdd(Ref<N> N);
        [Fact(Combine.Max)] public readonly partial record struct Highest(Ref<N> N, int V);
        [Fact(Combine.Sum)] public readonly partial record struct Together(Ref<N> N, int V);

        [Fact(Combine.Sum)] public readonly partial record struct Exact(int V, int Count);
        [Fact(Combine.Sum)] public readonly partial record struct Some(Ref<N> N, int Count);
        [Fact(Combine.Any)] public readonly partial record struct Lone(Ref<N> At, int Slot);
        [Fact(Combine.Sum)] public readonly partial record struct ByNumber(int Kind, int V, int Count);
        [Fact(Combine.Any)] public readonly partial record struct Asked(Ref<N> N, int Half, long Both, int Behind, bool IsOdd, int Highest, int Together);

        [Stage(Reads = [typeof(N), typeof(M)])]
        public static class Rules
        {
            [Rule] static Facts<Use> Uses(Table<M> ms) => from m in ms.Rows select new Use(m.N, m.Slot, (m.V & 1) != 0, m.V >> 1);
            [Rule] static Facts<Slots> SlotsOf(Table<M> ms) => from m in ms.Rows where m.V < 5 select new Slots(m.N, m.Slot);

            [Rule] static Facts<Before> InOrder(Table<Use> uses) =>
                from one in (from use in uses.Rows orderby use.At, use.Slot, use.IsWrite, use.V select use).RunningTotal(use => use.IsWrite ? 1 : 0)
                select new Before(one.Row, (int)one.Before);

            // Numbers that are close to each other, and two such together.
            [Rule] static Facts<Next> ByCount(Table<Use> uses) =>
                from use in uses.Rows
                where !use.IsWrite
                join other in from use in uses.Rows where use.IsWrite select use on use.Before ?? 0 equals other.Before ?? 0
                select new Next(use, other);

            // By all columns in another order, by the first, and by the first two.
            [Rule] static Facts<Exact> ByAll(Table<M> ms, Table<Use> uses) =>
                from m in ms.Rows
                join use in uses.Rows on new { V = m.V >> 1, IsWrite = false, m.Slot, At = m.N } equals new { use.V, use.IsWrite, use.Slot, use.At }
                select new Exact(use.V, 1);

            [Rule] static Facts<Some> ByFirst(Table<M> ms, Table<Use> uses) =>
                from m in ms.Rows where m.V == 3 join use in uses.Rows on m.N equals use.At where use.V > 1 select new Some(m.N, use.V);

            [Rule] static Facts<Some> ByTwo(Table<M> ms, Table<Use> uses) =>
                from m in ms.Rows where m.V < 2 join use in uses.Rows on new { m.Slot, At = m.N } equals new { use.Slot, use.At } select new Some(m.N, use.V + 1);

            [Rule] static Facts<Lone> WithoutUse(Table<M> ms, Table<Slots> slots, Table<Use> uses) =>
                from m in ms.Rows
                join slot in slots on new { At = m.N, m.Slot } equals new { slot.At, slot.Slot }
                join use in uses.Rows on new { At = m.N, Slot = m.Slot + 1, IsWrite = true, V = 1 } equals new { use.At, use.Slot, use.IsWrite, use.V }
                select new Lone(m.N, m.Slot);

            [Rule] static Facts<ByNumber> Close(Table<M> ms, Table<N> ns) => from m in ms.Rows join n in ns.Rows on m.V equals n.X select new ByNumber(0, m.V, 1);
            [Rule] static Facts<ByNumber> Far(Table<M> ms, Table<N> ns) => from m in ms.Rows join n in ns.Rows on m.V * 100003 equals n.X * 100003 select new ByNumber(1, m.V, 1);
            [Rule] static Facts<ByNumber> Two(Table<M> ms, Table<N> ns) =>
                from m in ms.Rows join n in ns.Rows on new { A = m.V, B = m.Slot } equals new { A = n.X, B = n.X & 3 } select new ByNumber(2, m.V, m.Slot);

            [Rule] static Facts<Half> Halves(Table<N> ns) => from n in ns.Rows where n.X > 2 select new Half(n, n.X / 2);
            [Rule] static Facts<Half> HalvesAgain(Table<M> ms) => from m in ms.Rows where m.N.X > 4 select new Half(m.N, m.N.X / 2);
            [Rule] static Facts<Both> Boths(Table<M> ms) => from m in ms.Rows select new Both(m.N, new Pair(m.N.X, -1L - m.N.X));
            [Rule] static Facts<Behind> Behinds(Table<M> ms, Table<N> ns) => from m in ms.Rows join n in ns.Rows on m.N.X equals n.X where n.X != 1 select new Behind(m.N, n);
            [Rule] static Facts<IsOdd> Odds(Table<M> ms) => from m in ms.Rows where (m.V & 1) != 0 select new IsOdd(m.N);
            [Rule] static Facts<Highest> Highests(Table<M> ms) => from m in ms.Rows select new Highest(m.N, m.V - 3);
            [Rule] static Facts<Together> Sums(Table<M> ms) => from m in ms.Rows select new Together(m.N, m.V - 3);
            [Rule] static Facts<Asked> Asks(Table<N> ns) =>
                from n in ns.Rows
                select new Asked(n, n.Half ?? -7, n.Both is { } both ? both.A + 3 * both.B : 5, n.Behind is { } other ? other.X : -1, n.IsOdd, n.Highest ?? -9, n.Together);
        }

        [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(Rules)], Outputs = [typeof(Use), typeof(Before), typeof(Next), typeof(Exact), typeof(Some), typeof(Lone), typeof(ByNumber), typeof(Asked)])]
        public static partial class P;

        public static class Fill
        {
            // Most rows are about the first ones, so some have many and some none.
            public static P.Input Of(int seed, int rows)
            {
                var (random, input) = (new System.Random(seed), new P.Input());
                var ns = input.N.Reserve(rows / 3 + 2);
                for (var i = 0; i < ns.Count; i++) input.N[ns[i]] = new(i);
                for (var i = 0; i < rows; i++) input.M.Add(new(ns[random.Next(random.Next(ns.Count) + 1)], random.Next(-2, 4), random.Next(12)));
                return input;
            }
        }
        """;

    static object Input(System.Reflection.Assembly assembly, params object[] of) => assembly.GetType("Fill")!.GetMethod("Of")!.Invoke(null, of)!;

    [Fact]
    public void Facts_in_their_order_are_found_by_every_device()
    {
        var assembly = Build.Load(Source);
        var pipeline = assembly.GetType("P")!;
        foreach (var rows in (int[])[0, 1, 7, 60, 200, 30_000])
        {
            var input = Input(assembly, rows, rows);
            var expected = Agreement.Run(pipeline, input, rows <= 200 ? Device.Scalar : Devices.Parallel.First());
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{rows} rows, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}");
            }
        }
    }

    [Fact]
    public void Facts_in_their_order_are_not_sorted_again()
    {
        var plan = PlanText.Read<Pipeline>((string)Build.Load(Source).GetType("P")!.GetProperty("Plan")!.GetValue(null)!);
        Assert.NotEmpty(Nodes.All(plan).OfType<RunningTotal>());
        Assert.Empty(Nodes.All(Solver.Solve(plan)).OfType<RunningTotal>());
    }

    [Theory]
    [InlineData("int Value", "m.V")]
    [InlineData("Ref<M> Value", "m")]
    [InlineData("Pair Value", "new Pair(1, m.V)")]
    public void Two_values_where_there_must_be_one_are_found(string column, string value)
    {
        var assembly = Build.Load($$"""
            [Table] public readonly partial record struct N(int X);
            [Table] public readonly partial record struct M(Ref<N> N, int V);
            public readonly record struct Pair(int A, long B);
            [Fact(Combine.Only)] public readonly partial record struct Single(Ref<N> N, {{column}});
            [Fact(Combine.Any)] public readonly partial record struct Has(Ref<N> N, bool Any);
            [Stage(Reads = [typeof(N), typeof(M)])]
            public static class Rules
            {
                [Rule] static Facts<Single> Values(Table<M> ms) => from m in ms.Rows select new Single(m.N, {{value}});
                [Rule] static Facts<Has> Asks(Table<N> ns) => from n in ns.Rows select new Has(n, n.Single is not null);
            }
            [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(Rules)], Outputs = [typeof(Has)])] public static partial class P;
            public static class Fill
            {
                public static P.Input Of(int rows, int twice)
                {
                    var input = new P.Input();
                    var ns = input.N.Reserve(rows);
                    for (var i = 0; i < rows; i++) input.N[ns[i]] = new(i);
                    for (var i = 0; i < rows; i++) input.M.Add(new(ns[i], 5));
                    if (twice >= 0) input.M.Add(new(ns[twice], 6));
                    return input;
                }
            }
            """);
        var pipeline = assembly.GetType("P")!;
        foreach (var rows in (int[])[1, 50, 40_000])
            foreach (var device in Devices.Parallel)
            {
                Agreement.Run(pipeline, Input(assembly, rows, -1), device);
                var result = pipeline.GetMethod("Run")!.Invoke(null, [Input(assembly, rows, rows / 2), device, null])!;
                Assert.Equal(RunStatus.Defect, result.GetType().GetProperty("Status")!.GetValue(result));
                Assert.Contains("Single", (string)result.GetType().GetProperty("Problem")!.GetValue(result)!);
            }
    }
}
