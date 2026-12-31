using System.Reflection;
using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Parallel;

namespace CanopyTests;

/// <summary>
/// What follows from the rules about the tables of facts is part of the plan, and nothing is claimed that need not hold. Running a plan by its
/// definition requires every claim, so these also run it that way. Where a claim makes work needless, it is not done.
/// </summary>
public class KnownTests
{
    const string Source = """
        [Table] public readonly partial record struct Block(int Key);
        [Table] public readonly partial record struct Def(Ref<Block> Block, int Key);
        [Table] public readonly partial record struct Use(Ref<Def> Def, Ref<Def>? Maybe, int Key, bool Flag);

        // A rule gives these for each row once and in order, so what it makes is the table.
        [Fact(Combine.Any)] public readonly partial record struct Keyed(Ref<Use> Use, int Key);
        [Fact(Combine.Only)] public readonly partial record struct Kept(Ref<Use> Use, Ref<Def> Def, int Key);
        [Fact(Combine.Any)] public readonly partial record struct MaybeOf(Ref<Use> Use, Ref<Def>? Def);
        // Once each, but the last row first.
        [Fact(Combine.Any)] public readonly partial record struct Backwards(Ref<Use> Use, int Position);
        // Two rules give it.
        [Fact(Combine.Any)] public readonly partial record struct Twice(Ref<Use> Use, int Key);
        // The rows are not the first column, and it is often the same. The block follows from the definition.
        [Fact(Combine.Any)] public readonly partial record struct Used(Ref<Def> Def, Ref<Block> Block);
        // It does not.
        [Fact(Combine.Any)] public readonly partial record struct Met(Ref<Def> Def, int Key);
        [Fact(Combine.Sum)] public readonly partial record struct Count(Ref<Def> Def, Ref<Block> Block, long Uses);
        // A key that may be no row.
        [Fact(Combine.Any)] public readonly partial record struct Maybes(Ref<Def>? Def, Ref<Use> Use);
        // The rows are not a column of the key, so combining leaves some of them out.
        [Fact(Combine.Min)] public readonly partial record struct FirstUse(Ref<Def> Def, Ref<Use> Use);
        // A fact that grows.
        [Fact(Combine.Any)] public readonly partial record struct Grown(Ref<Def> Def, int Steps);
        // Each group once, in the order of its keys, whether the keys are rows or values, one or several.
        [Fact(Combine.Only)] public readonly partial record struct PerKey(int Key, long Sum);
        [Fact(Combine.Only)] public readonly partial record struct PerPair(Ref<Def> Def, int Key, long Sum);
        // Not by the first column.
        [Fact(Combine.Any)] public readonly partial record struct Turned(long Sum, int Key);
        // What a tree gives is about each of its rows once, and of a way only about some.
        [Table] public readonly partial record struct Node(Ref<Node>? Up, int Key);
        [Fact(Combine.Only)] public readonly partial record struct Below(Ref<Node> Node, bool Has);
        [Fact(Combine.Only)] public readonly partial record struct Above(Ref<Node> Node, bool Has);
        [Fact(Combine.Only)] public readonly partial record struct RootOf(Ref<Node> Node, Ref<Node> Root, int Depth);
        [Fact(Combine.Any)] public readonly partial record struct OnWay(Ref<Node> Node);
        [Fact(Combine.Any)] public readonly partial record struct DeepOnWay(Ref<Node> Node, int Key);
        // Not by the row itself.
        [Fact(Combine.Any)] public readonly partial record struct Roots(Ref<Node> Root);
        // Pairs of a join, each once. Several rows of one definition give several of the other side, and no device need meet those in order.
        [Fact(Combine.Any)] public readonly partial record struct Pairs(Ref<Use> Use, Ref<Use> Other);

        [Stage(Reads = [typeof(Block), typeof(Def), typeof(Use)])]
        public static class Rules
        {
            [Rule] static Facts<Keyed> Keys(Table<Use> uses) => from u in uses.Rows select new Keyed(u, u.Key);
            [Rule] static Facts<Kept> Flagged(Table<Use> uses) => from u in uses.Rows where u.Flag select new Kept(u, u.Def, u.Key);
            [Rule] static Facts<MaybeOf> Maybe(Table<Use> uses) => from u in uses.Rows select new MaybeOf(u, u.Maybe);
            [Rule] static Facts<Backwards> Last(Table<Use> uses) => from p in (from u in uses.Rows orderby u descending select u).Number() select new Backwards(p.Row, p.Position);
            [Rule] static Facts<Twice> Own(Table<Use> uses) => from u in uses.Rows select new Twice(u, u.Key);
            [Rule] static Facts<Twice> Other(Table<Use> uses) => from u in uses.Rows where u.Flag select new Twice(u, 1 - u.Key);
            [Rule] static Facts<Used> Blocks(Table<Use> uses) => from u in uses.Rows select new Used(u.Def, u.Def.Block);
            [Rule] static Facts<Met> Meet(Table<Use> uses) => from u in uses.Rows select new Met(u.Def, u.Key);
            [Rule] static Facts<Count> Counted(Table<Use> uses) => from u in uses.Rows select new Count(u.Def, u.Def.Block, 1);
            [Rule] static Facts<FirstUse> Firsts(Table<Use> uses) => from u in uses.Rows select new FirstUse(u.Def, u);
            [Rule] static Facts<Pairs> SameDef(Table<Use> uses) => from u in uses.Rows join o in uses.Rows on u.Def equals o.Def select new Pairs(u, o);
            [Rule] static Facts<PerKey> SumOfKey(Table<Use> uses) => from u in uses.Rows group u by u.Key into g select new PerKey(g.Key, g.Sum(x => (long)x.Def.Key));
            [Rule] static Facts<PerPair> SumOfPair(Table<Use> uses) => from u in uses.Rows group u by new { u.Def, u.Key } into g where g.Count() > 1 select new PerPair(g.Key.Def, g.Key.Key, g.Sum(x => 1L));
            [Rule] static Facts<Turned> SumFirst(Table<Use> uses) => from u in uses.Rows group u by u.Key into g select new Turned(g.Sum(x => (long)x.Def.Key), g.Key);
            [Rule] static Facts<Maybes> Whether(Table<Use> uses) => from u in uses.Rows select new Maybes(u.Maybe, u);
        }

        [Stage(Reads = [typeof(Node)])]
        public static class Trees
        {
            [Rule] static Facts<Below> Up(Table<Node> nodes) => from s in nodes.SolveUp(n => n.Up, false, (a, b) => a || b, (n, has) => has || n.Key == 3) select new Below(s.Row, s.After);
            [Rule] static Facts<Above> Down(Table<Node> nodes) => from s in nodes.SolveDown(n => n.Up, false, (n, has) => has || n.Key == 3) select new Above(s.Row, s.After);
            [Rule] static Facts<RootOf> Follow(Table<Node> nodes) => from c in nodes.Follow(n => n.Up) select new RootOf(c.Row, c.End, c.Steps);
            [Rule] static Facts<OnWay> Visit(Table<Node> nodes) => from n in nodes.Follow(n => n.Key == 3, n => n.Up) select new OnWay(n);
            [Rule] static Facts<DeepOnWay> Some(Table<Node> nodes) => from n in nodes.Follow(n => n.Key == 3, n => n.Up) where n.Key > 1 select new DeepOnWay(n, n.Key);
            [Rule] static Facts<Roots> Ends(Table<Node> nodes) => from c in nodes.Follow(n => n.Up) select new Roots(c.End);
        }

        [Stage(Reads = [typeof(Def), typeof(Use)])]
        public static class Growing
        {
            [Repeat(BoundedBy = "three steps")]
            static class Steps
            {
                [Rule] static Facts<Grown> Start(Table<Use> uses) => from u in uses.Rows select new Grown(u.Def, 0);
                [Rule] static Facts<Grown> Step(Table<Grown> grown) => from g in grown where g.Steps < 3 select new Grown(g.Def, g.Steps + 1);
            }
        }

        [Pipeline(
            Inputs = [typeof(Block), typeof(Def), typeof(Use), typeof(Node)], Stages = [typeof(Rules), typeof(Trees), typeof(Growing)],
            Outputs = [typeof(Keyed), typeof(Kept), typeof(MaybeOf), typeof(Backwards), typeof(Twice), typeof(Used), typeof(Met), typeof(Count), typeof(Maybes), typeof(FirstUse), typeof(Grown), typeof(PerKey), typeof(PerPair), typeof(Turned), typeof(Pairs),
                typeof(Below), typeof(Above), typeof(RootOf), typeof(OnWay), typeof(DeepOnWay), typeof(Roots)])]
        public static partial class P;

        public static class Host
        {
            public static P.Input Fill(int rows)
            {
                var input = new P.Input();
                var blocks = new Ref<Block>[rows / 4 + 1];
                for (var i = 0; i < blocks.Length; i++) blocks[i] = input.Block.Add(new(i));
                var defs = new Ref<Def>[rows / 3 + 1];
                for (var i = 0; i < defs.Length; i++) defs[i] = input.Def.Add(new(blocks[i * 7 % blocks.Length], i));
                for (var i = 0; i < rows; i++) input.Use.Add(new(defs[i * 13 % defs.Length], i % 3 == 0 ? null : defs[i * 5 % defs.Length], i * 31 % 17 - 8, i % 4 != 1));

                // Half of the parents come after their children.
                var nodes = input.Node.Reserve(rows);
                Ref<Node> At(int i) => nodes[(i | 1) < rows ? i ^ 1 : i];
                for (var i = 0; i < rows; i++) input.Node[At(i)] = new(i % 11 == 0 ? null : At(i / 2), i * 7 % 29);
                return input;
            }
        }
        """;

    static readonly Lazy<Assembly> Program = new(() => Build.Load(Source));

    static Pipeline Plan => PlanText.Read<Pipeline>((string)Program.Value.GetType("P")!.GetProperty("Plan")!.GetValue(null)!);

    static string[] Claims(Pipeline plan) => [.. plan.Contents.Knows.Select(k => $"{k.Table[(k.Table.LastIndexOf('.') + 1)..]} {k.Kind} {string.Join(",", k.Columns)}")];

    [Fact]
    public void A_plan_says_what_follows_from_its_rules() => Assert.Equal(
        new[]
        {
            "Backwards AtMostOnce 0", "Backwards Complete 0",
            "Count Unique 0",
            "FirstUse AtMostOnce 1", "FirstUse Sorted 1",
            "Keyed AtMostOnce 0", "Keyed Sorted 0", "Keyed Complete 0",
            "Kept AtMostOnce 0", "Kept Sorted 0",
            "MaybeOf AtMostOnce 0", "MaybeOf Sorted 0", "MaybeOf Complete 0",
            "Maybes AtMostOnce 1", "Maybes Sorted 1", "Maybes Complete 1",
            "Below AtMostOnce 0", "Below Sorted 0", "Below Complete 0",
            "Above AtMostOnce 0", "Above Sorted 0", "Above Complete 0",
            "RootOf AtMostOnce 0", "RootOf Sorted 0", "RootOf Complete 0",
            "OnWay AtMostOnce 0", "OnWay Sorted 0",
            "DeepOnWay AtMostOnce 0", "DeepOnWay Sorted 0",
            "Used Unique 0",
            "Pairs AtMostOnce 0,1", "PerKey AtMostOnce 0", "PerKey Sorted 0", "PerPair AtMostOnce 0,1", "PerPair Sorted 0,1",
        }.Order(StringComparer.Ordinal),
        Claims(Plan).Order(StringComparer.Ordinal));

    /// <summary>What every example says is known holds in what scalar execution makes of it, on the inputs that the tests have for it.</summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Every_claim_of_every_example_holds()
    {
        // The largest inputs would take the plan's definition very long, and have no rules that the others do not.
        var claimed = 0;
        foreach (var (name, pipeline, input) in Cases.All([]).Where(c => c.Name is not ("chain" or "windows" or "borders")).Concat(Others()))
        {
            var result = Agreement.Run(pipeline, input(), Device.Scalar);
            Agreement.Check(pipeline, result, name.Length);
            claimed += PlanText.Read<Pipeline>((string)pipeline.GetProperty("Plan")!.GetValue(null)!).Contents.Knows.Count;
        }

        Assert.NotEqual(0, claimed);
    }

    static IEnumerable<(string Name, Type Pipeline, Func<object> Input)> Others() =>
        from size in (int[])[0, 1, 7, 100]
        from one in CommandProgramTests.Programs
        select ($"{one.Name} {size}", one.Pipeline, (Func<object>)(() => one.Input(size)));

    /// <summary>
    /// Random rules of facts that are combined, some with two rules for one fact. Their claims hold by the plan's definition, and every device
    /// gives the same, whatever it makes needless.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [Trait("Takes", "Long")]
    public void Claims_about_random_combined_facts_hold(int seed)
    {
        var program = Build.Load(Combined(seed, 24));
        var pipeline = program.GetType("P")!;
        var fill = program.GetType("Host")!.GetMethod("Fill")!;
        foreach (var rows in (int[])[0, 1, 7, 100, 3000])
        {
            var input = fill.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            Agreement.Check(pipeline, expected, rows);
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"seed {seed}, {rows} rows, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"seed {seed}, {rows} rows, {device.Name}");
            }
        }
    }

    internal static string Combined(int seed, int facts)
    {
        var random = new Random(seed);
        var (declared, rules, outputs) = (new System.Text.StringBuilder(), new System.Text.StringBuilder(), new List<string>());
        T Any<T>(params T[] of) => of[random.Next(of.Length)];
        for (var f = 0; f < facts; f++)
        {
            var combine = Any("Any", "Min", "Max", "Sum", "Only");

            // A key: the row itself, a row that it refers to, or a number. Values of a fact that takes only one follow from the key.
            var (type, key) = Any(("Ref<Use>", "u"), ("Ref<Def>", "u.Def"), ("int", "u.Key"));
            var (other, second) = Any(("Ref<Use>", "u"), ("Ref<Def>", "u.Def"), ("int", "u.Key"), ("Ref<Block>", "u.Def.Block"));
            var (kind, value) = combine switch
            {
                "Sum" => ("long", "u.Key + 1L"),
                "Only" => type == "Ref<Use>" ? (other, second) : type == "int" ? ("int", "u.Key * 3") : ("Ref<Block>", "u.Def.Block"),
                _ => (other, second),
            };
            var hasTwoKeys = random.Next(3) == 0;
            var (third, more) = type == "Ref<Def>" ? Any(("Ref<Block>", "u.Def.Block"), ("int", "u.Key")) : ("int", "u.Key");
            var columns = new List<(string Type, string Value)> { (type, key) };
            if (combine == "Any") columns.Add((other, second));
            else
            {
                if (hasTwoKeys) columns.Add((third, more));
                columns.Add((kind, value));
            }

            declared.AppendLine($"[Fact(Combine.{combine})] public readonly partial record struct F{f}({string.Join(", ", columns.Select((c, i) => $"{c.Type} C{i}"))});");
            outputs.Add($"typeof(F{f})");
            var made = string.Join(", ", columns.Select(c => c.Value));
            for (var maker = random.Next(3) == 0 ? 2 : 1; maker > 0; maker--)
            {
                var from = random.Next(6) switch
                {
                    0 => "from u in uses.Rows where u.Flag",
                    1 => "from u in (from x in uses.Rows orderby x.Key, x select x).Number().Select(n => n.Row)",
                    2 => "from u in (from x in uses.Rows orderby x descending select x).Number().Select(n => n.Row)",
                    3 => "from u in uses.Rows join d in defs.Rows on u.Def equals d",
                    _ => "from u in uses.Rows",
                };
                if (from.Contains(".Select(n")) from = from.Replace("from u in (", "from p in (").Replace(").Number().Select(n => n.Row)", ").Number()") + " let u = p.Row";
                rules.AppendLine($"[Rule] static Facts<F{f}> R{f}_{maker}(Table<Use> uses, Table<Def> defs) => {from} select new F{f}({made});");
            }
        }

        return $$"""
            [Table] public readonly partial record struct Block(int Key);
            [Table] public readonly partial record struct Def(Ref<Block> Block, int Key);
            [Table] public readonly partial record struct Use(Ref<Def> Def, int Key, bool Flag);
            {{declared}}
            [Stage(Reads = [typeof(Block), typeof(Def), typeof(Use)])]
            public static class Rules
            {
            {{rules}}
            }

            [Pipeline(Inputs = [typeof(Block), typeof(Def), typeof(Use)], Stages = [typeof(Rules)], Outputs = [{{string.Join(", ", outputs)}}])]
            public static partial class P;

            public static class Host
            {
                public static P.Input Fill(int rows)
                {
                    var input = new P.Input();
                    var blocks = new Ref<Block>[rows / 4 + 1];
                    for (var i = 0; i < blocks.Length; i++) blocks[i] = input.Block.Add(new(i));
                    var defs = new Ref<Def>[rows / 3 + 1];
                    for (var i = 0; i < defs.Length; i++) defs[i] = input.Def.Add(new(blocks[i * 7 % blocks.Length], i));
                    for (var i = 0; i < rows; i++) input.Use.Add(new(defs[i * 13 % defs.Length], i * 31 % 17 - 8, i % 4 != 1));
                    return input;
                }
            }
            """;
    }

    /// <summary>A solution that keeps no table of facts says nothing of those that the rules had.</summary>
    [Fact]
    public void A_solution_without_facts_claims_nothing()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(int Key);
            [Fact(Combine.Any)] public readonly partial record struct Keyed(Ref<N> N, int Key);
            [Stage(Reads = [typeof(N)])]
            public static class Rules
            {
                [Rule] static Facts<Keyed> Keys(Table<N> ns) => from n in ns.Rows select new Keyed(n, n.Key);
                [Rule] static Bytes Written(Table<Keyed> all) => (from one in all orderby one.N, one.Key select one).WriteBytes(one => Write.Unsigned((ulong)one.Key));
            }
            [Pipeline(Inputs = [typeof(N), typeof(byte)], Stages = [typeof(Rules)], Outputs = [])]
            public static partial class P;
            """);
        var plan = PlanText.Read<Pipeline>((string)program.GetType("P")!.GetProperty("Plan")!.GetValue(null)!);
        Assert.NotEmpty(plan.Contents.Knows);
        var solved = Canopy.Compiler.Solving.Solver.Solve(plan);
        Assert.Equal(solved.Contents.Tables.OfType<FactTable>().Any(), solved.Contents.Knows.Count > 0);
    }

    [Fact]
    [Trait("Takes", "Long")]
    public void Every_claim_holds_and_every_device_gives_the_same()
    {
        var pipeline = Program.Value.GetType("P")!;
        var fill = Program.Value.GetType("Host")!.GetMethod("Fill")!;
        foreach (var rows in (int[])[0, 1, 2, 100, 3000, 70_000])
        {
            var input = fill.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            if (rows <= 3000) Agreement.Check(pipeline, expected, rows);
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{rows} rows, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}");
            }
        }
    }

    [Fact]
    public void What_is_in_order_already_is_not_sorted()
    {
        var property = Program.Value.GetType("P")!.GetProperty("Solution", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var schedule = ((Func<ParallelProgram>)property.GetValue(null)!)().CudaSchedule;

        // Backwards, Twice, Used, Met and Count are sorted. The others are what their rules make.
        // Keyed, Kept and MaybeOf are what their pass makes, and are not sorted. Of the sorts that are left, those of Backwards, Used and Count
        // go by the first column alone, as the others follow from it, and so does one of the repeat's.
        // One more is no fact's: a tree puts its rows in the order of their parents, if it has to be solved from the leaves up in rounds.
        var sorts = schedule.Commands.OfType<Sort>().Select(c => c.Words.Length).ToList();
        Assert.Equal(13, sorts.Count);
        Assert.Equal(7, sorts.Count(words => words == 1));
    }
}
