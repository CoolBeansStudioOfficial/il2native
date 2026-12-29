using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;
using Canopy.Cpu;

namespace CanopyTests;

/// <summary>Lists that are put in order and then met, against what sets say they have in common.</summary>
public class MeetingTests
{
    [Fact]
    public void A_circle_meets_its_lists_on_processors_alone()
    {
        const string Source = """
            [Table] public readonly partial record struct Link(int From, int To);
            [Fact(Combine.Sum)] public readonly partial record struct Per(int A, long N);
            static class Rules
            {
                [Rule]
                static Facts<Per> Found(Table<Link> ab, Table<Link> bc, Table<Link> ac) =>
                    from x in ab
                    join y in bc on x.To equals y.From
                    join z in ac on new { A = x.From, C = y.To } equals new { A = z.From, C = z.To }
                    select new Per(x.From, 1);
            }
            [Stage(Reads = [typeof(Link)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(Link)], Stages = [typeof(S)], Outputs = [typeof(Per)])] public static partial class Triangles;
            """;
        var plan = PlanText.Read<Pipeline>((string)Build.Load(Source).GetType("Triangles")!.GetProperty("Plan")!.GetValue(null)!);
        var solved = Solver.Solve(plan, out var forCards);
        static int Met(Pipeline plan) => plan.Contents.Stages[0].Steps.OfType<RunRule>().SelectMany(r => Nodes.All(r.Rule)).OfType<Join>().Count(j => j.Meets);
        Assert.Equal(1, Met(solved));
        Assert.Equal(0, Met(forCards!));
    }

    /// <summary>No two rows share a key, and the keys are far apart. Other lookups have such rows in one table, which has no order, and lists that are met need theirs.</summary>
    [Theory, InlineData(1), InlineData(40), InlineData(5_000)]
    public void A_circle_meets_lists_of_one_row(int rows)
    {
        var host = Build.Load("""
            using System.Collections.Generic;
            using System.Linq;

            [Table] public readonly partial record struct Ab(int A, int B);
            [Table] public readonly partial record struct Bc(int B, int C);
            [Table] public readonly partial record struct Cd(int C, int D);
            [Table] public readonly partial record struct Ad(int A, int D);
            [Fact(Combine.Sum)] public readonly partial record struct Per(int A, long N);
            [Stage(Reads = [typeof(Ab), typeof(Bc), typeof(Cd), typeof(Ad)])]
            public static class S
            {
                [Rule]
                static Facts<Per> Found(Table<Ab> ab, Table<Bc> bc, Table<Cd> cd, Table<Ad> ad) =>
                    from x in ab
                    join y in bc on x.B equals y.B
                    join z in cd on y.C equals z.C
                    join w in ad on new { x.A, z.D } equals new { w.A, w.D }
                    select new Per(x.A, 1);
            }
            [Pipeline(Inputs = [typeof(Ab), typeof(Bc), typeof(Cd), typeof(Ad)], Stages = [typeof(S)], Outputs = [typeof(Per)])] public static partial class Circle;

            public static class Host
            {
                public static (string, string) Of(int rows, Device device)
                {
                    static int Key(int i) => i * 78_121 - 1_000_000;
                    var (random, input) = (new System.Random(rows), new Circle.Input());
                    int[] b = [.. Enumerable.Range(0, rows)], c = [.. b], d = [.. b], order = [.. b];
                    random.Shuffle(b);
                    random.Shuffle(c);
                    random.Shuffle(d);
                    random.Shuffle(order);
                    var expected = new List<int>();
                    foreach (var i in order)
                    {
                        // Two of three circles close.
                        var end = d[c[b[i]]];
                        var last = i % 3 < 2 ? end : (end + 1) % rows;
                        if (last == end) expected.Add(Key(i));
                        input.Ab.Add(new(Key(i), Key(b[i])));
                        input.Bc.Add(new(Key(i), Key(c[i])));
                        input.Cd.Add(new(Key(i), Key(d[i])));
                        input.Ad.Add(new(Key(i), Key(last)));
                    }

                    var options = new RunOptions();
                    while (true)
                    {
                        var result = Circle.Run(input, device, options);
                        if (result.Status == RunStatus.Done) return (string.Join(",", expected.Order().Select(a => $"{a} 1")), string.Join(",", result.Output!.Per.OrderBy(p => p.A).Select(p => $"{p.A} {p.N}")));
                        if (result.Next is null) return ("", $"{result.Status} {result.Problem}");
                        options = result.Next;
                    }
                }
            }
            """).GetType("Host")!;
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel])
        {
            var (expected, given) = ((string, string))host.GetMethod("Of")!.Invoke(null, [rows, device])!;
            Assert.True(expected == given, $"{device.Name}: {given[..Math.Min(300, given.Length)]}, expected {expected[..Math.Min(300, expected.Length)]}");
        }
    }

    [Fact]
    public void Lists_that_stay_while_one_changes_are_counted_right()
    {
        for (var seed = 0; seed < 600; seed++)
        {
            var random = new Random(seed);
            var (sides, values) = (random.Next(2, 5), random.Next(4) == 0 ? 3_000_000 : random.Next(1, 80));
            var columns = Enumerable.Range(0, sides).Select(_ => Enumerable.Range(0, random.Next(1, 200)).Select(_ => random.Next(values)).Order().ToArray()).ToArray();
            var (meeting, keeping) = (new Meeting(sides), new Meeting(sides));
            var lists = new (int From, int To)[sides];
            for (var turn = 0; turn < 40; turn++)
            {
                // Mostly one list changes and often none or several.
                var changing = random.Next(8) == 0 ? -1 : random.Next(4) == 0 ? random.Next(sides) : sides - 1;
                for (var side = 0; side < sides; side++)
                {
                    if (turn == 0 || changing == -1 && random.Next(2) == 0 || side == changing)
                    {
                        var from = random.Next(columns[side].Length);
                        lists[side] = (from, random.Next(from, columns[side].Length + 1));
                    }

                    meeting.Side(side, columns[side], lists[side].From, lists[side].To);
                }

                var common = Enumerable.Range(0, sides)
                    .Select(side => columns[side][lists[side].From..lists[side].To].GroupBy(v => v).ToDictionary(g => g.Key, g => (long)g.Count()))
                    .Aggregate((one, other) => one.Where(o => other.ContainsKey(o.Key)).ToDictionary(o => o.Key, o => o.Value * other[o.Key]));
                Assert.Equal(common.Values.Sum(), meeting.Count());

                // The same where all lists but the last are given once for several of the last one.
                if (turn == 0 || changing != sides - 1)
                    for (var side = 0; side < sides - 1; side++) keeping.Keep(side, columns[side], lists[side].From, lists[side].To);
                Assert.Equal(common.Values.Sum(), keeping.Look(sides - 1, columns[sides - 1], lists[sides - 1].From, lists[sides - 1].To));
            }
        }
    }

    /// <summary>A row gives the lists that stay each time, mostly those of the row before, and what changes is often a list that was looked up already.</summary>
    [Fact]
    public void Lists_that_are_looked_up_again_are_counted_right()
    {
        for (var seed = 0; seed < 400; seed++)
        {
            var random = new Random(seed);
            var (sides, values) = (random.Next(2, 4), random.Next(5, 300));
            var columns = Enumerable.Range(0, sides).Select(_ => Enumerable.Range(0, random.Next(20, 400)).Select(_ => random.Next(values)).Order().ToArray()).ToArray();
            (int From, int To) One(int side) => random.Next(columns[side].Length) is var from ? (from, random.Next(from, columns[side].Length + 1)) : default;
            var (kept, looked) = (Enumerable.Range(0, sides - 1).Select(One).ToArray(), Enumerable.Range(0, 6).Select(_ => One(sides - 1)).ToArray());
            var meeting = new Meeting(sides);
            for (var row = 0; row < 60; row++)
            {
                if (random.Next(5) == 0 && random.Next(sides - 1) is var changing) kept[changing] = One(changing);
                for (var side = 0; side < sides - 1; side++) meeting.Keep(side, columns[side], kept[side].From, kept[side].To);
                for (var look = 0; look < 4; look++)
                {
                    var (from, to) = looked[random.Next(looked.Length)];
                    var expected = columns[^1][from..to].Sum(v => Enumerable.Range(0, sides - 1).Aggregate(1L, (all, side) => all * columns[side][kept[side].From..kept[side].To].Count(o => o == v)));
                    Assert.Equal(expected, meeting.Look(sides - 1, columns[^1], from, to));
                }
            }
        }
    }

    [Fact]
    public void Two_lists_are_counted_however_long_their_runs()
    {
        for (var seed = 0; seed < 4000; seed++)
        {
            var random = new Random(seed);
            var values = random.Next(1, 200);
            var (one, other) = (Run(random, values), Run(random, values));
            var meeting = new Meeting(2);
            meeting.Side(0, one, 0, one.Length);
            meeting.Side(1, other, 0, other.Length);
            var theirs = other.GroupBy(v => v).ToDictionary(g => g.Key, g => (long)g.Count());
            Assert.Equal(one.Sum(v => theirs.GetValueOrDefault(v)), meeting.Count());
        }

        // More pairs than 32 bits hold, from a value that is in one list so often and in the other often enough.
        var (often, also) = (Enumerable.Repeat(5, 100_000).ToArray(), Enumerable.Repeat(5, 30_000).ToArray());
        var kept = new Meeting(2);
        kept.Keep(0, often, 0, often.Length);
        Assert.Equal(3_000_000_000, kept.Look(1, also, 0, also.Length));

        static int[] Run(Random random, int values) => [.. Enumerable.Range(0, random.Next(random.Next(2) == 0 ? 40 : 600)).Select(_ => random.Next(values)).Order()];
    }

    [Fact]
    public void Lists_are_put_in_order_and_met()
    {
        var workers = new Workers(4, 16);
        for (var seed = 0; seed < 40; seed++)
        {
            var random = new Random(seed);
            var (sides, keys, most) = (random.Next(2, 6), random.Next(1, 30), random.Next(1, 200));
            var lists = new (int[] Starts, int[] Members, int[] Values, int[] Key, int[] Order)[sides];
            for (var side = 0; side < sides; side++)
            {
                var rows = random.Next(0, 600);
                var key = Enumerable.Range(0, rows).Select(_ => random.Next(keys) - 1).ToArray();
                var order = Enumerable.Range(0, rows).Select(_ => random.Next(3) == 0 ? -1 - random.Next(most) : random.Next(most)).ToArray();

                // Several keys share a list, which has the word of its key with each row.
                const int Places = 5;
                var starts = new int[Places + 1];
                var members = new List<int>();
                for (var place = 0; place < Places; place++)
                {
                    starts[place] = members.Count / 2;
                    for (var row = 0; row < rows; row++)
                        if ((key[row] + 1) % Places == place) members.AddRange([key[row], row]);
                }

                starts[Places] = rows;
                var (held, values) = (members.ToArray(), new int[rows]);
                Arranging.Arrange(starts, Places, held, 2, 1, order, values, workers);
                lists[side] = (starts, held, values, key, order);
            }

            var index = new KeyIndex(0, 0, 0, 5, 2);
            var meeting = new Meeting(sides);
            for (var wanted = -1; wanted < keys; wanted++)
            {
                for (var side = 0; side < sides; side++)
                {
                    var (starts, members, values, _, _) = lists[side];
                    var place = (wanted + 1) % 5;
                    var (from, to) = (starts[place], starts[place + 1]);
                    meeting.Side(side, values, index.First(members, from, to, wanted), index.After(members, from, to, wanted));
                }

                var tuples = Enumerable.Range(0, sides)
                    .Select(side => Enumerable.Range(0, lists[side].Key.Length).Where(row => lists[side].Key[row] == wanted).GroupBy(row => (uint)lists[side].Order[row]).ToDictionary(g => g.Key, g => (long)g.Count()))
                    .Aggregate((one, other) => one.Where(o => other.ContainsKey(o.Key)).ToDictionary(o => o.Key, o => o.Value * other[o.Key]));
                Assert.Equal(tuples.Values.Sum(), meeting.Count());
                for (var side = 0; side < sides; side++)
                {
                    var (starts, members, values, _, _) = lists[side];
                    var place = (wanted + 1) % 5;
                    meeting.Side(side, values, index.First(members, starts[place], starts[place + 1], wanted), index.After(members, starts[place], starts[place + 1], wanted));
                }

                var found = new List<uint>();
                while (meeting.Next())
                {
                    var value = (uint)lists[0].Values[meeting.From(0)];
                    found.Add(value);
                    for (var side = 0; side < sides; side++)
                    {
                        var (_, members, _, key, order) = lists[side];
                        var rows = Enumerable.Range(meeting.From(side), meeting.To(side) - meeting.From(side)).Select(t => members[2 * t + 1]).Order().ToList();
                        Assert.Equal(Enumerable.Range(0, key.Length).Where(row => key[row] == wanted && (uint)order[row] == value), rows);
                    }
                }

                var common = Enumerable.Range(0, sides)
                    .Select(side => Enumerable.Range(0, lists[side].Key.Length).Where(row => lists[side].Key[row] == wanted).Select(row => (uint)lists[side].Order[row]))
                    .Aggregate((one, other) => one.Intersect(other));
                Assert.Equal(common.Order(), found);
            }
        }
    }
}
