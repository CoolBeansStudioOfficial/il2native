using System.Reflection;
using Canopy;
using Canopy.Parallel;

namespace CanopyTests;

/// <summary>
/// A fact of a row that the rules make at most once for each needs no combining: its values are scattered to the places of the rows. If they
/// make one for each row, no row is left out either. Where two can meet, they are combined as before, and two values are still a defect.
/// </summary>
public class ScatterTests
{
    const string Source = """
        [Table] public readonly partial record struct R(int Key, long Wide, bool Flag, int Tag, Ref<R>? Next);

        [Fact(Combine.Only)] public readonly partial record struct All(Ref<R> Row, long Wide);
        [Fact(Combine.Only)] public readonly partial record struct Flags(Ref<R> Row, bool Is);
        [Fact(Combine.Only)] public readonly partial record struct Falling(Ref<R> Row, int Position);
        [Fact(Combine.Only)] public readonly partial record struct Some(Ref<R> Row, int Position);
        [Fact(Combine.Min)] public readonly partial record struct Least(Ref<R> Row, int Position);
        [Fact(Combine.Sum)] public readonly partial record struct Added(Ref<R> Row, long Position);
        [Fact(Combine.Only)] public readonly partial record struct Halves(Ref<R> Row, int Position);
        [Fact(Combine.Any)] public readonly partial record struct Seen(Ref<R> Row);
        [Fact(Combine.Only)] public readonly partial record struct Linked(Ref<R> Row, int Position);
        [Fact(Combine.Only)] public readonly partial record struct Known(Ref<R> Row, int Position);
        [Fact(Combine.Only)] public readonly partial record struct Running(Ref<R> Row, long Before);
        [Fact(Combine.Only)] public readonly partial record struct InOrder(Ref<R> Row, int Position);
        [Fact(Combine.Only)] public readonly partial record struct Again(Ref<R> Row, int Position);
        [Fact(Combine.Only)] public readonly partial record struct Looked(Ref<R> Row, long Sum);

        [Stage(Reads = [typeof(R)])]
        public static class Rules
        {
            [Rule] static Facts<All> Every(Table<R> rs) => from p in (from r in rs.Rows orderby r.Key, r select r).Number() select new All(p.Row, p.Row.Wide * 3 + p.Position);
            // A value that the input keeps in a byte is read in the order of the sort.
            [Rule] static Facts<Flags> Bytes(Table<R> rs) => from p in (from r in rs.Rows orderby r.Key, r select r).Number() select new Flags(p.Row, p.Row.Flag);
            [Rule] static Facts<Falling> Downwards(Table<R> rs) => from p in (from r in rs.Rows orderby r.Key descending, r descending select r).Number() select new Falling(p.Row, p.Position);
            [Rule] static Facts<Some> Flagged(Table<R> rs) => from p in (from r in rs.Rows where r.Flag orderby r.Key, r select r).Number() select new Some(p.Row, p.Position);
            [Rule] static Facts<Least> Smallest(Table<R> rs) => from p in (from r in rs.Rows orderby r.Wide, r select r).Number() select new Least(p.Row, p.Position);
            [Rule] static Facts<Added> Summed(Table<R> rs) => from p in (from r in rs.Rows orderby r.Key, r select r).Number() select new Added(p.Row, p.Position);
            [Rule] static Facts<Halves> First(Table<R> rs) => from p in (from r in rs.Rows where r.Flag orderby r.Key, r select r).Number() select new Halves(p.Row, p.Position);
            [Rule] static Facts<Halves> Second(Table<R> rs) => from p in (from r in rs.Rows where !r.Flag orderby r.Key, r select r).Number() select new Halves(p.Row, p.Position);
            // Every other way to make fewer rows than the table has: references and facts that are not there, and tests of what was numbered.
            [Rule] static Facts<Linked> Links(Table<R> rs) => from p in (from r in rs.Rows from n in r.Next orderby r.Key descending, r select r).Number() select new Linked(p.Row, p.Position);
            [Rule] static Facts<Known> Found(Table<R> rs) => from p in (from r in rs.Rows from some in r.Some orderby r.Key, r select r).Number() select new Known(p.Row, p.Position);
            [Rule] static Facts<Running> Even(Table<R> rs) => from p in (from r in rs.Rows orderby r.Key, r select r).RunningTotal(r => 1) where p.Before % 2 == 0 select new Running(p.Row, p.Before);

            // Rows that come in their order are the table already, also when they were in another one before.
            [Rule] static Facts<InOrder> Ordered(Table<R> rs) => from p in (from r in rs.Rows where r.Flag orderby r select r).Number() select new InOrder(p.Row, p.Position);
            [Rule] static Facts<Again> Back(Table<R> rs) =>
                from p in (from q in (from r in rs.Rows orderby r.Key, r select r).Number() orderby q.Row select q.Row).Number() select new Again(p.Row, p.Position);

            // Rules find the rows of what was scattered.
            [Rule] static Facts<Looked> Ask(Table<R> rs) =>
                from r in rs.Rows
                from falling in r.Falling
                from some in r.Some
                from kept in r.InOrder
                from all in r.All
                select new Looked(r, falling + 1000L * some + 1000000L * kept + all);

            [Rule] static Facts<Seen> Look(Table<R> rs) => from p in (from r in rs.Rows orderby r.Key, r select r).Number() where p.Position % 3 == 0 select new Seen(p.Row);
        }

        [Pipeline(Inputs = [typeof(R)], Stages = [typeof(Rules)], Outputs = [typeof(All), typeof(Flags), typeof(Falling), typeof(Some), typeof(Least), typeof(Added), typeof(Halves), typeof(Seen), typeof(Linked), typeof(Known), typeof(Running), typeof(InOrder), typeof(Again), typeof(Looked)])]
        public static partial class P;

        public static class Fill
        {
            public static P.Input Of(int rows)
            {
                var input = new P.Input();
                Ref<R>? last = null;
                for (var i = 0; i < rows; i++) last = input.R.Add(new(i * 7919 % 13 - 6, (i * 31 % 11 - 5) * 5000000000L, i % 5 != 0, i, i % 3 == 0 ? last : null));
                return input;
            }
        }
        """;

    static readonly Lazy<Assembly> Program = new(() => Build.Load(Source));
    

    [Fact]
    public void Scattered_facts_are_the_same_on_every_device()
    {
        var pipeline = Program.Value.GetType("P")!;
        var fill = Program.Value.GetType("Fill")!.GetMethod("Of")!;
        foreach (var rows in (int[])[0, 1, 2, 100, 3000, 70_000])
        {
            var input = fill.Invoke(null, [rows])!;
            var expected = Agreement.Run(pipeline, input, rows <= 100 ? Device.Scalar : Devices.Parallel.First());
            foreach (var device in Devices.For(rows))
            {
                Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{rows} rows, {device.Name}");
                Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, {device.Name}");
            }
        }
    }

    /// <summary>Which row is at which position is what the sort gives. It is not copied before each position goes to the place of its row.</summary>
    [Theory]
    [InlineData("int", "", new[] { int.MinValue }, null)]
    [InlineData("int", " descending", new[] { int.MaxValue }, null)]
    [InlineData("uint", "", new[] { 0 }, null)]
    [InlineData("long", "", new[] { int.MinValue, 0 }, new[] { 2, 1 })]
    [InlineData("ulong", " descending", new[] { -1, -1 }, new[] { 2, 1 })]
    public void Ranks_go_to_their_places_from_the_order_itself(string type, string direction, int[] turns, int[]? halves)
    {
        var program = Build.Load($$"""
            [Table] public readonly partial record struct N({{type}} K);
            [Fact(Combine.Only)] public readonly partial record struct Rank(Ref<N> Row, int Position);
            [Stage(Reads = [typeof(N)])]
            public static class Ranking
            {
                [Rule] static Facts<Rank> All(Table<N> ns) => from p in (from n in ns.Rows orderby n.K{{direction}}, n select n).Number() select new Rank(p.Row, p.Position);
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Ranking)], Outputs = [typeof(Rank)])] public static partial class Ranks;
            """);
        var solution = program.GetType("Ranks")!.GetProperty("Solution", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
        var solved = ((Func<ParallelProgram>)solution.GetValue(null)!)();
        foreach (var schedule in (Schedule[])[solved.CpuSchedule, solved.CudaSchedule, solved.WebGpuSchedule])
        {
            // Nor are the numbers that rows are sorted by. Which bits are turned around in them is said, and which half of the column they are.
            var sort = Assert.Single(schedule.Commands.OfType<Sort>());
            Assert.Empty(schedule.Commands.OfType<Apply>());
            Assert.Equal(turns.Select(_ => schedule.Inputs.Single().Columns.Single()), sort.Words);
            Assert.Equal(turns, sort.Turns);
            Assert.Equal(halves, sort.Halves);
            var order = sort.Order;
            Assert.Contains(schedule.Commands.OfType<Scatter>(), s => s.At == order && s.Value == Schedule.RowNumber);

            // Which row each fact is about is its own number. No card makes that, and the host writes it.
            Assert.Equal([(schedule.Facts.Single().Columns[0], false)], schedule.Numbers.Select(n => (n.Key, n.Value)));
        }
    }

    [Fact]
    public void Two_values_where_heldcan_meet_are_still_a_defect()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct N(int K);
            [Table] public readonly partial record struct M(Ref<N> Of, int V);
            [Fact(Combine.Only)] public readonly partial record struct One(Ref<N> Row, int V);
            [Fact(Combine.Only)] public readonly partial record struct Two(Ref<N> Row, int V);
            [Stage(Reads = [typeof(N), typeof(M)])]
            public static class Joining
            {
                [Rule] static Facts<One> Joined(Table<N> ns, Table<M> ms) => from n in ns.Rows join m in ms.Rows on n equals m.Of select new One(n, m.V);
            }
            [Stage(Reads = [typeof(N)])]
            public static class Making
            {
                [Rule] static Facts<Two> First(Table<N> ns) => from p in (from n in ns.Rows orderby n.K, n select n).Number() select new Two(p.Row, p.Position);
                [Rule] static Facts<Two> Second(Table<N> ns) => from p in (from n in ns.Rows where n.K > 0 orderby n.K descending, n select n).Number() select new Two(p.Row, p.Position);
            }
            [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(Joining)], Outputs = [typeof(One)])] public static partial class Join;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Making)], Outputs = [typeof(Two)])] public static partial class Make;
            public static class Host
            {
                public static Join.Input Joined(int rows, bool isTwice)
                {
                    var input = new Join.Input();
                    var held = new Ref<N>[rows];
                    for (var i = 0; i < rows; i++) held[i] = input.N.Add(new(0));
                    for (var i = 0; i < rows; i++) input.M.Add(new(held[i], i));
                    if (isTwice) input.M.Add(new(held[rows / 2], -1));
                    return input;
                }

                public static Make.Input Made(int rows, bool isTwice)
                {
                    var input = new Make.Input();
                    for (var i = 0; i < rows; i++) input.N.Add(new(isTwice && i % 7 == 3 ? i : 0));
                    return input;
                }
            }
            """);
        foreach (var (name, make) in ((string, string)[])[("Join", "Joined"), ("Make", "Made")])
        {
            var pipeline = program.GetType(name)!;
            var of = program.GetType("Host")!.GetMethod(make)!;
            foreach (var rows in (int[])[8, 3000])
                foreach (var device in Devices.For(rows))
                {
                    Assert.Equal(RunStatus.Done, Agreement.TryRun(pipeline, of.Invoke(null, [rows, false])!, device).Status);
                    var (_, status, problem) = Agreement.TryRun(pipeline, of.Invoke(null, [rows, true])!, device);
                    Assert.True(status == RunStatus.Defect, $"{name}, {rows} rows, {device.Name}: {status} {problem}");
                }
        }
    }
}
