using System.Reflection;
using Canopy;

namespace CanopyTests;

/// <summary>
/// Groups are found by a table where they are few, and rows whose sort words are all the same stay as they are. Neither may change a
/// result: groups of one to five words, few and many, and words that are the same in every row or only in the rows of one core.
/// </summary>
public class GroupingTests
{
    const string Source = """
        using System.Linq;

        [Table] public readonly partial record struct R(int A, int B, int C, long D, int V, int Tag);

        [Table] public readonly partial record struct Q(int K, int V);

        [Fact(Combine.Sum)] public readonly partial record struct Met(int A, long V);
        [Fact(Combine.Sum)] public readonly partial record struct One(int A, long V);
        [Fact(Combine.Sum)] public readonly partial record struct Four(int A, int B, long D, long V);
        [Fact(Combine.Sum)] public readonly partial record struct Five(int A, int B, int C, long D, long V);
        [Fact(Combine.Max)] public readonly partial record struct Most(int A, int V, int Tag);
        [Fact(Combine.Any)] public readonly partial record struct Seen(int A);
        [Fact(Combine.Any)] public readonly partial record struct SeenTwo(int A, long D);

        [Stage(Reads = [typeof(R), typeof(Q)])]
        public static class Rules
        {
            static Write Line(int tag) => Write.Unsigned((ulong)tag) + Write.Text(",");

            // Keys of one word, hashed: found in one table if no two rows of Q share one, and otherwise by lists.
            [Rule] static Facts<Met> Meet(Table<R> rs, Table<Q> qs) => from r in rs.Rows join q in qs.Rows on r.A equals q.K select new Met(r.B, q.V);
            [Rule] static Facts<One> ByOne(Table<R> rs) => from r in rs.Rows select new One(r.A, r.V);
            [Rule] static Facts<Four> ByFour(Table<R> rs) => from r in rs.Rows select new Four(r.A, r.B, r.D, r.V);
            [Rule] static Facts<Five> ByFive(Table<R> rs) => from r in rs.Rows select new Five(r.A, r.B, r.C, r.D, r.V);
            [Rule] static Facts<Most> Best(Table<R> rs) => from r in rs.Rows select new Most(r.A, r.V, r.Tag);
            [Rule] static Facts<Seen> Distinct(Table<R> rs) => from r in rs.Rows select new Seen(r.A);
            [Rule] static Facts<SeenTwo> DistinctTwo(Table<R> rs) => from r in rs.Rows select new SeenTwo(r.A, r.D);
            [Rule] static Bytes ByC(Table<R> rs) => (from r in rs.Rows orderby r.C, r select r).WriteBytes(r => Line(r.Tag));
        }

        [Pipeline(Inputs = [typeof(R), typeof(Q)], Stages = [typeof(Rules)], Outputs = [typeof(Met), typeof(One), typeof(Four), typeof(Five), typeof(Most), typeof(Seen), typeof(SeenTwo)])]
        public static partial class P;

        public static class Fill
        {
            public static P.Input Of(int rows, int different, int same, int seed)
            {
                var random = new System.Random(seed);
                var input = new P.Input();
                var keys = System.Linq.Enumerable.Range(0, different).Select(_ => random.Next(int.MinValue, int.MaxValue)).ToArray();
                // Minus one, which also marks an empty place, is looked for whether or not Q has it. Q has two of each three keys.
                keys[0] = -1;
                for (var i = 0; i < different; i++)
                    if (i % 3 != 0 || same == 1) input.Q.Add(new(keys[i], i % 10 + 1));
                if (same == 2) input.Q.Add(new(keys[different - 1], 5));
                for (var i = 0; i < rows; i++)
                {
                    // C is one number in every row, or one in each quarter of them, or as different as the others.
                    var c = same == 0 ? 7 : same == 1 ? i / System.Math.Max(rows / 4, 1) : keys[random.Next(different)];
                    var a = keys[random.Next(different)];
                    input.R.Add(new(a, random.Next(3), c, a % 3 * 5000000000L, random.Next(100), i));
                }

                return input;
            }
        }
        """;

    static readonly Lazy<Assembly> Program = new(() => Build.Load(Source));

    [Fact]
    public void Groups_are_those_of_a_plain_loop()
    {
        var pipeline = Program.Value.GetType("P")!;
        var fill = Program.Value.GetType("Fill")!.GetMethod("Of")!;
        var seed = 0;

        // With its lowest bounds the CPU groups by a table what has fewer rows than are sampled to say how many groups there may be.
        var lowest = Canopy.Cpu.CpuBounds.Chosen(new System.Random(0), isLowest: true);
        Device[] devices = [Device.Cores, Device.SingleCore, new Canopy.Cpu.CpuDevice(new(1, int.MaxValue) { Bounds = lowest }), new Canopy.Cpu.CpuDevice(new(4, 1) { Bounds = lowest })];
        foreach (var rows in (int[])[1, 3, 100, 3000, 5000, 100_000])
            foreach (var different in (int[])[1, 7, 1000, 50_000])
                foreach (var same in (int[])[0, 1, 2])
                {
                    var input = fill.Invoke(null, [rows, different, same, ++seed])!;
                    var expected = Agreement.Run(pipeline, input, Device.Scalar);
                    foreach (var device in devices)
                        Agreement.Same(pipeline, expected, Agreement.Run(pipeline, input, device), $"{rows} rows, {different} different, C {same}, {device.Name}");
                }
    }

    /// <summary>
    /// Rows that are only added up are folded in the kernel that makes them: few groups, as many as there are rows, and a few that most rows
    /// are of. The totals are those of one row after another, and a rule says as many rows as it made. Where rows are folded, one command
    /// takes the place of the one that wrote every row and those that grouped them.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(1000)]
    [InlineData(200_000)]
    public void Rows_that_are_only_added_up_are_folded_where_they_are_made(int rows)
    {
        const string Source = """
            [Table] public readonly partial record struct KV(int K, int V);
            [Fact(Combine.Sum)] public readonly partial record struct Total(int K, long V);
            [Fact(Combine.Min)] public readonly partial record struct Least(int K, int V);
            [Fact(Combine.Max)] public readonly partial record struct Most(int K, long V);
            [Fact(Combine.Any)] public readonly partial record struct Seen(int K);
            static class Rules
            {
                [Rule] static Facts<Total> Add(Table<KV> rs) => from r in rs.Rows select new Total(r.K, r.V);
                [Rule] static Facts<Least> Low(Table<KV> rs) => from r in rs.Rows select new Least(r.K, r.V);
                [Rule] static Facts<Most> High(Table<KV> rs) => from r in rs.Rows where r.V > 0 select new Most(r.K, r.V + 3_000_000_000L);
                [Rule] static Facts<Seen> Once(Table<KV> rs) => from r in rs.Rows select new Seen(r.K);
            }
            [Stage(Reads = [typeof(KV)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(KV)], Stages = [typeof(S)], Outputs = [typeof(Total), typeof(Least), typeof(Most), typeof(Seen)])] public static partial class Folded;
            public static class Host
            {
                public static object Fill(int rows, int kind)
                {
                    var random = new Random(rows + kind);
                    var input = new Folded.Input();
                    for (var i = 0; i < rows; i++)
                    {
                        var k = kind switch { 0 => random.Next(5), 1 => i, 3 => i % 20_000, 4 => i % 128, _ => random.Next(10) < 9 ? 7 : random.Next(rows) };
                        input.KV.Add(new(unchecked(k * 40_503), random.Next(-1000, 1000)));
                    }

                    return input;
                }
            }
            """;
        var (compiled, errors) = Build.Compile(Source);
        Assert.Empty(errors);
        var commands = string.Join("\n", compiled.SyntaxTrees.SelectMany(t => t.ToString().Split('\n')).Where(l => l.Contains("Canopy.Parallel.Produce(") || l.Contains("Canopy.Parallel.Apply(")).Select(l => l.Trim()));
        foreach (var written in (string[])["Folds: 1", "Folds: 2", "Folds: 3", "Folds: 4"]) Assert.True(commands.Contains(written), $"{written} is not in\n{commands}");
        var assembly = Build.Load(Source);
        var pipeline = assembly.GetType("Folded")!;
        foreach (var kind in (int[])[0, 1, 2, 3, 4])
        {
            var input = assembly.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [rows, kind])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            // A rule says as many rows as it made, however many of them were put together.
            var made = Rows(expected);
            foreach (var device in (Device[])[Device.SingleCore, Device.Cores])
            {
                Agreement.SameSolved(pipeline, input, expected, device, $"{rows} rows, kind {kind}, {device.Name}");
                foreach (var (rule, count) in Rows(Agreement.Run(pipeline, input, device))) Assert.True(!made.TryGetValue(rule, out var all) || all == count, $"{rule}: {count} rows of {all}");
            }
        }
    }

    // One rule alone is solved: its rows are made by a command that goes along them. It folds them as well, whether a rule leaves some out or not.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(70_000)]
    public void Rows_of_one_rule_that_are_only_added_up_are_folded_along_them(int rows)
    {
        const string Source = """
            using System.Collections.Generic;

            [Table] public readonly partial record struct KV(int K, int V);
            [Fact(Combine.Sum)] public readonly partial record struct Total(int K, long V);
            [Fact(Combine.Min)] public readonly partial record struct Least(int K, int V);
            [Fact(Combine.Any)] public readonly partial record struct Seen(int K);
            [Stage(Reads = [typeof(KV)])] public static class GroupRules
            {
                [Rule] static Facts<Total> Add(Table<KV> rs) => from r in rs.Rows select new Total(r.K, r.V);
            }
            [Stage(Reads = [typeof(KV)])] public static class DistinctRules
            {
                [Rule] static Facts<Seen> Once(Table<KV> rs) => from r in rs.Rows select new Seen(r.K);
            }
            [Stage(Reads = [typeof(KV)])] public static class LeastRules
            {
                [Rule] static Facts<Least> Low(Table<KV> rs) => from r in rs.Rows where r.V > 0 select new Least(r.K, r.V);
            }
            [Pipeline(Inputs = [typeof(KV)], Stages = [typeof(GroupRules)], Outputs = [typeof(Total)])] public static partial class Group;
            [Pipeline(Inputs = [typeof(KV)], Stages = [typeof(DistinctRules)], Outputs = [typeof(Seen)])] public static partial class Distinct;
            [Pipeline(Inputs = [typeof(KV)], Stages = [typeof(LeastRules)], Outputs = [typeof(Least)])] public static partial class Low;
            public static class Host
            {
                static IEnumerable<KV> Rows(int rows, int kind)
                {
                    var random = new Random(rows + kind);
                    for (var i = 0; i < rows; i++)
                    {
                        // Few keys, none twice, mostly one, and each some times: then a core keeps them all, in a table that grows. Keys that
                        // repeat at first and never again, and the other way round: what a core decides on its first rows may turn out wrong. Keys that come
                        // again after more rows than a core has, and in a cycle that a sample at every so many rows would fall in step with.
                        var k = kind switch
                        {
                            0 => random.Next(5), 1 => i, 3 => random.Next(rows / 8 + 1), 4 => i < 6000 ? i % 7 : i, 5 => i < rows / 2 ? i : i % 7, 6 => i % 16_384, 7 => i % 128,
                            _ => random.Next(10) < 9 ? 7 : random.Next(rows),
                        };
                        yield return new(unchecked(k * 40_503), random.Next(-1000, 1000));
                    }
                }

                public static object Grouped(int rows, int kind) { var input = new Group.Input(); foreach (var row in Rows(rows, kind)) input.KV.Add(row); return input; }
                public static object Distinctly(int rows, int kind) { var input = new Distinct.Input(); foreach (var row in Rows(rows, kind)) input.KV.Add(row); return input; }
                public static object Lowest(int rows, int kind) { var input = new Low.Input(); foreach (var row in Rows(rows, kind)) input.KV.Add(row); return input; }
            }
            """;
        var (compiled, errors) = Build.Compile(Source);
        Assert.Empty(errors);
        var text = string.Join("\n", compiled.SyntaxTrees.Select(t => t.ToString()));
        var along = text.Split('\n').Where(l => l.Contains("Canopy.Parallel.Along(")).Select(l => l.Trim()).ToList();
        Assert.Equal(3, along.Count);
        foreach (var folds in (int[])[1, 2, 4])
            Assert.True(along.Any(l => l.Contains($", -1, {folds})")), $"no result folds as {folds} in\n{string.Join("\n", along)}");
        var assembly = Build.Load(Source);
        foreach (var (name, fill) in (( string, string)[])[("Group", "Grouped"), ("Distinct", "Distinctly"), ("Low", "Lowest")])
            foreach (var kind in (int[])[0, 1, 2, 3, 4, 5, 6, 7])
            {
                var pipeline = assembly.GetType(name)!;
                var input = assembly.GetType("Host")!.GetMethod(fill)!.Invoke(null, [rows, kind])!;
                var expected = Agreement.Run(pipeline, input, Device.Scalar);
                var made = Rows(expected);
                foreach (var device in (Device[])[Device.SingleCore, Device.Cores])
                {
                    Agreement.SameSolved(pipeline, input, expected, device, $"{name}, {rows} rows, kind {kind}, {device.Name}");
                    foreach (var (rule, count) in Rows(Agreement.Run(pipeline, input, device))) Assert.True(!made.TryGetValue(rule, out var all) || all == count, $"{rule}: {count} rows of {all}");
                }
            }
    }

    static Dictionary<string, long> Rows(object result) =>
        ((IEnumerable<RuleCost>)result.GetType().GetProperty("Costs")!.GetValue(result)!).GroupBy(c => c.Rule).ToDictionary(g => g.Key, g => g.Sum(c => c.Rows));
}
