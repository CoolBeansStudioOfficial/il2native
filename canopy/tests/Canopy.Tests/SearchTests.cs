using Canopy;
using Canopy.Cpu;
using Canopy.Reference;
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

        [Fact(Combine.Min)] public readonly partial record struct Dist(Ref<N> Source, Ref<N> At, int V);
        [Fact(Combine.Max)] public readonly partial record struct Room(Ref<N> Source, Ref<N> At, uint V);

        // The same from each start: the source is only handed on, so each source has a search of its own.
        [Repeat(BoundedBy = "paths")]
        static class Several
        {
            [Rule] static Facts<Dist> First(Table<N> ns) => from n in ns.Rows where n.Start select new Dist(n, n, n.X);
            [Rule] static Facts<Dist> Next(Table<Dist> dists, Table<L> ls) => from d in dists join l in ls on d.At equals l.From select new Dist(d.Source, l.To, Arithmetic.AddSaturating(d.V, l.By));
        }

        // The larger of two values, two ways to go on of which one has conditions, two starts of one source, and starts that a rule before has made.
        static class Seeds
        {
            [Rule] static Facts<Room> Made(Table<L> ls) => from l in ls where l.From.Start select new Room(l.From, l.To, 4000000000u - l.Up);
        }

        [Repeat(BoundedBy = "paths")]
        static class Rooms
        {
            [Rule] static Facts<Room> First(Table<N> ns) => from n in ns.Rows where n.Start select new Room(n, n, 4000000000u - (uint)n.X);
            [Rule] static Facts<Room> Next(Table<Room> rooms, Table<L> ls) => from r in rooms join l in ls on r.At equals l.From where l.By % 7 != 3 && r.V > 1000u select new Room(r.Source, l.To, Arithmetic.SubtractSaturating(r.V, l.Up));
            [Rule] static Facts<Room> Less(Table<L> ls, Table<Room> rooms) => from l in ls join r in rooms on l.From equals r.At where l.By % 7 == 3 select new Room(r.Source, l.To, Math.Min(r.V, l.Up));
        }

        // What is not of that shape: the source is asked about, another source is made, and a search begins where another one has come.
        [Repeat(BoundedBy = "paths")]
        static class Asked
        {
            [Rule] static Facts<Dist> First(Table<N> ns) => from n in ns.Rows where n.Start select new Dist(n, n, n.X);
            [Rule] static Facts<Dist> Next(Table<Dist> dists, Table<L> ls) => from d in dists join l in ls on d.At equals l.From where d.Source != l.To select new Dist(d.Source, l.To, Arithmetic.AddSaturating(d.V, l.By));
        }

        [Repeat(BoundedBy = "paths")]
        static class Other
        {
            [Rule] static Facts<Dist> First(Table<N> ns) => from n in ns.Rows where n.Start select new Dist(n, n, n.X);
            [Rule] static Facts<Dist> Next(Table<Dist> dists, Table<L> ls) => from d in dists join l in ls on d.At equals l.From select new Dist(d.Source, l.To, Arithmetic.AddSaturating(d.V, l.By));
            [Rule] static Facts<Dist> Turned(Table<Dist> dists, Table<L> ls) => from d in dists join l in ls on d.At equals l.From where l.By % 11 == 1 select new Dist(l.From, l.To, l.By);
        }

        [Repeat(BoundedBy = "paths")]
        static class Again
        {
            [Rule] static Facts<Dist> First(Table<N> ns) => from n in ns.Rows where n.Start select new Dist(n, n, n.X);
            [Rule] static Facts<Dist> Next(Table<Dist> dists, Table<L> ls) => from d in dists join l in ls on d.At equals l.From select new Dist(d.Source, l.To, Arithmetic.AddSaturating(d.V, l.By));
            [Rule] static Facts<Dist> Begins(Table<Dist> dists, Table<L> ls) => from d in dists join l in ls on d.At equals l.From where l.By % 13 == 2 select new Dist(l.To, l.To, 0);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Several)])] static class SeveralStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Seeds), typeof(Rooms)])] static class RoomStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Asked)])] static class AskedStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Other)])] static class OtherStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Again)])] static class AgainStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(SeveralStage)], Outputs = [typeof(Dist)])] public static partial class SeveralRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(RoomStage)], Outputs = [typeof(Room)])] public static partial class RoomRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(AskedStage)], Outputs = [typeof(Dist)])] public static partial class AskedRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(OtherStage)], Outputs = [typeof(Dist)])] public static partial class OtherRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(AgainStage)], Outputs = [typeof(Dist)])] public static partial class AgainRun;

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
        // Cards keep the table with rounds, of which one along many pairs takes a slow card longer than it may. So many pairs are for processors.
        foreach (var device in Devices.For(size < 100 ? size : int.MaxValue))
            if ((long)size * Math.Max(starts, 1) < 50_000 || device is CpuDevice or ReferenceDevice)
                Agreement.SameSolved(type, input, expected, device, $"{where}, {device.Name}");
    }

    [Theory]
    [MemberData(nameof(SpreadTests.Shapes), MemberType = typeof(SpreadTests))]
    [Trait("Takes", "Long")]
    public void Searches_through_joins_are_right(string shape)
    {
        foreach (var pipeline in new[] { "FarRun", "WideRun" })
            foreach (var (size, others, most, starts) in new[] { (2, 0, 9, 1), (5, 2, 100, 1), (60, 3, 1 << 30, 2), (700, 0, 100, 1), (9000, 12, 100, 3) })
            {
                var random = new Random(size + others);
                Alike(pipeline, size, SpreadTests.Links(shape, size, random, others), most, starts, $"{pipeline}, {shape}, {size} rows");
            }
    }

    // Few starts, on which all cores go together, and more than there are cores, of which each core takes one after another.
    [Theory]
    [MemberData(nameof(SpreadTests.Shapes), MemberType = typeof(SpreadTests))]
    [Trait("Takes", "Long")]
    public void Searches_from_many_starts_are_right(string shape)
    {
        foreach (var pipeline in new[] { "SeveralRun", "RoomRun" })
            foreach (var (size, others, most, starts) in new[] { (2, 0, 9, 2), (5, 2, 100, 3), (60, 3, 1 << 30, 20), (700, 0, 100, 1), (700, 4, 100, 60), (9000, 12, 100, 2), (9000, 12, 100, 40) })
            {
                var random = new Random(size + others);
                Alike(pipeline, size, SpreadTests.Links(shape, size, random, others), most, starts, $"{pipeline}, {shape}, {size} rows, {starts} starts");
            }
    }

    /// <summary>
    /// On NVIDIA a search from many starts has no rounds. When a kernel must end soon, what its threads have left is listed again and goes on in the next one. That must not
    /// look as if all were done, which takes a block that looks at the right moment, so it is tried many times. With 700 rows and 20,000 a search lost rows in 9 of 100 runs on an
    /// RTX 5070 (2026-12-29).
    /// </summary>
    [Theory]
    [InlineData("SeveralRun")]
    [InlineData("RoomRun")]
    [Trait("Takes", "Long")]
    public void Searches_go_on_when_kernels_must_end_soon(string pipeline)
    {
        var type = Program.Value.GetType(pipeline)!;
        foreach (var (size, others, most, starts) in new[] { (700, 4, 100, 20), (700, 4, 100, 60), (60, 3, 1 << 30, 20) })
        {
            var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, size, SpreadTests.Links("ring,", size, new Random(size + others), others), size + starts, most, starts])!;
            var expected = Agreement.Run(type, input, Device.SingleCore);
            foreach (var card in Devices.Parallel.OfType<Canopy.Cuda.CudaDevice>())
            {
                var usual = card.LongestKernel;
                try
                {
                    foreach (var longest in (ulong[])[60_000, 40_000, 30_000, 20_000])
                    {
                        card.LongestKernel = longest;
                        for (var i = 0; i < 100; i++) Agreement.SameSolved(type, input, expected, card, $"{pipeline}, {size} rows, {starts} starts, {card.Name}, {longest} ns, run {i}");
                    }
                }
                finally
                {
                    card.LongestKernel = usual;
                }
            }
        }
    }

    [Theory]
    [InlineData("AskedRun")]
    [InlineData("OtherRun")]
    [InlineData("AgainRun")]
    public void What_is_no_parameter_is_right_too(string pipeline)
    {
        foreach (var shape in new[] { "random,", "comb, any order", "rings, both ways" })
            foreach (var (size, others, most, starts) in new[] { (5, 2, 100, 3), (60, 3, 100, 20), (700, 4, 100, 9) })
            {
                var random = new Random(size + others);
                Alike(pipeline, size, SpreadTests.Links(shape, size, random, others), most, starts, $"{pipeline}, {shape}, {size} rows");
            }
    }

    static List<CommandKind> Commands(string name, bool isSolved)
    {
        var read = PlanText.Read<Pipeline>((string)Program.Value.GetType(name)!.GetProperty("Plan")!.GetValue(null)!);
        var solved = isSolved ? Canopy.Compiler.Solving.Solver.Solve(read) : read;
        var bodies = new Bodies();
        var divided = Divider.Divide(solved, Target.Cpu, bodies, new PlanDivision([(solved, isSolved)], isMerged: true, hasCards: true), isMerged: true);
        bodies.Lower();
        var commands = divided().Commands;
        return commands.Concat(commands.SelectMany(c => c.Body ?? [])).Select(c => c.Do).ToList();
    }

    [Fact]
    public void A_key_that_is_only_handed_on_is_a_parameter()
    {
        foreach (var name in new[] { "SeveralRun", "RoomRun" })
            Assert.True(Commands(name, true) is var all && all.Contains(CommandKind.Push) && !all.Contains(CommandKind.Merge), $"{name}: {string.Join(" ", all)}");
        foreach (var name in new[] { "AskedRun", "OtherRun", "AgainRun" })
            Assert.True(Commands(name, true) is var all && all.Contains(CommandKind.Merge) && !all.Contains(CommandKind.Push), $"{name}: {string.Join(" ", all)}");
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
