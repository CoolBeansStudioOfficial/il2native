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
        // A fact that grows.
        [Fact(Combine.Any)] public readonly partial record struct Grown(Ref<Def> Def, int Steps);

        // Each group once, in the order of its keys, whether the keys are rows or values, one or several.
        [Fact(Combine.Only)] public readonly partial record struct PerKey(int Key, long Sum);
        [Fact(Combine.Only)] public readonly partial record struct PerPair(Ref<Def> Def, int Key, long Sum);
        // Pairs of a join, each once: several rows of one definition give several of the other side, and no device need meet those in order.
        [Fact(Combine.Any)] public readonly partial record struct Pairs(Ref<Use> Use, Ref<Use> Other);
        // Not by the first column.
        [Fact(Combine.Any)] public readonly partial record struct Turned(long Sum, int Key);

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
            [Rule] static Facts<Pairs> SameDef(Table<Use> uses) => from u in uses.Rows join o in uses.Rows on u.Def equals o.Def select new Pairs(u, o);
            [Rule] static Facts<PerKey> SumOfKey(Table<Use> uses) => from u in uses.Rows group u by u.Key into g select new PerKey(g.Key, g.Sum(x => (long)x.Def.Key));
            [Rule] static Facts<PerPair> SumOfPair(Table<Use> uses) => from u in uses.Rows group u by new { u.Def, u.Key } into g where g.Count() > 1 select new PerPair(g.Key.Def, g.Key.Key, g.Sum(x => 1L));
            [Rule] static Facts<Turned> SumFirst(Table<Use> uses) => from u in uses.Rows group u by u.Key into g select new Turned(g.Sum(x => (long)x.Def.Key), g.Key);
            [Rule] static Facts<Maybes> Whether(Table<Use> uses) => from u in uses.Rows select new Maybes(u.Maybe, u);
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
            Inputs = [typeof(Block), typeof(Def), typeof(Use)], Stages = [typeof(Rules), typeof(Growing)],
            Outputs = [typeof(Keyed), typeof(Kept), typeof(MaybeOf), typeof(Backwards), typeof(Twice), typeof(Used), typeof(Met), typeof(Count), typeof(Maybes), typeof(Grown), typeof(PerKey), typeof(PerPair), typeof(Turned), typeof(Pairs)])]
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
            "Keyed AtMostOnce 0", "Keyed Sorted 0", "Keyed Complete 0",
            "Kept AtMostOnce 0", "Kept Sorted 0",
            "MaybeOf AtMostOnce 0", "MaybeOf Sorted 0", "MaybeOf Complete 0",
            "Maybes AtMostOnce 1", "Maybes Sorted 1", "Maybes Complete 1",
            "Used Unique 0",
            "Pairs AtMostOnce 0,1",
            "PerKey AtMostOnce 0", "PerKey Sorted 0",
            "PerPair AtMostOnce 0,1", "PerPair Sorted 0,1",
        }.Order(StringComparer.Ordinal),
        Claims(Plan).Order(StringComparer.Ordinal));

    [Fact]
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
        var sorts = schedule.Commands.OfType<Sort>().Select(c => c.Words.Length).ToList();
        Assert.Equal(12, sorts.Count);
        Assert.Equal(6, sorts.Count(words => words == 1));
    }
}
