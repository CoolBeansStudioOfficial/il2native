using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using Canopy.Examples;
using Canopy.Examples.Coverage;

namespace CanopyTests;

/// <summary>
/// Solving never changes a result. Solved plans are run by their definition, so this says nothing about any back end.
/// </summary>
public class SolverTests(Xunit.Abstractions.ITestOutputHelper log)
{
    /// <summary>Solves a plan for some of its outputs, and requires the same tables and bytes as without solving.</summary>
    internal static Pipeline Check(Pipeline plan, Dictionary<string, List<Cells>> inputs, IEnumerable<string> outputs, string where)
    {
        var asked = plan with { Outputs = outputs.ToSeq() };
        var solved = Solver.Solve(asked);
        foreach (var tiling in solved.Assumes) Assert.True(Holds(tiling), $"{where}: {tiling} does not hold.");
        var (expected, actual) = (new PlanRunner(plan, inputs, 1), new PlanRunner(PlanText.Read<Pipeline>(PlanText.Write(solved)), inputs, 2));
        expected.Run();
        actual.Run();
        foreach (var fact in asked.Outputs)
        {
            Assert.True(
                expected.Facts(fact).SequenceEqual(actual.Facts(fact)),
                $"{where}: {fact} differs.\nexpected: {string.Join(" ", expected.Facts(fact))}\nsolved:   {string.Join(" ", actual.Facts(fact))}\n{PlanText.Write(solved.Contents.Stages)}");
            Assert.Equal(expected.Unknown(fact), actual.Unknown(fact));
        }

        Assert.Equal(expected.Written.Keys.Order(), actual.Written.Keys.Order());
        foreach (var (rule, bytes) in expected.Written) Assert.True(bytes.SequenceEqual(actual.Written[rule]), $"{where}: the bytes of {rule} differ.");
        return solved;

        // The inputs of these tests are made one range after another.
        bool Holds(Tiling tiling)
        {
            var at = plan.Contents.Tables.First(t => t.Name == tiling.Owner).Columns.Select(c => c.Name).ToList().IndexOf(tiling.Column);
            var next = 0L;
            foreach (var row in inputs[tiling.Owner])
            {
                var range = (Span)row.Items[at]!;
                if (range.Count > 0 && range.Start != next) return false;
                next += range.Count;
            }

            return next == inputs[tiling.Table].Count;
        }
    }

    [Fact]
    public void Rules_that_pass_facts_on_become_one_operation()
    {
        var plan = PlanText.Read<Pipeline>(Encoded.Plan);
        var solved = Solver.Solve(plan);
        var one = Assert.IsType<Solved>(Assert.Single(Assert.Single(solved.Contents.Stages).Steps));
        Assert.Single(one.Parts.OfType<CarriedState>());
        Assert.Single(one.Parts.OfType<CarriedTotal>());
        Assert.Single(one.Results);
        Assert.Equal(3, plan.Contents.Tables.OfType<FactTable>().Count());
        Assert.Single(solved.Contents.Tables.OfType<FactTable>());
    }

    /// <summary>Whoever writes the rules need not know which way is the fastest.</summary>
    [Theory]
    [InlineData(typeof(Canopy.Examples.Calls.OwnedByTree))]
    [InlineData(typeof(Canopy.Examples.Calls.OwnedByGroup))]
    public void Every_way_to_find_owners_becomes_the_shortest(Type pipeline)
    {
        var solved = Rules(pipeline);
        log.WriteLine(PlanText.Write(solved.ToSeq()));
        Assert.Equal(Rules(typeof(Canopy.Examples.Calls.OwnedInRounds)), solved);

        static List<Rule> Rules(Type pipeline)
        {
            var stage = Assert.Single(Solver.Solve(PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!)).Contents.Stages);
            var repeat = Assert.IsType<Repeat>(Assert.Single(stage.Steps));

            // Only the names of rules and variables may differ.
            return [.. repeat.Rules.Select(rule =>
            {
                var variables = Nodes.All(rule).OfType<Canopy.Compiler.Plan.Local>().Distinct().Select((l, i) => (l, i)).ToDictionary(v => v.l.Id, v => (Expr)new Canopy.Compiler.Plan.Local(v.l.Type, v.i));
                return Nodes.Replace(rule, variables) with { Name = "" };
            }).OrderBy(r => r.ToString(), StringComparer.Ordinal)];
        }
    }

    /// <summary>A graphics card waits between rounds, so there what a tree finds in few steps is not left to them.</summary>
    [Fact]
    public void Graphics_cards_keep_what_a_tree_finds()
    {
        var one = Solver.Solve(PlanText.Read<Pipeline>(Canopy.Examples.Calls.OwnedByTree.Plan), out var cards);
        Assert.DoesNotContain(Nodes.All(one.Contents.Stages), n => n is SolveDown);
        Assert.Contains(Nodes.All(Assert.IsType<Pipeline>(cards).Contents.Stages), n => n is SolveDown);
        Solver.Solve(PlanText.Read<Pipeline>(Canopy.Examples.Calls.OwnedByGroup.Plan), out var none);
        Assert.Null(none);
    }

    static int Facts(Pipeline plan) => plan.Contents.Tables.OfType<FactTable>().Count();

    static int Steps(Pipeline plan) => plan.Contents.Stages.Sum(s => s.Steps.Count);

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    [InlineData(true, 1)]
    [Trait("Takes", "Long")]
    public void Random_programs_solved_for_random_outputs(bool flat, int part)
    {
        var (facts, factsLeft, steps, stepsLeft) = (0, 0, 0, 0);
        for (var seed = part * 100; seed < part * 100 + 12; seed++)
        {
            var (pipeline, input) = RandomPrograms.Load(5000 + seed, flat);
            var plan = PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!);
            var random = new Random(seed);
            for (var run = 0; run < 5; run++)
            {
                var inputs = Agreement.Inputs(pipeline, plan, Agreement.Run(pipeline, input(run), Device.Scalar));
                var outputs = plan.Contents.Tables.OfType<FactTable>().Select(f => f.Name).Where(_ => run == 0 || random.Next(5) == 0).ToList();
                var solved = Check(plan, inputs, outputs, $"seed {seed}, run {run}");
                if (run == 0) continue;
                (facts, factsLeft) = (facts + Facts(plan), factsLeft + Facts(solved));
                (steps, stepsLeft) = (steps + Steps(plan), stepsLeft + Steps(solved));
            }
        }

        log.WriteLine($"{facts} facts became {factsLeft}, {steps} steps became {stepsLeft}");
        Assert.True(factsLeft < facts && stepsLeft < steps, $"{facts} facts became {factsLeft}, {steps} steps became {stepsLeft}");
    }

    [Theory]
    [InlineData(typeof(Specification))]
    [InlineData(typeof(Everything))]
    [InlineData(typeof(Flat))]
    [InlineData(typeof(Nested))]
    [InlineData(typeof(Collapsed))]
    [InlineData(typeof(Linked))]
    [InlineData(typeof(Canopy.Examples.Calls.Reachable))]
    public void Examples_have_a_solution(Type pipeline)
    {
        var plan = PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!);
        var solved = Solver.Solve(plan);
        log.WriteLine($"{Facts(plan)} facts became {Facts(solved)}, {Steps(plan)} steps became {Steps(solved)}");
        log.WriteLine(PlanText.Write(solved.Contents.Stages));
        foreach (var step in solved.Contents.Stages.SelectMany(s => s.Steps))
            Assert.Empty(Nodes.All(step).OfType<Filter>().Where(f => CouldBeEarlier(f, (step as Repeat)?.Grows)).Select(f => PlanText.Write(f)));
    }

    /// <summary>Whether a condition is tested for each of some rows although it uses nothing of them. Then it could be tested once, before them.</summary>
    /// <param name="grows">What grows in the repeat that it is in. What reads that stays behind rows that can be found once, before all rounds.</param>
    static bool CouldBeEarlier(Filter filter, Seq<string>? grows)
    {
        bool Reads(object part) => grows is not null && Nodes.All(part).Any(n => ((n as FactOf)?.Fact ?? (n as Scan)?.Table) is { } read && grows.Contains(read));
        var isLate = Reads(filter.Condition);
        var used = Nodes.All(filter.Condition).OfType<Canopy.Compiler.Plan.Local>().Select(l => l.Id).ToHashSet();
        for (var rows = filter.Input; ;)
        {
            var (before, given) = rows switch
            {
                Filter { Input: var input } => (input, []),
                Let let => (let.Input, [let.Variable.Id]),
                Present present => (present.Input, [present.Value.Id]),
                Expand expand => (expand.Input, [expand.Row.Id]),
                Members members => (members.Input, [members.Member.Id]),
                Join join => (join.Left, GivenBy(join.Right)),
                _ => ((Relation?)null, new HashSet<int>()),
            };
            if (before is null || used.Overlaps(given)) return false;
            var over = rows switch { Expand expand => expand.Range, Members members => members.Set, Join join => join.Right, _ => (object?)null };
            if (over is not null) return !isLate || Reads(rows);
            rows = before;
        }
    }

    /// <summary>The variables that rows have. Rows that were only asked about give none.</summary>
    static HashSet<int> GivenBy(Relation rows) => rows switch
    {
        Exists exists => GivenBy(exists.Input),
        Fewer fewer => GivenBy(fewer.Input),
        Filter filter => GivenBy(filter.Input),
        Let let => [.. GivenBy(let.Input), let.Variable.Id],
        Present present => [.. GivenBy(present.Input), present.Value.Id],
        Expand expand => [.. GivenBy(expand.Input), expand.Row.Id],
        Members members => [.. GivenBy(members.Input), members.Member.Id],
        Join join => [.. GivenBy(join.Left), .. GivenBy(join.Right)],
        _ => [.. Nodes.All(rows).OfType<Canopy.Compiler.Plan.Local>().Select(l => l.Id)],
    };

    /// <summary>The example of CANOPY.md section 3.2 on every device, where blocks of rows begin in the middle of things.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Solved_programs_run_whether_or_not_ranges_cover_the_table(bool isCovered)
    {
        var random = new Random(3);
        for (var size = 0; size < 3000; size = size * 2 + 1)
        {
            var input = new Encoded.Input();
            var ops = input.Op.AddRange([.. Enumerable.Range(0, size).Select(_ => new Op((OpKind)random.Next(3)))]);
            for (var at = 0; at < size;)
            {
                var count = Math.Min(random.Next(40), size - at);
                input.Method.Add(new(default, Part(ops, at, count)));
                at += isCovered ? count : count + random.Next(2);
                if (!isCovered && random.Next(9) == 0) at = Math.Max(0, at - 3);
            }

            var expected = Agreement.Run(typeof(Encoded), input, Device.Scalar);
            foreach (var device in Devices.For(size)) Agreement.SameSolved(typeof(Encoded), input, expected, device, $"{size} rows, {device.Name}");
        }

        static Canopy.Range<Op> Part(Canopy.Range<Op> all, int start, int count) => new(all.Store, all.Start + start, count);
    }

    /// <summary>One step and one kernel at a time, which is there for debugging and to compare with.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Takes", "Long")]
    public void Programs_with_a_kernel_for_each_step_agree(bool flat)
    {
        for (var seed = 6000; seed < 6005; seed++)
        {
            var (pipeline, input) = RandomPrograms.Load(seed, flat, isMerged: false);
            for (var run = 0; run < 5; run++)
            {
                var given = input(run);
                var expected = Agreement.Run(pipeline, given, Device.Scalar);
                foreach (var device in Devices.References.Concat(Devices.Parallel)) Agreement.Same(pipeline, expected, Agreement.Run(pipeline, given, device), $"seed {seed}, run {run}, {device.Name}");
            }
        }
    }

    [Fact]
    public void Repeats_that_can_grow_together_share_their_rounds()
    {
        var plan = PlanText.Read<Pipeline>((string)Build.Load("""
            [Table] public readonly partial record struct N(bool Start);
            [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To);
            [Fact(Combine.Any)] public readonly partial record struct A(Ref<N> N);
            [Fact(Combine.Any)] public readonly partial record struct B(Ref<N> N);
            [Fact(Combine.Any)] public readonly partial record struct C(Ref<N> N);
            [Repeat(BoundedBy = "path")] static class First
            {
                [Rule] static Facts<A> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new A(n);
                [Rule] static Facts<A> Go(Table<L> ls) => from l in ls where l.From.A select new A(l.To);
            }
            [Repeat(BoundedBy = "path")] static class Second
            {
                [Rule] static Facts<B> Begin(Table<N> ns) => from n in ns.Rows where n.A && !n.Start select new B(n);
                [Rule] static Facts<B> Back(Table<L> ls) => from l in ls where l.To.B select new B(l.From);
            }
            [Repeat(BoundedBy = "path")] static class Third
            {
                [Rule] static Facts<C> Begin(Table<N> ns) => from n in ns.Rows where !n.B select new C(n);
                [Rule] static Facts<C> Go(Table<L> ls) => from l in ls where l.From.C select new C(l.To);
            }
            [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(First), typeof(Second), typeof(Third)])] public static class S;
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(A), typeof(C)])] public static partial class P;
            """).GetType("P")!.GetProperty("Plan")!.GetValue(null)!);
        var repeats = Solver.Solve(plan).Contents.Stages[0].Steps.OfType<Repeat>().ToList();

        // The third tests whether facts of the second are missing, so it has to wait for all of them.
        Assert.Equal([4, 2], repeats.Select(r => r.Rules.Count));
    }

    [Fact]
    public void Repeats_become_as_few_as_must_wait_for_each_other()
    {
        var program = Build.Load("""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct N(bool Start);
            [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To);
            [Fact(Combine.Any)] public readonly partial record struct A(Ref<N> N);
            [Fact(Combine.Any)] public readonly partial record struct B(Ref<N> N);
            [Fact(Combine.Any)] public readonly partial record struct C(Ref<N> N);
            [Fact(Combine.Any)] public readonly partial record struct D(Ref<N> N);
            [Fact(Combine.Any)] public readonly partial record struct Missing(Ref<N> N);
            [Repeat(BoundedBy = "path")] static class First
            {
                [Rule] static Facts<A> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new A(n);
                [Rule] static Facts<A> Go(Table<L> ls) => from l in ls where l.From.A select new A(l.To);
            }
            [Repeat(BoundedBy = "path")] static class Second
            {
                [Rule] static Facts<B> Begin(Table<Missing> all) => from one in all select new B(one.N);
                [Rule] static Facts<B> Back(Table<L> ls) => from l in ls where l.To.B select new B(l.From);
            }
            [Repeat(BoundedBy = "path")] static class Third
            {
                [Rule] static Facts<C> Begin(Table<N> ns) => from n in ns.Rows where n.A && n.Missing select new C(n);
                [Rule] static Facts<C> Next(Table<L> ls) => from l in ls where l.To.A && l.To.Missing select new C(l.From);
                [Rule] static Facts<C> Go(Table<L> ls) => from l in ls where l.From.C select new C(l.To);
            }
            [Repeat(BoundedBy = "path")] static class Fourth
            {
                [Rule] static Facts<D> Begin(Table<N> ns) => from n in ns.Rows where !n.Start select new D(n);
                [Rule] static Facts<D> Go(Table<L> ls) => from l in ls where l.From.D select new D(l.To);
            }
            [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(First), typeof(Second), typeof(Third), typeof(Fourth)])]
            public static class S
            {
                [Rule] static Facts<Missing> Without(Table<L> ls) => from l in ls where !l.From.A || !l.To.A group l by l.To into some where some.Count() > 1 select new Missing(some.Key);
            }
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(A), typeof(B), typeof(C), typeof(D)])] public static partial class P;
            public static class Fill
            {
                public static object Of(int size, int seed)
                {
                    var random = new System.Random(seed);
                    var input = new P.Input();
                    var all = input.N.Reserve(size);
                    for (var i = 0; i < size; i++) input.N[all[i]] = new(random.Next(5) == 0);
                    for (var i = 0; i < size * 3 / 2; i++) input.L.Add(new(all[random.Next(size)], all[random.Next(size)]));
                    return input;
                }
            }
            """);
        var type = program.GetType("P")!;
        var steps = Solver.Solve(PlanText.Read<Pipeline>((string)type.GetProperty("Plan")!.GetValue(null)!)).Contents.Stages[0].Steps;
        Assert.Equal([["A", "D"], ["B", "C"]], steps.OfType<Repeat>().Select(r => r.Grows.ToArray()));

        // What the later repeats begin with needs the first to end, and comes between them.
        Assert.IsType<Repeat>(steps[0]);
        Assert.IsType<Repeat>(steps[^1]);
        for (var seed = 0; seed < 20; seed++)
        {
            var input = program.GetType("Fill")!.GetMethod("Of")!.Invoke(null, [1 + seed, seed])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in (Device[])[Device.SingleCore, Device.OnCores(4)]) Agreement.Same(type, expected, Agreement.Run(type, input, device), $"seed {seed}, {device.Name}");
        }
    }

    [Fact]
    public void Costs_say_what_rules_became_and_how_good_that_is()
    {
        var input = new Encoded.Input();
        var ops = input.Op.AddRange([.. Enumerable.Range(0, 100).Select(i => new Op((OpKind)(i % 3)))]);
        input.Method.Add(new(default, ops));
        var solved = Encoded.Run(input, Device.SingleCore);
        var cost = Assert.Single(solved.Costs, c => c.Memory == 1200);
        Assert.Equal((100, 2, 1200), (cost.Rows, cost.States, cost.Memory));

        // What was solved away is listed, with what took it in.
        Assert.Equal(3, solved.Costs.Count);
        Assert.All(solved.Costs, c => Assert.Equal((cost.Operation, TimeSpan.Zero), (c.Operation, c.Time)));
        // One core cannot do with less than a look at each row. The record is for several cores too, where states that stay apart leave most of them idle.
        var along = Assert.Single(solved.Operations);
        Assert.Equal(("Along", Standing.BestKnown), (along.Name, along.Standing));
        Assert.NotNull(along.Source);

        var unsolved = Encoded.Run(input, Device.SingleCore, new() { Unsolved = true });
        Assert.Equal(3, unsolved.Costs.Count(c => !c.Rule.Contains(' ')));

        // Every command that looks at rows says how good it is. One that decides whether others run looks at none, and these say it themselves.
        string[] books = ["Carry", "Break", "Tally", "MustEqual", "Quotient", "Either", "Skip", "Unsupported"];
        foreach (var type in typeof(Canopy.Parallel.Command).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(Canopy.Parallel.Command)) && !books.Contains(t.Name)))
        {
            var command = (Canopy.Parallel.Command)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
            if (command is Canopy.Parallel.Grouping) command = new Canopy.Parallel.Grouping(new([], 0, 0), new([], 0, 0, 0, 0), []);
            foreach (var backend in Enum.GetValues<Backend>())
            {
                var limit = Limits.Of(command, backend);
                Assert.True(limit is not null, $"{type.Name} has no limit.");
                Assert.True(limit.Value.Standing == Standing.Proven || limit.Value.Source is not null, $"Nothing says that {type.Name} is the best that is known.");
                Assert.False(string.IsNullOrEmpty(limit.Value.Depth), $"{type.Name} has no depth.");

                // On cards, hash tables and radix sort rest on an assumption or on what was measured, and so are not proven.
                if (backend != Backend.Cpu && command is Canopy.Parallel.Sort or Canopy.Parallel.Merge) Assert.Equal(Standing.BestKnown, limit.Value.Standing);
            }
        }
    }

    /// <summary>Section 3.3: one step and one kernel at a time. The test there is leaves out the graphics cards.</summary>
    [Theory]
    [Trait("Needs", "Cards")]
    [InlineData(6000, false)]
    [InlineData(6001, true)]
    public void A_kernel_for_each_step_agrees_on_cards(int seed, bool flat)
    {
        var (pipeline, input) = RandomPrograms.Load(seed, flat, isMerged: false);
        Devices.WithOwn(library =>
        {
            foreach (var run in (int[])[1, 4])
            {
                var expected = Agreement.Run(pipeline, input(run), Device.Scalar);
                foreach (var device in Devices.On(library).Where(d => d.Backend != Backend.Cpu)) Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input(run), device), $"seed {seed}, run {run}, {device.Name}");
            }
        });
    }
}
