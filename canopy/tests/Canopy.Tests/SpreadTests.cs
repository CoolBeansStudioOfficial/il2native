using System.Reflection;
using Canopy;
using Canopy.Compiler.Division;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Rules;

namespace CanopyTests;

/// <summary>Values that spread along links, over shapes in which devices take other ways than going from row to row.</summary>
public class SpreadTests
{
    static readonly Lazy<System.Reflection.Assembly> Program = new(() => Build.Load("""
        using Canopy;
        using System.Linq;

        [Table] public readonly partial record struct N(int X, bool Start);
        [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To, int By, uint Up);
        [Fact(Combine.Min)] public readonly partial record struct Far(Ref<N> N, int V);
        [Fact(Combine.Max)] public readonly partial record struct Wide(Ref<N> N, uint V);
        [Fact(Combine.Min)] public readonly partial record struct Low(Ref<N> N, int V);
        [Fact(Combine.Max)] public readonly partial record struct High(Ref<N> N, int V);
        [Fact(Combine.Any)] public readonly partial record struct Is(Ref<N> N);
        [Fact(Combine.Min)] public readonly partial record struct After(Ref<N> N, uint V);

        [Repeat(BoundedBy = "paths")]
        static class Distances
        {
            [Rule] static Facts<Far> First(Table<N> ns) => from n in ns.Rows where n.Start select new Far(n, n.X);
            [Rule] static Facts<Far> Next(Table<L> ls) => from l in ls from v in l.From.Far select new Far(l.To, Arithmetic.AddSaturating(v, l.By));
        }

        // Everything that a value may meet on its way, and a fact of the other kind that has nothing to do with it.
        [Repeat(BoundedBy = "paths")]
        static class Widths
        {
            [Rule] static Facts<Wide> First(Table<N> ns) => from n in ns.Rows where n.Start select new Wide(n, 4000000000u - (uint)n.X);
            [Rule] static Facts<Wide> Next(Table<L> ls) => from l in ls where l.By % 7 != 3 from v in l.From.Wide let less = Arithmetic.SubtractSaturating(v, l.Up) select new Wide(l.To, Math.Min(less, 4000000000u - l.Up / 3u));
            [Rule] static Facts<Wide> Least(Table<L> ls) => from l in ls where l.By % 7 == 3 from v in l.From.Wide select new Wide(l.To, Math.Max(Arithmetic.SubtractSaturating(v, 5u), l.Up));
            [Rule] static Facts<Low> Own(Table<N> ns) => from n in ns.Rows select new Low(n, n.X);
            [Rule] static Facts<Low> Pass(Table<L> ls) => from l in ls from v in l.From.Low select new Low(l.To, v);
        }

        // Values that end where only something is so, and begin again from there.
        [Repeat(BoundedBy = "paths")]
        static class Turns
        {
            [Rule] static Facts<High> First(Table<N> ns) => from n in ns.Rows where n.Start select new High(n, n.X);
            [Rule] static Facts<High> Next(Table<L> ls) => from l in ls where l.By % 16 != 5 from v in l.From.High select new High(l.To, Arithmetic.AddSaturating(Math.Min(v, l.By), -1));
            [Rule] static Facts<Is> There(Table<L> ls) => from l in ls where l.By % 16 == 5 from v in l.From.High select new Is(l.To);
            [Rule] static Facts<Is> On(Table<L> ls) => from l in ls where l.From.Is select new Is(l.To);
            [Rule] static Facts<After> Again(Table<L> ls) => from l in ls where l.From.Is && l.By % 5 == 1 select new After(l.To, l.Up);
            [Rule] static Facts<After> Further(Table<L> ls) => from l in ls from v in l.From.After where l.To.Is select new After(l.To, Arithmetic.AddSaturating(v, l.Up));
        }

        [Fact(Combine.Any)] public readonly partial record struct Got(Ref<N> N);
        [Fact(Combine.Any)] public readonly partial record struct Seen(Ref<L> L);
        [Fact(Combine.Any)] public readonly partial record struct Linked(Ref<N> N);

        [Repeat(BoundedBy = "paths")]
        static class Reaches
        {
            [Rule] static Facts<Got> First(Table<N> ns) => from n in ns.Rows where n.Start select new Got(n);
            [Rule] static Facts<Seen> Next(Table<L> ls) => from l in ls.Rows where l.From.Got && l.By % 23 != 7 select new Seen(l);
            [Rule] static Facts<Got> Last(Table<L> ls) => from l in ls.Rows where l.Seen select new Got(l.To);
        }

        [Repeat(BoundedBy = "paths")]
        static class Links
        {
            [Rule] static Facts<Linked> First(Table<N> ns) => from n in ns.Rows where n.Start select new Linked(n);
            [Rule] static Facts<Linked> There(Table<L> ls) => from l in ls where l.From.Linked && l.By % 23 != 7 select new Linked(l.To);
            [Rule] static Facts<Linked> Back(Table<L> ls) => from l in ls where l.By % 23 != 7 && l.To.Linked select new Linked(l.From);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Reaches), typeof(Links)])] static class ReachStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(ReachStage)], Outputs = [typeof(Got), typeof(Linked)])] public static partial class ReachRun;
        [Repeat(BoundedBy = "paths")]
        static class Gets
        {
            [Rule] static Facts<Got> First(Table<N> ns) => from n in ns.Rows where n.Start select new Got(n);
            [Rule] static Facts<Got> Next(Table<L> ls) => from l in ls where l.From.Got && l.By % 23 != 7 select new Got(l.To);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Gets)])] static class GetStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(GetStage)], Outputs = [typeof(Got)])] public static partial class GetRun;

        // The same without anything else that is asked.
        [Fact(Combine.Any)] public readonly partial record struct Held(Ref<N> N);
        [Repeat(BoundedBy = "paths")]
        static class Holds
        {
            [Rule] static Facts<Held> First(Table<N> ns) => from n in ns.Rows where n.Start select new Held(n);
            [Rule] static Facts<Held> Next(Table<L> ls) => from l in ls.Rows where l.From.Held select new Held(l.To);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Holds)])] static class HoldStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(HoldStage)], Outputs = [typeof(Held)])] public static partial class HoldRun;

        // Links that a value goes along both ways, if they count, and what only looks like it.
        [Fact(Combine.Min)] public readonly partial record struct First(Ref<N> N, int V);
        [Fact(Combine.Max)] public readonly partial record struct Last(Ref<N> N, uint V);
        [Repeat(BoundedBy = "paths")]
        static class Firsts
        {
            [Rule] static Facts<First> Own(Table<N> ns) => from n in ns.Rows where n.X % 3 != 0 select new First(n, n.X);
            [Rule] static Facts<First> There(Table<L> ls) => from l in ls where l.By % 9 != 4 from v in l.From.First select new First(l.To, v);
            [Rule] static Facts<First> Back(Table<L> ls) => from l in ls from v in l.To.First where l.By % 9 != 4 select new First(l.From, v);
        }

        [Repeat(BoundedBy = "paths")]
        static class Lasts
        {
            [Rule] static Facts<Last> Own(Table<N> ns) => from n in ns.Rows where n.Start select new Last(n, (uint)n.X);
            [Rule] static Facts<Last> Other(Table<L> ls) => from l in ls where l.By == 1 select new Last(l.To, l.Up);
            [Rule] static Facts<Last> There(Table<L> ls) => from l in ls where l.By % 9 != 4 from v in l.From.Last select new Last(l.To, v);
            [Rule] static Facts<Last> Back(Table<L> ls) => from l in ls where l.By % 9 != 5 from v in l.To.Last select new Last(l.From, v);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Firsts), typeof(Lasts)])] static class GroupStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(GroupStage)], Outputs = [typeof(First), typeof(Last)])] public static partial class GroupRun;

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Distances)])] static class FarStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Widths)])] static class WideStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Turns)])] static class TurnStage;

        // Two of them in one stage.
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Distances), typeof(Widths)])] static class BothStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(BothStage)], Outputs = [typeof(Far), typeof(Wide), typeof(Low)])] public static partial class BothRun;

        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(FarStage)], Outputs = [typeof(Far)])] public static partial class FarRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(WideStage)], Outputs = [typeof(Wide), typeof(Low)])] public static partial class WideRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(TurnStage)], Outputs = [typeof(High), typeof(Is), typeof(After)])] public static partial class TurnRun;

        public static class Fill
        {
            public static object Of(System.Type type, int size, (int From, int To)[] links, int seed, int most, int starts)
            {
                var random = new System.Random(seed);
                var input = System.Activator.CreateInstance(type)!;
                var (nodes, table) = ((TableBuilder<N>)type.GetProperty("N")!.GetValue(input)!, (TableBuilder<L>)type.GetProperty("L")!.GetValue(input)!);
                var all = nodes.Reserve(size);
                var begins = Enumerable.Range(0, System.Math.Max(starts, 0)).Select(_ => random.Next(size)).ToHashSet();
                for (var i = 0; i < size; i++) nodes[all[i]] = new(random.Next(1000), starts < 0 ? i == 0 : begins.Contains(i));
                foreach (var (from, to) in links) table.Add(new(all[from], all[to], random.Next(most), (uint)random.Next(most)));
                return input;
            }
        }
        """));

    /// <summary>Links in a shape, and some that lead anywhere, twice or back to where they begin.</summary>
    internal static (int, int)[] Links(string shape, int size, Random random, int others)
    {
        var order = Enumerable.Range(0, size).ToArray();
        random.Shuffle(order);
        IEnumerable<(int A, int B)> links = shape[..shape.IndexOf(',')] switch
        {
            "line" => Enumerable.Range(0, size - 1).Select(i => (i, i + 1)),
            "ring" => Enumerable.Range(0, size).Select(i => (i, (i + 1) % size)),
            "rings" => Enumerable.Range(0, size).Select(i => (i, i % 40 == 39 ? i - 39 : Math.Min(i + 1, size - 1))),
            "comb" => Enumerable.Range(0, size / 4).SelectMany(i => new[] { (4 * i, 4 * i + 1), (4 * i + 1, 4 * i + 2), (4 * i + 2, 4 * i + 3), (4 * i, 4 * i + 4) }).Where(l => l.Item2 < size),
            "ladder" => Enumerable.Range(0, size / 2).SelectMany(i => new[] { (2 * i, 2 * i + 1), (2 * i, 2 * i + 2), (2 * i + 1, 2 * i + 3) }).Where(l => l.Item2 < size),
            "tree" => Enumerable.Range(1, size - 1).Select(i => (Math.Max(0, i - 1 - random.Next(30)), i)),
            _ => Enumerable.Range(0, size * 2).Select(_ => (random.Next(size), random.Next(size))),
        };
        if (shape.Contains("both ways")) links = links.SelectMany(l => new[] { l, (l.B, l.A) });
        if (shape.Contains("any order")) links = links.Select(l => (order[l.A], order[l.B]));
        var list = links.ToList();
        for (var i = 0; i < others; i++)
        {
            var (a, b) = (random.Next(size), random.Next(size));
            list.AddRange(random.Next(3) switch { 0 => [(a, a)], 1 => [list[random.Next(list.Count)]], _ => [(a, b)] });
        }

        return [.. list];
    }

    public static TheoryData<string> Shapes => [.. from shape in new[] { "line", "ring", "rings", "comb", "ladder", "tree", "random" } from ways in new[] { ",", ", any order", ", both ways", ", both ways, any order" } select shape + ways];

    /// <summary>
    /// What a rule reads of a link is laid out in the order of the lists, but not the row that it waits for, which is the number of the list:
    /// of the three columns that a link's distance reads, two are laid out. The CPU lays them out one after another.
    /// </summary>
    [Fact]
    public void The_column_that_lists_are_by_is_not_laid_out()
    {
        var program = ((Func<Canopy.Parallel.ParallelProgram>)Program.Value.GetType("FarRun")!.GetProperty("Program", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!.GetValue(null)!)();
        foreach (var schedule in (Canopy.Parallel.Schedule[])[program.CpuSchedule, program.WebGpuSchedule, program.CudaSchedule])
        {
            List<Canopy.Parallel.Command> all = [.. Flat(schedule.Commands)];
            var lists = all.OfType<Canopy.Parallel.Gather>().Select(g => g.Members).ToHashSet();
            var laid = all.OfType<Canopy.Parallel.Apply>().Where(a => a.Reads.Any(lists.Contains)).ToList();
            Assert.Equal(2, laid.Sum(a => a.Writes.Length));
            Assert.Equal(schedule == program.CpuSchedule ? 2 : 1, laid.Count);
        }

        static IEnumerable<Canopy.Parallel.Command> Flat(IEnumerable<Canopy.Parallel.Command> commands) => commands.SelectMany(c => c is Canopy.Parallel.Loop loop ? Flat(loop.Body) : [c]);
    }

    /// <summary>Only a value that goes back along every link that it comes along is the same for all rows that are linked.</summary>
    [Fact]
    public void Values_that_go_both_ways_are_found_by_groups()
    {
        var solved = Canopy.Compiler.Solving.Solver.Solve(PlanText.Read<Pipeline>((string)Program.Value.GetType("GroupRun")!.GetProperty("Plan")!.GetValue(null)!));
        foreach (var target in Enum.GetValues<Target>())
        {
            var bodies = new Bodies();
            var divided = Divider.Divide(solved, target, bodies, new PlanDivision([(solved, true)], isMerged: true, hasCards: true), isMerged: true);
            bodies.Lower();
            var commands = divided().Commands;
            List<CommandKind> all = [.. commands.Concat(commands.SelectMany(c => c.Body ?? [])).Select(c => c.Do)];
            Assert.True(commands.Count(c => c.Do == CommandKind.Collapse && c.Arguments[^1] is true) == 1 && all.Count(c => c == CommandKind.Push) == 1, $"{target}\n{string.Join("\n", all)}");
        }
    }

    /// <summary>
    /// Many cores that go on together, more of them than there are, on a small road: a row that waits has its bit, or whoever takes it drops it, and what it
    /// would give further on is too large. It shows only in some runs, so there are many, and each is compared row by row.
    /// </summary>
    [Fact]
    public void Distances_on_more_threads_than_cores_are_those_of_one()
    {
        const int Side = 316, Size = Side * Side;
        var random = new Random(3);
        var order = Enumerable.Range(0, Size).ToArray();
        random.Shuffle(order.AsSpan(1));
        var links = Enumerable.Range(0, Size)
            .SelectMany(i => new[] { i % Side < Side - 1 ? (i, i + 1) : (-1, -1), i < Size - Side ? (i, i + Side) : (-1, -1) })
            .Where(l => l.Item1 >= 0).SelectMany(l => new[] { (order[l.Item1], order[l.Item2]), (order[l.Item2], order[l.Item1]) }).ToArray();
        var type = Program.Value.GetType("FarRun")!;
        var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, Size, links, 3, 100, -1])!;
        var expected = Rows(Agreement.Run(type, input, Device.SingleCore));
        var device = Device.OnCores(2 * Environment.ProcessorCount);
        for (var run = 0; run < 200; run++) Assert.True(expected.SequenceEqual(Rows(Agreement.Run(type, input, device))), $"run {run}");

        static string[] Rows(object result) => [.. ((System.Collections.IEnumerable)result.GetType().GetProperty("Output")!.GetValue(result)!.GetType().GetProperty("Far")!.GetValue(result.GetType().GetProperty("Output")!.GetValue(result))!).Cast<object>().Select(f => f.ToString()!)];
    }

    /// <summary>A round goes one link further, so along a long way only shortcuts keep the rounds few. A run that needs more rounds begins again.</summary>
    [Fact]
    public void Distances_along_a_comb_take_few_tries()
    {
        const int Size = 200_000;
        var type = Program.Value.GetType("FarRun")!;
        var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, Size, Links("comb, both ways", Size, new Random(3), 0), 3, 100, 1])!;
        var expected = Agreement.Run(type, input, Device.SingleCore);
        foreach (var device in Devices.Parallel)
        {
            object result;
            var (options, tries) = (new RunOptions(), 0);
            do
            {
                result = type.GetMethod("Run")!.Invoke(null, [input, device, options])!;
                options = (RunOptions?)Get(result, "Next");
            }
            while (RunStatus.NeedsMoreRounds.Equals(Get(result, "Status")) && ++tries < 3);

            Assert.True(RunStatus.Done.Equals(Get(result, "Status")), $"{device.Name}, {tries + 1} tries: {Get(result, "Status")}");
            Assert.Equal(Rows(expected), Rows(result));
        }

        static object? Get(object of, string name) => of.GetType().GetProperty(name)!.GetValue(of);

        static IEnumerable<string> Rows(object result) => ((System.Collections.IEnumerable)Get(Get(result, "Output")!, "Far")!).Cast<object>().Select(f => f.ToString()!);
    }

    /// <summary>What makes long ways faster takes memory. If the host does not allow that much, the run does without.</summary>
    [Theory]
    [InlineData("FarRun", "Far", "line, any order")]
    [InlineData("FarRun", "Far", "comb, both ways")]
    [InlineData("GetRun", "Got", "ladder, both ways")]
    [InlineData("GetRun", "Got", "line, any order")]
    public void Long_ways_need_no_more_memory_than_others(string pipeline, string fact, string shape)
    {
        const int Size = 9000;
        var type = Program.Value.GetType(pipeline)!;
        var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, Size, Links(shape, Size, new Random(3), 0), 3, 100, 1])!;
        var expected = Agreement.Run(type, input, Device.SingleCore);
        foreach (var device in Devices.Parallel)
        {
            // Each amount is tried on a program that knows nothing yet of how much it takes.
            var done = 0;
            for (var memory = 1L << 19; memory <= 1L << 24; memory += memory / 4)
            {
                object result;
                RunOptions? options = new() { Memory = memory };
                do
                {
                    result = type.GetMethod("Run")!.Invoke(null, [input, device, options])!;
                    options = (RunOptions?)Get(result, "Next");
                }
                while (RunStatus.NeedsMoreRounds.Equals(Get(result, "Status")));

                if (RunStatus.NeedsMoreRoom.Equals(Get(result, "Status")) && done == 0) continue;
                Assert.True(RunStatus.Done.Equals(Get(result, "Status")), $"{device.Name}, {memory} bytes: {Get(result, "Status")} {Get(result, "Problem")}");
                done++;
                var (left, right) = (Get(Get(expected, "Output")!, fact)!, Get(Get(result, "Output")!, fact)!);
                Assert.True(((System.Collections.IEnumerable)left).Cast<object>().Select(f => f.ToString()).SequenceEqual(((System.Collections.IEnumerable)right).Cast<object>().Select(f => f.ToString())), $"{device.Name}, {memory} bytes: {fact} differs.");
            }

            Assert.True(done > 0, device.Name);
        }

        static object? Get(object of, string name) => of.GetType().GetProperty(name)!.GetValue(of);
    }

    /// <summary>
    /// Where rows of rules are many for each row of a fact, a graphics card may let it spread by going over them again and again instead of listing who
    /// waits. It does so while that leads far, and builds the lists where it does not: here along a way whose links come last first, beside links that
    /// are never reached.
    /// </summary>
    [Theory]
    [InlineData("at random")]
    [InlineData("a way against the order of its links")]
    [InlineData("a start that leads nowhere")]
    [InlineData("a short way beside many links among few")]
    public void Facts_spread_alike_where_links_are_many(string shape)
    {
        const int Size = 9000, Way = 2000, Many = 200_000, Few = 16;
        var random = new Random(7);
        var links = shape switch
        {
            "at random" => Enumerable.Range(0, Many).Select(_ => (random.Next(Size), random.Next(Size))),
            "a way against the order of its links" => Enumerable.Range(0, Way - 1).Reverse().Select(i => (i, i + 1))
                .Concat(Enumerable.Range(0, Many).Select(_ => (random.Next(Size / 2, Size), random.Next(Size / 2, Size)))),
            "a short way beside many links among few" => Enumerable.Range(0, Few / 2).Reverse().Select(i => (i, i + 1))
                .Concat(Enumerable.Range(0, 20 * Few).Select(_ => (random.Next(Few / 2 + 1, Few), random.Next(Few / 2 + 1, Few)))),
            _ => Enumerable.Range(0, Many).Select(_ => (random.Next(1, Size), random.Next(Size))),
        };
        var all = links.ToArray();
        var size = shape.EndsWith("few", StringComparison.Ordinal) ? Few : Size;
        foreach (var pipeline in new[] { "GetRun", "ReachRun", "HoldRun" })
        {
            var type = Program.Value.GetType(pipeline)!;
            var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, size, all, 5, 1 << 20, -1])!;
            var expected = Agreement.Run(type, input, Device.SingleCore);
            foreach (var device in Devices.Parallel) Agreement.SameSolved(type, input, expected, device, $"{pipeline}, {shape}, {device.Name}");
        }
    }

    /// <summary>
    /// A row with thousands of links is shared by all workgroups of a graphics card, one kernel later, and not by the workgroup that finds
    /// it. Here there are such rows one behind another, so that they come up in different rounds.
    /// </summary>
    [Fact]
    public void Rows_that_many_wait_for_spread_alike()
    {
        const int Size = 40_000, Hubs = 12, Many = 9000;
        var random = new Random(11);
        var links = Enumerable.Range(0, Hubs).SelectMany(h => Enumerable.Range(0, Many).Select(_ => (h, random.Next(Hubs, Size))).Append((h, h + 1)))
            .Concat(Enumerable.Range(0, Size).Select(_ => (random.Next(Hubs, Size), random.Next(Size)))).ToArray();
        foreach (var pipeline in new[] { "GetRun", "ReachRun", "FarRun", "WideRun" })
        {
            var type = Program.Value.GetType(pipeline)!;
            var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, Size, links, 5, 100, -1])!;
            var expected = Agreement.Run(type, input, Device.SingleCore);
            foreach (var device in Devices.Parallel) Agreement.SameSolved(type, input, expected, device, $"{pipeline}, {device.Name}");
        }
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Values_spread_alike_along_every_shape(string shape)
    {
        foreach (var pipeline in new[] { "FarRun", "WideRun", "BothRun", "TurnRun", "GroupRun", "ReachRun", "GetRun" })
        {
            var type = Program.Value.GetType(pipeline)!;
            foreach (var (size, others, most, starts) in new[] { (2, 0, 9, 1), (5, 2, 100, 1), (60, 3, 1 << 30, 2), (700, 0, 100, 1), (9000, 0, 1 << 20, 1), (9000, 12, 100, 3) })
            {
                var random = new Random(size + others);
                var input = Program.Value.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [type.GetNestedType("Input")!, size, Links(shape, size, random, others), size, most, starts])!;
                var expected = Agreement.Run(type, input, Device.SingleCore);
                if (size < 100) Agreement.Same(type, Agreement.Run(type, input, Device.Scalar), expected, $"{pipeline}, {shape}, {size} rows");
                foreach (var device in Devices.For(size < 100 ? size : int.MaxValue)) Agreement.SameSolved(type, input, expected, device, $"{pipeline}, {shape}, {size} rows, {others} other links, {device.Name}");
            }
        }
    }

    // Cores that go on together: what waits at the beginning comes to a core in chunks, and one that has begun may find a chunk with places of the level it is at among better ones.
    [Fact]
    public void Nothing_that_waits_is_lost()
    {
        const int Rows = 1000;
        var words = new int[Rows];
        var waiting = new List<long>();
        for (var row = 0; row < Rows; row++)
        {
            words[row] = row < 70 ? 0 : row % 3;
            waiting.Add(Canopy.Cpu.BestFirst.Entry(row, (uint)words[row]));
        }

        var core = Canopy.Cpu.BestTogether.Of([words], [Rows], false, [waiting], new(1, int.MaxValue))!.Join(0);
        var taken = new bool[Rows];
        while (core.Take(out _, out var row)) taken[row] = true;
        Assert.Equal(Rows, taken.Count(t => t));
    }

    /// <summary>
    /// A run says for the next one whether there were links enough to go over all of them again and again, before lists are made. Where there are far more or far fewer the next time, what is found is right
    /// all the same.
    /// </summary>
    [Fact]
    public void What_a_run_says_of_its_links_leaves_the_next_one_right()
    {
        var host = Build.Load("""
            using System.Collections.Generic;
            using System.Linq;

            [Table] public readonly partial record struct Node(bool Begins);
            [Table] public readonly partial record struct Link(Ref<Node> From, Ref<Node> To);
            [Fact(Combine.Any)] public readonly partial record struct Got(Ref<Node> Node);
            [Repeat(BoundedBy = "the nodes there are")]
            static class Spreading
            {
                [Rule] static Facts<Got> First(Table<Node> nodes) => from n in nodes.Rows where n.Begins select new Got(n);
                [Rule] static Facts<Got> Further(Table<Link> links) => from l in links where l.From.Got select new Got(l.To);
            }
            [Stage(Reads = [typeof(Node), typeof(Link)], Rules = [typeof(Spreading)])] public static class S;
            [Pipeline(Inputs = [typeof(Node), typeof(Link)], Stages = [typeof(S)], Outputs = [typeof(Got)])] public static partial class Spread;

            public static class Host
            {
                public static string Of(Device device)
                {
                    var (options, wrong) = (new RunOptions(), "");
                    foreach (var (count, perNode) in ((int, double)[])[(4_000, 1.5), (4_000, 30), (4_000, 30), (4_000, 1.5), (4_000, 0.5), (300, 20), (20_000, 12), (20_000, 2)])
                    {
                        var (random, input) = (new System.Random(count + (int)(10 * perNode)), new Spread.Input());
                        var nodes = input.Node.AddRange([.. Enumerable.Range(0, count).Select(i => new Node(i % 1_000 == 7))]);
                        var numbers = Enumerable.Range(0, count).ToDictionary(i => nodes[i]);
                        var links = Enumerable.Range(0, (int)(count * perNode)).Select(_ => (From: random.Next(count), To: random.Next(count))).ToList();
                        foreach (var (from, to) in links) input.Link.Add(new(nodes[from], nodes[to]));
                        var after = links.ToLookup(l => l.From, l => l.To);
                        var (expected, waiting) = (new SortedSet<int>(Enumerable.Range(0, count).Where(i => i % 1_000 == 7)), new Stack<int>());
                        foreach (var one in expected) waiting.Push(one);
                        while (waiting.TryPop(out var at))
                            foreach (var to in after[at])
                                if (expected.Add(to)) waiting.Push(to);
                        var result = Spread.Run(input, device, options);
                        while (result.Status != RunStatus.Done && result.Next is { } more) result = Spread.Run(input, device, more);
                        if (result.Status != RunStatus.Done) return $"{count} nodes, {perNode} links each: {result.Status} {result.Problem}";
                        if (!result.Output!.Got.Select(g => numbers[g.Node]).Order().SequenceEqual(expected)) wrong += $" {count} nodes with {perNode} links each;";
                        options = result.Next ?? options;
                    }

                    return wrong;
                }
            }
            """).GetType("Host")!;
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel]) Assert.Equal((device.Name, ""), (device.Name, (string)host.GetMethod("Of")!.Invoke(null, [device])!));
    }
}
