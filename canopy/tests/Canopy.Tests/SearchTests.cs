using Canopy;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace CanopyTests;

/// <summary>Searches: facts that spread through joins with the links, and the same once from each of many starts.</summary>
public class SearchTests
{
    static readonly Lazy<System.Reflection.Assembly> Program = new(() => Build.Load("""
        using Canopy;
        using System.Linq;

        [Table] public readonly partial record struct N(int X, bool Start);
        [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To, int By, uint Up);
        [Fact(Combine.Min)] public readonly partial record struct Far(Ref<N> N, int V);
        [Fact(Combine.Max)] public readonly partial record struct Wide(Ref<N> N, uint V);
        [Fact(Combine.Any)] public readonly partial record struct Got(Ref<N> N);
        [Fact(Combine.Any)] public readonly partial record struct Pair(Ref<N> Of, Ref<N> At);

        // A search written as a join of what is found with the links, on either side of it.
        [Repeat(BoundedBy = "paths")]
        static class Distances
        {
            [Rule] static Facts<Far> First(Table<N> ns) => from n in ns.Rows where n.Start select new Far(n, n.X);
            [Rule] static Facts<Far> Next(Table<Far> fars, Table<L> ls) => from f in fars join l in ls on f.N equals l.From select new Far(l.To, Arithmetic.AddSaturating(f.V, l.By));
        }

        // Conditions on the value and on the link, a second fact, and a join of each with the links.
        [Repeat(BoundedBy = "paths")]
        static class Widths
        {
            [Rule] static Facts<Wide> First(Table<N> ns) => from n in ns.Rows where n.Start select new Wide(n, 4000000000u - (uint)n.X);
            [Rule] static Facts<Wide> Next(Table<L> ls, Table<Wide> wides) => from l in ls join w in wides on l.From equals w.N where l.By % 7 != 3 && w.V > 1000u select new Wide(l.To, Arithmetic.SubtractSaturating(w.V, l.Up));
            [Rule] static Facts<Got> Reached(Table<N> ns) => from n in ns.Rows from v in n.Wide where v > 3000000000u select new Got(n);
            [Rule] static Facts<Got> On(Table<Got> gots, Table<L> ls) => from g in gots join l in ls on g.N equals l.From where l.By % 5 == 1 select new Got(l.To);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Distances)])] static class FarStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Widths)])] static class WideStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(FarStage)], Outputs = [typeof(Far)])] public static partial class FarRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(WideStage)], Outputs = [typeof(Wide), typeof(Got)])] public static partial class WideRun;

        public static class Fill
        {
            public static object Of(System.Type type, int size, (int From, int To)[] links, int seed, int most, int starts)
            {
                var random = new System.Random(seed);
                var input = System.Activator.CreateInstance(type)!;
                var (nodes, table) = ((TableBuilder<N>)type.GetProperty("N")!.GetValue(input)!, (TableBuilder<L>)type.GetProperty("L")!.GetValue(input)!);
                var all = nodes.Reserve(size);
                var begins = Enumerable.Range(0, System.Math.Max(starts, 0)).Select(_ => random.Next(size)).ToHashSet();
                for (var i = 0; i < size; i++) nodes[all[i]] = new(random.Next(1000), starts < 0 ? i % 3 != 2 : begins.Contains(i));
                foreach (var (from, to) in links) table.Add(new(all[from], all[to], random.Next(most), (uint)random.Next(most)));
                return input;
            }
        }
        """));

    static void Alike(string pipeline, int size, (int, int)[] links, int most, int starts, string where)
    {
        var type = Program.Value.GetType(pipeline)!;
        var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, size, links, size + starts, most, starts])!;
        var expected = Agreement.Run(type, input, Device.SingleCore);
        if (size < 100) Agreement.Same(type, Agreement.Run(type, input, Device.Scalar), expected, where);
        foreach (var device in Devices.For(size < 100 ? size : int.MaxValue)) Agreement.SameSolved(type, input, expected, device, $"{where}, {device.Name}");
    }

    [Theory]
    [MemberData(nameof(SpreadTests.Shapes), MemberType = typeof(SpreadTests))]
    public void Searches_through_joins_are_right(string shape)
    {
        foreach (var pipeline in new[] { "FarRun", "WideRun" })
            foreach (var (size, others, most, starts) in new[] { (2, 0, 9, 1), (5, 2, 100, 1), (60, 3, 1 << 30, 2), (700, 0, 100, 1), (9000, 12, 100, 3) })
            {
                var random = new Random(size + others);
                Alike(pipeline, size, SpreadTests.Links(shape, size, random, others), most, starts, $"{pipeline}, {shape}, {size} rows");
            }
    }

    [Fact]
    public void Joins_spread_on_a_processor()
    {
        foreach (var name in new[] { "FarRun", "WideRun" })
        {
            var solved = Canopy.Compiler.Solving.Solver.Solve(PlanText.Read<Pipeline>((string)Program.Value.GetType(name)!.GetProperty("Plan")!.GetValue(null)!));
            var bodies = new Bodies();
            var divided = Divider.Divide(solved, Target.Cpu, bodies, new PlanDivision([(solved, true)], isMerged: true, hasCards: true), isMerged: true);
            bodies.Lower();
            var commands = divided().Commands;
            var all = commands.Concat(commands.SelectMany(c => c.Body ?? [])).Select(c => c.Do).ToList();
            Assert.True(all.Contains(CommandKind.Push) && !all.Contains(CommandKind.Merge), $"{name}: {string.Join(" ", all)}");
        }
    }
}
