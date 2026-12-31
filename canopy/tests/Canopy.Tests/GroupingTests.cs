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

    // Solving changes nothing of one rule alone, so on processors both forms are the same command with one kernel for both: neither can be slower. It folds rows, whether a rule leaves some out or not.
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(70_000)]
    [Trait("Takes", "Long")]
    public void One_rule_alone_is_the_same_in_both_forms_and_folds_its_rows(int rows)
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
        Assert.DoesNotContain("Canopy.Parallel.Along(", text);
        var produces = text.Split('\n').Where(l => l.Contains("Canopy.Parallel.Produce(")).Select(l => l.Trim()).ToList();
        foreach (var folds in (int[])[1, 2, 4]) Assert.Equal(2, produces.Count(l => l.Contains($"Folds: {folds})")));
        Assert.Equal(3, text.Split("static void K0(").Length - 1);
        Assert.Equal(3, text.Split("[ParallelParts.K0]").Length - 1);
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

    const string Runs = """
        using System.Linq;
        using System.Collections.Generic;

        [Table] public readonly partial record struct V(int Run, int Narrow, long Wide);

        [Fact(Combine.Sum)] public readonly partial record struct Total(int Key, long Sum);
        [Fact(Combine.Min)] public readonly partial record struct Least(int Key, long Value);
        [Fact(Combine.Max)] public readonly partial record struct Most(int Key, int Value);
        [Fact(Combine.Sum)] public readonly partial record struct ByRun(int Key, long Sum);
        [Fact(Combine.Min)] public readonly partial record struct LeastOfRun(int Key, int Other, int Value);
        [Fact(Combine.Max)] public readonly partial record struct MostOfRun(int Key, long Value);

        [Stage(Reads = [typeof(V)])]
        public static class Rules
        {
            [Rule] static Facts<Total> Sums(Table<V> vs) => from v in vs.Rows select new Total(0, v.Wide);
            [Rule] static Facts<Least> Smallest(Table<V> vs) => from v in vs.Rows select new Least(3, v.Wide);
            [Rule] static Facts<Most> Largest(Table<V> vs) => from v in vs.Rows select new Most(-1, v.Narrow);
            [Rule] static Facts<ByRun> Run(Table<V> vs) => from v in vs.Rows select new ByRun(v.Run, v.Wide);
            [Rule] static Facts<LeastOfRun> RunLeast(Table<V> vs) => from v in vs.Rows select new LeastOfRun(v.Run, v.Run / 2, v.Narrow);
            [Rule] static Facts<MostOfRun> RunMost(Table<V> vs) => from v in vs.Rows select new MostOfRun(v.Run, v.Wide);
        }

        [Pipeline(Inputs = [typeof(V)], Stages = [typeof(Rules)], Outputs = [typeof(Total), typeof(Least), typeof(Most), typeof(ByRun), typeof(LeastOfRun), typeof(MostOfRun)])]
        public static partial class P;

        public static class Host
        {
            /// <summary>What a plain loop finds, and what the program does, as text.</summary>
            public static (string, string) Of(int rows, int run, Device device)
            {
                var (random, input) = (new System.Random(rows + run), new P.Input());
                var (sums, least, most) = (new System.Collections.Generic.SortedDictionary<int, long>(), new System.Collections.Generic.SortedDictionary<int, int>(), new System.Collections.Generic.SortedDictionary<int, long>());
                var (sum, smallest, largest) = (0L, long.MaxValue, int.MinValue);
                for (var i = 0; i < rows; i++)
                {
                    // Sums wrap, and all kinds of numbers are below zero as well.
                    var (key, narrow, wide) = (i / run, random.Next(int.MinValue, int.MaxValue), random.NextInt64(long.MinValue, long.MaxValue));
                    input.V.Add(new(key, narrow, wide));
                    (sum, smallest, largest) = (unchecked(sum + wide), System.Math.Min(smallest, wide), System.Math.Max(largest, narrow));
                    sums[key] = unchecked(sums.GetValueOrDefault(key) + wide);
                    least[key] = System.Math.Min(least.GetValueOrDefault(key, int.MaxValue), narrow);
                    most[key] = System.Math.Max(most.GetValueOrDefault(key, long.MinValue), wide);
                }

                var expected = rows == 0 ? "|||" : $"{sum}|{smallest}|{largest}|";
                expected += $"{string.Join(",", sums)}|{string.Join(",", least)}|{string.Join(",", most)}";
                var options = new RunOptions();
                for (var tries = 0; ; tries++)
                {
                    var result = P.Run(input, device, options);
                    if (result.Status != RunStatus.Done && tries < 9 && result.Next is { } next)
                    {
                        options = next;
                        continue;
                    }

                    if (result.Status != RunStatus.Done) return (expected, $"{result.Status} {result.Problem}");
                    var o = result.Output!;
                    var given = $"{string.Join(",", o.Total.Select(t => t.Sum))}|{string.Join(",", o.Least.Select(t => t.Value))}|{string.Join(",", o.Most.Select(t => t.Value))}|";
                    given += $"{string.Join(",", o.ByRun.OrderBy(t => t.Key).Select(t => $"[{t.Key}, {t.Sum}]"))}|{string.Join(",", o.LeastOfRun.OrderBy(t => t.Key).Select(t => $"[{t.Key}, {t.Value}]"))}|";
                    return (expected, given + string.Join(",", o.MostOfRun.OrderBy(t => t.Key).Select(t => $"[{t.Key}, {t.Value}]")));
                }
            }
        }
        """;

    /// <summary>One total of all rows, and one for each of many rows that follow each other: a processor puts such rows together without a table.</summary>
    [Theory]
    [InlineData(0, 1), InlineData(1, 1), InlineData(2, 7), InlineData(17, 5), InlineData(4_096, 5_000), InlineData(4_097, 4_096), InlineData(30_000, 5_000), InlineData(30_000, 3), InlineData(200_003, 9_000), InlineData(200_003, 200_003)]
    public void Rows_with_the_same_key_after_each_other_are_put_together(int rows, int run)
    {
        var host = Build.Load(Runs).GetType("Host")!;
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel])
        {
            var (expected, given) = ((string, string))host.GetMethod("Of")!.Invoke(null, [rows, run, device])!;
            Assert.True(expected == given, $"{device.Name}: {given[..Math.Min(300, given.Length)]}, expected {expected[..Math.Min(300, expected.Length)]}");
        }
    }

    const string Totals = """
        using System.Linq;
        using System.Collections.Generic;

        [Table] public readonly partial record struct A(int Key, int Value);
        [Table] public readonly partial record struct B(int Key, int Narrow, long Wide);

        [Fact(Combine.Sum)] public readonly partial record struct All(int Of, long Sum);
        [Fact(Combine.Min)] public readonly partial record struct Least(int Of, uint And, int Value);
        [Fact(Combine.Max)] public readonly partial record struct Most(int Of, long Value);
        [Fact(Combine.Sum)] public readonly partial record struct Counted(int Of, long Rows);
        [Fact(Combine.Sum)] public readonly partial record struct Own(int Key, long Sum);
        [Fact(Combine.Min)] public readonly partial record struct OwnLeast(int Key, uint Small, int Value);

        [Stage(Reads = [typeof(A), typeof(B)])]
        public static class Rules
        {
            [Rule] static Facts<All> Sum(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key select new All(7, y.Wide);
            [Rule] static Facts<Least> Smallest(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key where x.Value > y.Narrow select new Least(-3, 4000000000u, y.Narrow);
            [Rule] static Facts<Most> Largest(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key select new Most(0, y.Wide - x.Value);

            // Two rules give to one row, and one of them goes over no other rows.
            [Rule] static Facts<Counted> Pairs(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key select new Counted(1, 1L);

            // All that a row of A leads to has its key, and other rows have the same.
            [Rule] static Facts<Own> Each(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key select new Own(x.Key, y.Wide);
            [Rule] static Facts<OwnLeast> EachLeast(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key where x.Value > y.Narrow select new OwnLeast(x.Key, (uint)x.Value & 3u, y.Narrow);
            [Rule] static Facts<Counted> Rows(Table<A> xs) => from x in xs.Rows where x.Value < 0 select new Counted(1, 1000L);
        }

        [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(Rules)], Outputs = [typeof(All), typeof(Least), typeof(Most), typeof(Counted), typeof(Own), typeof(OwnLeast)])]
        public static partial class P;

        public static class Host
        {
            static int First(int key) => key;

            /// <summary>What two plain loops find, and what the program does. Every key of B is there so many times.</summary>
            public static (string, string) Of(int rows, int others, int times, Device device)
            {
                var (random, input) = (new System.Random(rows + others), new P.Input());
                var lists = new Dictionary<int, List<(int Narrow, long Wide)>>();
                for (var i = 0; i < others; i++)
                {
                    var (key, narrow, wide) = (i / times * 7919, random.Next(int.MinValue, int.MaxValue), random.NextInt64(long.MinValue / 2, long.MaxValue / 2));
                    input.B.Add(new(First(key), narrow, wide));
                    if (!lists.TryGetValue(key, out var list)) lists.Add(key, list = []);
                    list.Add((narrow, wide));
                }

                var (sum, least, most, counted, met, below) = (0L, int.MaxValue, long.MinValue, 0L, false, false);
                var (own, ownLeast) = (new SortedDictionary<int, long>(), new SortedDictionary<(int, uint), int>());
                for (var i = 0; i < rows; i++)
                {
                    var (key, value) = (random.Next(others + 1) * 7919, random.Next(int.MinValue, int.MaxValue));
                    input.A.Add(new(First(key), value));
                    if (value < 0) counted += 1000;
                    foreach (var (narrow, wide) in lists.GetValueOrDefault(key) ?? [])
                    {
                        (sum, most, met, counted) = (unchecked(sum + wide), System.Math.Max(most, wide - value), true, counted + 1);
                        own[First(key)] = unchecked(own.GetValueOrDefault(First(key)) + wide);
                        if (value > narrow) (least, below) = (System.Math.Min(least, narrow), true);
                        if (value > narrow) ownLeast[(First(key), (uint)value & 3u)] = System.Math.Min(ownLeast.GetValueOrDefault((First(key), (uint)value & 3u), int.MaxValue), narrow);
                    }
                }

                var expected = $"{(met ? $"7 {sum}" : "")}|{(below ? $"-3 4000000000 {least}" : "")}|{(met ? $"0 {most}" : "")}|{(counted != 0 ? $"1 {counted}" : "")}|{string.Join(",", own.Select(o => $"{o.Key} {o.Value}"))}|{string.Join(",", ownLeast.Select(o => $"{o.Key.Item1} {o.Key.Item2} {o.Value}"))}";
                var options = new RunOptions();
                for (var tries = 0; ; tries++)
                {
                    var result = P.Run(input, device, options);
                    if (result.Status != RunStatus.Done && tries < 9 && result.Next is { } next)
                    {
                        options = next;
                        continue;
                    }

                    if (result.Status != RunStatus.Done) return (expected, $"{result.Status} {result.Problem}");
                    var o = result.Output!;
                    return (expected, $"{string.Join(",", o.All.Select(t => $"{t.Of} {t.Sum}"))}|{string.Join(",", o.Least.Select(t => $"{t.Of} {t.And} {t.Value}"))}|{string.Join(",", o.Most.Select(t => $"{t.Of} {t.Value}"))}|{string.Join(",", o.Counted.Select(t => $"{t.Of} {t.Rows}"))}|{string.Join(",", o.Own.OrderBy(t => t.Key).Select(t => $"{t.Key} {t.Sum}"))}|{string.Join(",", o.OwnLeast.OrderBy(t => (t.Key, t.Small)).Select(t => $"{t.Key} {t.Small} {t.Value}"))}");
                }
            }
        }
        """;

    const string Asks = """
        using System.Linq;
        using System.Collections.Generic;

        [Table] public readonly partial record struct A(int Key, int Part, int Value, long Wide);
        [Table] public readonly partial record struct B(int Key, int Part);
        [Fact(Combine.Any)] public readonly partial record struct Finds(Ref<A> Row);
        [Fact(Combine.Any)] public readonly partial record struct FindsPair(Ref<A> Row);
        [Fact(Combine.Sum)] public readonly partial record struct Found(int Of, long Sum);
        [Fact(Combine.Sum)] public readonly partial record struct Missing(int Of, int Sum);
        [Fact(Combine.Max)] public readonly partial record struct Pairs(int Of, long Most);
        [Fact(Combine.Sum)] public readonly partial record struct Every(int Of, uint And, long Sum);
        [Fact(Combine.Min)] public readonly partial record struct Lowest(int Of, long Least);

        [Stage(Reads = [typeof(A), typeof(B)])]
        public static class Rules
        {
            [Rule] static Facts<Finds> Find(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key select new Finds(x);
            [Rule] static Facts<FindsPair> FindPair(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on new { x.Key, x.Part } equals new { y.Key, y.Part } select new FindsPair(x);
            [Rule] static Facts<Found> Add(Table<A> xs) => from x in xs.Rows where x.Finds select new Found(0, x.Wide);
            [Rule] static Facts<Missing> AddOthers(Table<A> xs) => from x in xs.Rows where !x.Finds select new Missing(x.Value & 3, x.Value);
            [Rule] static Facts<Every> AddAll(Table<A> xs) => from x in xs.Rows select new Every(-1, 3000000000u, x.Value);
            [Rule] static Facts<Lowest> Smallest(Table<A> xs) => from x in xs.Rows where x.Value % 3 == 0 select new Lowest(9, x.Wide);
            [Rule] static Facts<Pairs> Largest(Table<A> xs) => from x in xs.Rows where x.FindsPair select new Pairs(x.Value & 1, x.Wide);
        }

        [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(Rules)], Outputs = [typeof(Found), typeof(Missing), typeof(Pairs), typeof(Every), typeof(Lowest)])]
        public static partial class P;

        public static class Host
        {
            public static (string, string) Of(int rows, int others, int times, Device device)
            {
                var (random, input) = (new System.Random(rows + others), new P.Input());
                var (keys, pairs) = (new HashSet<int>(), new HashSet<(int, int)>());
                for (var i = 0; i < others; i++)
                {
                    var (key, part) = (i / times * 7919, i % 3);
                    input.B.Add(new(key, part));
                    keys.Add(key);
                    pairs.Add((key, part));
                }

                var (found, missing, most) = (new SortedDictionary<int, long>(), new SortedDictionary<int, int>(), new SortedDictionary<int, long>());
                var (every, lowest) = (new SortedDictionary<int, long>(), new SortedDictionary<int, long>());
                for (var i = 0; i < rows; i++)
                {
                    var (key, part, value, wide) = (random.Next(2 * (others / times) + 1) * 7919, random.Next(4), random.Next(), random.NextInt64(long.MinValue / 2, long.MaxValue / 2));
                    input.A.Add(new(key, part, value, wide));
                    every[-1] = every.GetValueOrDefault(-1) + value;
                    if (value % 3 == 0) lowest[9] = System.Math.Min(lowest.GetValueOrDefault(9, long.MaxValue), wide);
                    if (keys.Contains(key)) found[0] = unchecked(found.GetValueOrDefault(0) + wide);
                    else missing[value & 3] = unchecked(missing.GetValueOrDefault(value & 3) + value);
                    if (pairs.Contains((key, part))) most[value & 1] = System.Math.Max(most.GetValueOrDefault(value & 1, long.MinValue), wide);
                }

                static string Say<T>(IEnumerable<KeyValuePair<int, T>> all) => string.Join(",", all.OrderBy(a => a.Key).Select(a => $"{a.Key} {a.Value}"));
                var options = new RunOptions();
                while (true)
                {
                    var result = P.Run(input, device, options);
                    if (result.Status != RunStatus.Done && result.Next is null) return ("", $"{result.Status} {result.Problem}");
                    if (result.Status != RunStatus.Done)
                    {
                        options = result.Next;
                        continue;
                    }

                    var o = result.Output!;
                    return ($"{Say(found)}|{Say(missing)}|{Say(most)}|{Say(every)}|{Say(lowest)}",
                        $"{Say(o.Found.Select(f => KeyValuePair.Create(f.Of, f.Sum)))}|{Say(o.Missing.Select(f => KeyValuePair.Create(f.Of, f.Sum)))}|{Say(o.Pairs.Select(f => KeyValuePair.Create(f.Of, f.Most)))}|{Say(o.Every.Where(f => f.And == 3000000000u).Select(f => KeyValuePair.Create(f.Of, f.Sum)))}|{Say(o.Lowest.Select(f => KeyValuePair.Create(f.Of, f.Least)))}");
                }
            }
        }
        """;

    /// <summary>Rows that only ask whether others have their key, or that none has, where one row or several do.</summary>
    [Theory]
    [InlineData(0, 5, 1), InlineData(5, 0, 1), InlineData(100, 50, 1), InlineData(3_000, 900, 3), InlineData(50_000, 1_000, 2), InlineData(50_000, 20_000, 1), InlineData(50_000, 20_000, 4)]
    public void Rows_that_only_ask_are_answered_as_by_plain_loops(int rows, int others, int times)
    {
        var host = Build.Load(Asks).GetType("Host")!;
        var far = Canopy.Cpu.CpuBounds.Usual with { NearBytes = 0 };
        var seldom = Canopy.Cpu.CpuBounds.Usual with { SampledRows = 1, SeldomFound = 257 };
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel, new Canopy.Cpu.CpuDevice(new(5, 64) { Bounds = far }), new Canopy.Cpu.CpuDevice(new(5, 64) { Bounds = seldom })])
        {
            var (expected, given) = ((string, string))host.GetMethod("Of")!.Invoke(null, [rows, others, times, device])!;
            Assert.True(expected == given, $"{device.Name}: {given}, expected {expected}");
        }
    }

    const string Plain = """
        using System.Linq;
        using System.Collections.Generic;

        [Table] public readonly partial record struct A(int Value, int Kind, byte Small, short Short, bool Flag, uint Large, long Wide);
        [Fact(Combine.Sum)] public readonly partial record struct All(int Of, long Sum);
        [Fact(Combine.Sum)] public readonly partial record struct Some(int Of, long Sum);
        [Fact(Combine.Sum)] public readonly partial record struct Wraps(int Of, int Sum);
        [Fact(Combine.Sum)] public readonly partial record struct Counted(int Of, long Rows);
        [Fact(Combine.Sum)] public readonly partial record struct Less(int Of, long Sum);
        [Fact(Combine.Sum)] public readonly partial record struct Bytes(int Of, long Sum);
        [Fact(Combine.Min)] public readonly partial record struct Least(int Of, int Value);
        [Fact(Combine.Max)] public readonly partial record struct Most(int Of, int Value);
        [Fact(Combine.Max)] public readonly partial record struct Never(int Of, int Value);
        [Fact(Combine.Sum)] public readonly partial record struct Shorts(int Of, long Sum);
        [Fact(Combine.Sum)] public readonly partial record struct Larges(int Of, long Sum);
        [Fact(Combine.Sum)] public readonly partial record struct Billions(int Of, long Sum);
        [Fact(Combine.Min)] public readonly partial record struct LeastWide(int Of, long Value);
        [Fact(Combine.Min)] public readonly partial record struct LeastLarge(int Of, uint Value);
        [Fact(Combine.Max)] public readonly partial record struct MostLarge(int Of, uint Value);
        [Fact(Combine.Max)] public readonly partial record struct MostSmall(int Of, byte Value);
        [Fact(Combine.Min)] public readonly partial record struct LeastShort(int Of, short Value);
        [Fact(Combine.Sum)] public readonly partial record struct SumLarge(int Of, uint Value);
        [Fact(Combine.Min)] public readonly partial record struct FirstRow(int Of, Ref<A> Row);
        [Fact(Combine.Max)] public readonly partial record struct LastRow(int Of, Ref<A> Row);

        /// <summary>What several rows at once can do.</summary>
        [Stage(Reads = [typeof(A)])]
        public static class Narrow
        {
            [Rule] static Facts<All> AddAll(Table<A> xs) => from x in xs.Rows select new All(0, x.Value);
            [Rule] static Facts<Some> AddSome(Table<A> xs) => from x in xs.Rows where x.Kind < 50 && x.Flag select new Some(7, x.Value);
            [Rule] static Facts<Wraps> AddNarrow(Table<A> xs) => from x in xs.Rows where x.Kind != 3 select new Wraps(-2, x.Value);
            [Rule] static Facts<Counted> Count(Table<A> xs) => from x in xs.Rows where x.Kind >= 50 select new Counted(0, 1);
            [Rule] static Facts<Less> Take(Table<A> xs) => from x in xs.Rows where x.Flag select new Less(0, -5);
            [Rule] static Facts<Bytes> AddBytes(Table<A> xs) => from x in xs.Rows where !x.Flag select new Bytes(0, x.Small);
            [Rule] static Facts<Least> Smallest(Table<A> xs) => from x in xs.Rows where x.Kind > 20 select new Least(1, x.Value);
            [Rule] static Facts<Most> Largest(Table<A> xs) => from x in xs.Rows where x.Kind > 20 select new Most(1, x.Value);
            [Rule] static Facts<Never> None(Table<A> xs) => from x in xs.Rows where x.Kind > 100 select new Never(1, x.Value);
        }

        /// <summary>What takes numbers that do not fit there.</summary>
        [Stage(Reads = [typeof(A)])]
        public static class Broad
        {
            [Rule] static Facts<Shorts> AddShorts(Table<A> xs) => from x in xs.Rows where x.Flag select new Shorts(0, x.Short);
            [Rule] static Facts<Larges> AddLarges(Table<A> xs) => from x in xs.Rows where x.Large > 2000000000u select new Larges(0, x.Large);
            [Rule] static Facts<Billions> AddBillions(Table<A> xs) => from x in xs.Rows where x.Kind < 50 select new Billions(0, 5000000000);
            [Rule] static Facts<LeastLarge> SmallestLarge(Table<A> xs) => from x in xs.Rows where x.Flag select new LeastLarge(x.Kind, x.Large);
            [Rule] static Facts<MostLarge> LargestLarge(Table<A> xs) => from x in xs.Rows where x.Flag select new MostLarge(5, x.Large);
            [Rule] static Facts<MostSmall> LargestSmall(Table<A> xs) => from x in xs.Rows where x.Small != 255 select new MostSmall(5, x.Small);
            [Rule] static Facts<LeastShort> SmallestShort(Table<A> xs) => from x in xs.Rows where x.Kind > 60 select new LeastShort(x.Kind & 3, x.Short);
            [Rule] static Facts<FirstRow> First(Table<A> xs) => from x in xs.Rows where x.Flag select new FirstRow(x.Kind, x);
            [Rule] static Facts<LastRow> Last(Table<A> xs) => from x in xs.Rows where x.Kind > 60 select new LastRow(3, x);
            [Rule] static Facts<SumLarge> AddLarge(Table<A> xs) => from x in xs.Rows where x.Kind > 60 select new SumLarge(x.Kind, x.Large);
            [Rule] static Facts<LeastWide> SmallestWide(Table<A> xs) => from x in xs.Rows where x.Kind < 50 select new LeastWide(0, x.Wide);
        }

        [Pipeline(Inputs = [typeof(A)], Stages = [typeof(Narrow)], Outputs = [typeof(All), typeof(Some), typeof(Wraps), typeof(Counted), typeof(Less), typeof(Bytes), typeof(Least), typeof(Most), typeof(Never)])]
        public static partial class P;

        [Pipeline(Inputs = [typeof(A)], Stages = [typeof(Broad)], Outputs = [typeof(Shorts), typeof(Larges), typeof(Billions), typeof(LeastWide), typeof(LeastLarge), typeof(MostLarge), typeof(MostSmall), typeof(LeastShort), typeof(SumLarge), typeof(FirstRow), typeof(LastRow)])]
        public static partial class Q;

        public static class Host
        {
            public static (string, string) Of(int rows, Device device)
            {
                var (random, input, other, all) = (new System.Random(rows), new P.Input(), new Q.Input(), new List<A>());
                for (var i = 0; i < rows; i++)
                {
                    var value = random.Next(8) switch { 0 => int.MinValue, 1 => int.MaxValue, _ => random.Next(int.MinValue, int.MaxValue) };
                    all.Add(new(value, random.Next(100), (byte)random.Next(256), (short)random.Next(-32768, 32768), random.Next(2) == 0, (uint)random.NextInt64(1L << 32), random.NextInt64(long.MinValue, long.MaxValue)));
                    input.A.Add(all[i]);
                    other.A.Add(all[i]);
                }

                static string Sum(int key, IEnumerable<long> some) => some.Any() ? $"{key} {some.Sum()}|" : "|";
                static string Wrap(int key, IEnumerable<long> some) => some.Any() ? $"{key} {unchecked((int)some.Sum())}|" : "|";
                static string Low(int key, IEnumerable<long> some) => some.Any() ? $"{key} {some.Min()}|" : "|";
                static string High(int key, IEnumerable<long> some) => some.Any() ? $"{key} {some.Max()}|" : "|";
                var expected = Sum(0, all.Select(x => (long)x.Value)) + Sum(7, all.Where(x => x.Kind < 50 && x.Flag).Select(x => (long)x.Value)) + Wrap(-2, all.Where(x => x.Kind != 3).Select(x => (long)x.Value))
                    + Sum(0, all.Where(x => x.Kind >= 50).Select(x => 1L)) + Sum(0, all.Where(x => x.Flag).Select(x => -5L)) + Sum(0, all.Where(x => !x.Flag).Select(x => (long)x.Small))
                    + Low(1, all.Where(x => x.Kind > 20).Select(x => (long)x.Value)) + High(1, all.Where(x => x.Kind > 20).Select(x => (long)x.Value)) + "|"
                    + Sum(0, all.Where(x => x.Flag).Select(x => (long)x.Short)) + Sum(0, all.Where(x => x.Large > 2000000000u).Select(x => (long)x.Large))
                    + Sum(0, all.Where(x => x.Kind < 50).Select(x => 5000000000L)) + Low(0, all.Where(x => x.Kind < 50).Select(x => x.Wide))
                    + Each(all.Where(x => x.Flag), x => x.Kind, g => g.Min(x => x.Large)) + High(5, all.Where(x => x.Flag).Select(x => (long)x.Large)) + High(5, all.Where(x => x.Small != 255).Select(x => (long)x.Small))
                    + Each(all.Where(x => x.Kind > 60), x => x.Kind & 3, g => g.Min(x => x.Short)) + Each(all.Where(x => x.Kind > 60), x => x.Kind, g => (uint)g.Sum(x => (long)x.Large))
                    + string.Join(",", all.Select((x, i) => (x, i)).Where(f => f.x.Flag).GroupBy(f => f.x.Kind).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Min(f => f.i)}")) + "|"
                    + High(3, all.Select((x, i) => (x, i)).Where(f => f.x.Kind > 60).Select(f => (long)f.i));

                static string Each(IEnumerable<A> some, System.Func<A, int> key, System.Func<IEnumerable<A>, long> of) => string.Join(",", some.GroupBy(key).OrderBy(g => g.Key).Select(g => $"{g.Key} {of(g)}")) + "|";
                static string Say<T>(IEnumerable<T> some, System.Func<T, (int, long)> of) => string.Join(",", some.Select(of).OrderBy(f => f.Item1).Select(f => $"{f.Item1} {f.Item2}")) + "|";
                var (first, second) = (P.Run(input, device), Q.Run(other, device));
                if (first.Status != RunStatus.Done || second.Status != RunStatus.Done) return (expected, $"{first.Status} {first.Problem} {second.Status} {second.Problem}");
                var (o, q) = (first.Output!, second.Output!);
                return (expected, Say(o.All, f => (f.Of, f.Sum)) + Say(o.Some, f => (f.Of, f.Sum)) + Say(o.Wraps, f => (f.Of, f.Sum)) + Say(o.Counted, f => (f.Of, f.Rows)) + Say(o.Less, f => (f.Of, f.Sum))
                    + Say(o.Bytes, f => (f.Of, f.Sum)) + Say(o.Least, f => (f.Of, f.Value)) + Say(o.Most, f => (f.Of, f.Value)) + Say(o.Never, f => (f.Of, f.Value))
                    + Say(q.Shorts, f => (f.Of, f.Sum)) + Say(q.Larges, f => (f.Of, f.Sum)) + Say(q.Billions, f => (f.Of, f.Sum)) + Say(q.LeastWide, f => (f.Of, f.Value)) + Say(q.LeastLarge, f => (f.Of, f.Value)) + Say(q.MostLarge, f => (f.Of, f.Value))
                    + Say(q.MostSmall, f => (f.Of, f.Value)) + Say(q.LeastShort, f => (f.Of, f.Value)) + Say(q.SumLarge, f => (f.Of, f.Value)) + Say(q.FirstRow, f => (f.Of, f.Row.GetHashCode())) + Say(q.LastRow, f => (f.Of, f.Row.GetHashCode())));
            }
        }
        """;

    /// <summary>All rows of a table become one, for several rows at once where their numbers allow it. Rows are left over behind the last vector, and numbers are the least and the largest there are.</summary>
    [Theory]
    [InlineData(0), InlineData(1), InlineData(7), InlineData(8), InlineData(9), InlineData(31), InlineData(1_000), InlineData(100_003)]
    [Trait("Takes", "Long")]
    public void Totals_of_a_table_are_those_of_plain_loops(int rows)
    {
        var host = Build.Load(Plain).GetType("Host")!;
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel, new Canopy.Cpu.CpuDevice(new(5, 64))])
        {
            var (expected, given) = ((string, string))host.GetMethod("Of")!.Invoke(null, [rows, device])!;
            Assert.True(expected == given, $"{device.Name}: {given}, expected {expected}");
        }
    }

    const string Keeps = """
        using System.Linq;
        using System.Collections.Generic;

        [Table] public readonly partial record struct A(int Value, int Kind);
        [Fact(Combine.Only)] public readonly partial record struct Few(Ref<A> Row, int Value);
        [Fact(Combine.Only)] public readonly partial record struct Many(Ref<A> Row, long Value);
        [Fact(Combine.Only)] public readonly partial record struct Every(Ref<A> Row, int Value);
        [Fact(Combine.Any)] public readonly partial record struct Alone(Ref<A> Row);
        [Fact(Combine.Sum)] public readonly partial record struct Total(int Of, long Sum);

        [Stage(Reads = [typeof(A)])]
        public static class Rules
        {
            [Rule] static Facts<Few> Keep(Table<A> xs) => from x in xs.Rows where x.Kind < 10 select new Few(x, x.Value);
            [Rule] static Facts<Many> KeepOthers(Table<A> xs) => from x in xs.Rows where x.Kind >= 10 select new Many(x, 5000000000L * x.Kind);
            [Rule] static Facts<Every> Make(Table<A> xs) => from x in xs.Rows select new Every(x, x.Value + 3 * x.Kind);
            [Rule] static Facts<Alone> Have(Table<A> xs) => from x in xs.Rows select new Alone(x);
        }

        [Stage(Reads = [typeof(A), typeof(Every), typeof(Few)])]
        public static class Uses
        {
            [Rule] static Facts<Total> Add(Table<Every> all) => from one in all select new Total(one.Row.Kind & 3, one.Value);
            [Rule] static Facts<Total> AddFew(Table<Few> all) => from one in all select new Total(9, one.Row.Value);
        }

        [Pipeline(Inputs = [typeof(A)], Stages = [typeof(Rules)], Outputs = [typeof(Few), typeof(Many), typeof(Every), typeof(Alone)])]
        public static partial class P;

        [Pipeline(Inputs = [typeof(A)], Stages = [typeof(Rules), typeof(Uses)], Outputs = [typeof(Every), typeof(Total)])]
        public static partial class Q;

        public static class Host
        {
            /// <param name="kinds">With few kinds, few rows have a large one.</param>
            public static (string, string) Of(int rows, int kinds, Device device)
            {
                var (random, input, other, all) = (new System.Random(rows), new P.Input(), new Q.Input(), new List<A>());
                for (var i = 0; i < rows; i++)
                {
                    all.Add(new(random.Next(-1000, 1000), random.Next(kinds)));
                    input.A.Add(all[i]);
                    other.A.Add(all[i]);
                }

                static string Say<T>(IEnumerable<(int Row, T Value)> some) => string.Join(",", some.Select(f => $"{f.Row} {f.Value}")) + "|";
                var every = Say(all.Select((x, i) => (i, x.Value + 3 * x.Kind)));
                var sums = all.GroupBy(x => x.Kind & 3).Select(g => (g.Key, g.Sum(x => (long)x.Value + 3 * x.Kind))).ToList();
                if (all.Any(x => x.Kind < 10)) sums.Add((9, all.Where(x => x.Kind < 10).Sum(x => (long)x.Value)));
                var expected = Say(all.Select((x, i) => (i, x)).Where(f => f.x.Kind < 10).Select(f => (f.i, f.x.Value))) + Say(all.Select((x, i) => (i, x)).Where(f => f.x.Kind >= 10).Select(f => (f.i, 5000000000L * f.x.Kind)))
                    + every + Say(all.Select((x, i) => (i, 0))) + every + Say(sums.OrderBy(f => f.Item1));
                var (first, second) = (P.Run(input, device), Q.Run(other, device));
                if (first.Status != RunStatus.Done || second.Status != RunStatus.Done) return (expected, $"{first.Status} {first.Problem} {second.Status} {second.Problem}");
                var (o, q) = (first.Output!, second.Output!);
                var given = Say(o.Few.Select(f => (f.Row.GetHashCode(), f.Value)).OrderBy(f => f.Item1)) + Say(o.Many.Select(f => (f.Row.GetHashCode(), f.Value)).OrderBy(f => f.Item1)) + Say(o.Every.Select(f => (f.Row.GetHashCode(), f.Value)))
                    + Say(o.Alone.Select(f => (f.Row.GetHashCode(), 0))) + Say(q.Every.Select(f => (f.Row.GetHashCode(), f.Value))) + Say(q.Total.Select(f => (f.Of, f.Sum)).OrderBy(f => f.Item1));

                // The next run gets the memory of what this one gave, and nobody sees that here.
                first.Dispose();
                second.Dispose();
                if ((device.Name.EndsWith("cores") || device.Name.EndsWith("single core")) && (o.Every.Count != 0 || q.Total.Count != 0)) given += "still there";
                return (expected, given);
            }
        }
        """;

    /// <summary>
    /// Rows that are kept go where they belong block by block, and a column that only says which row it is is made only if something reads it. One device runs three times: the second time far more rows
    /// have one of the facts than it has learned to make room for, and the third time far fewer.
    /// </summary>
    [Theory]
    [InlineData(0), InlineData(1), InlineData(130), InlineData(5_000), InlineData(70_000)]
    [Trait("Takes", "Long")]
    public void Rows_that_are_kept_are_those_of_plain_loops(int rows)
    {
        var host = Build.Load(Keeps).GetType("Host")!;
        var blocks = Canopy.Cpu.CpuBounds.Usual with { TurnRows = 16 };
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel, new Canopy.Cpu.CpuDevice(new(1, int.MaxValue)), new Canopy.Cpu.CpuDevice(new(5, 64) { Bounds = blocks })])
            foreach (var kinds in (int[])[11, 1_000, 11])
            {
                var (expected, given) = ((string, string))host.GetMethod("Of")!.Invoke(null, [rows, kinds, device])!;
                var differs = expected.Zip(given).TakeWhile(c => c.First == c.Second).Count();
                Assert.True(expected == given, $"{device.Name}, {kinds} kinds, from {differs} on: {given[Math.Max(0, Math.Min(differs - 40, given.Length))..Math.Min(given.Length, differs + 80)]}, expected {expected[Math.Max(0, differs - 40)..Math.Min(expected.Length, differs + 80)]}");
            }
    }

    const string Besides = """
        using System.Linq;
        using System.Collections.Generic;

        [Table] public readonly partial record struct A(int Key, int Part);
        [Table] public readonly partial record struct B(int Key, int Part, int Value, int Other);
        [Fact(Combine.Sum)] public readonly partial record struct ByOne(int Of, long Sum);
        [Fact(Combine.Only)] public readonly partial record struct ByRow(Ref<A> Row, int Value);
        [Fact(Combine.Any)] public readonly partial record struct ByPair(Ref<A> Row, int Value);
        [Fact(Combine.Sum)] public readonly partial record struct Both(int Of, long Sum);

        [Stage(Reads = [typeof(A), typeof(B)])]
        public static class First { [Rule] static Facts<ByOne> Add(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key select new ByOne(x.Part, y.Value); }

        [Stage(Reads = [typeof(A), typeof(B)])]
        public static class Second { [Rule] static Facts<ByPair> Make(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on new { x.Key, x.Part } equals new { y.Key, y.Part } select new ByPair(x, y.Value); }

        /// <summary>Two columns are asked for, so the row stays.</summary>
        [Stage(Reads = [typeof(A), typeof(B)])]
        public static class Third { [Rule] static Facts<Both> Add(Table<A> xs, Table<B> ys) => from x in xs.Rows join y in ys.Rows on x.Key equals y.Key select new Both(2, 3L * y.Value + y.Other); }

        /// <summary>What is looked in is a fact that a rule makes before.</summary>
        [Fact(Combine.Only)] public readonly partial record struct Made(int Key, int Value);
        [Stage(Reads = [typeof(B)])] public static class Making { [Rule] static Facts<Made> Make(Table<B> ys) => from y in ys.Rows where y.Other % 2 == 0 && y.Part >= 0 select new Made(y.Key, y.Key ^ -1); }
        [Stage(Reads = [typeof(A), typeof(Made)])] public static class Fourth { [Rule] static Facts<Both> Add(Table<A> xs, Table<Made> ys) => from x in xs.Rows join y in ys on x.Key equals y.Key select new Both(x.Part, y.Value); }

        [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(Making), typeof(Fourth)], Outputs = [typeof(Both)])] public static partial class M;
        [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(First)], Outputs = [typeof(ByOne)])] public static partial class P;
        [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(Second)], Outputs = [typeof(ByPair)])] public static partial class Q;
        [Pipeline(Inputs = [typeof(A), typeof(B)], Stages = [typeof(Third)], Outputs = [typeof(Both)])] public static partial class R;

        public static class Host
        {
            public static (string, string) Of(int rows, int others, int times, Device device)
            {
                var (random, p, q, r, m) = (new System.Random(rows + others + times), new P.Input(), new Q.Input(), new R.Input(), new M.Input());
                var (xs, ys) = (new List<A>(), new List<B>());

                // Values are the numbers that something else could be said by: -1, zero, the least and the largest.
                for (var i = 0; i < others; i++) ys.Add(new(i / times * 7919, i / times % 3, random.Next(5) switch { 0 => -1, 1 => int.MinValue, 2 => int.MaxValue, 3 => 0, _ => random.Next(-100, 100) }, random.Next()));
                for (var i = 0; i < rows; i++) { var key = random.Next(2 * (others / times) + 1); xs.Add(new(key * 7919, key % 3)); }
                p.A.AddRange([.. xs]); q.A.AddRange([.. xs]); r.A.AddRange([.. xs]); m.A.AddRange([.. xs]);
                foreach (var y in ys.OrderBy(_ => random.Next())) { p.B.Add(y); q.B.Add(y); r.B.Add(y); m.B.Add(y); }
                var found = ys.ToLookup(y => y.Key);
                static string Say(IEnumerable<string> all) => string.Join(",", all) + "|";
                var expected = Say(xs.SelectMany(x => found[x.Key].Select(y => (x.Part, y.Value))).GroupBy(m => m.Part).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Sum(m => (long)m.Value)}"))
                    + Say(xs.SelectMany((x, i) => found[x.Key].Select(y => (i, y.Value))).Distinct().OrderBy(m => m).Select(m => $"{m.i} {m.Value}"))
                    + (xs.Any(x => found[x.Key].Any()) ? $"{xs.Sum(x => found[x.Key].Sum(y => 3L * y.Value + y.Other))}" : "")
                    + "|" + string.Join(",", xs.Where(x => found[x.Key].Any(y => y.Other % 2 == 0)).GroupBy(x => x.Part).OrderBy(g => g.Key).Select(g => $"{g.Key} {g.Sum(x => (long)(x.Key ^ -1))}"));
                var (one, two, three, four) = (P.Run(p, device), Q.Run(q, device), R.Run(r, device), M.Run(m, device));
                if (one.Status != RunStatus.Done || two.Status != RunStatus.Done || three.Status != RunStatus.Done || four.Status != RunStatus.Done) return (expected, $"{one.Problem} {two.Problem} {three.Problem} {four.Problem}");
                return (expected, Say(one.Output!.ByOne.OrderBy(f => f.Of).Select(f => $"{f.Of} {f.Sum}")) + Say(two.Output!.ByPair.OrderBy(f => (f.Row.GetHashCode(), f.Value)).Select(f => $"{f.Row.GetHashCode()} {f.Value}"))
                    + $"{(three.Output!.Both.Count > 0 ? three.Output.Both[0].Sum : "")}|" + string.Join(",", four.Output!.Both.OrderBy(f => f.Of).Select(f => $"{f.Of} {f.Sum}")));
            }
        }
        """;

    /// <summary>
    /// Joins that need one column of what they find, whose values are beside the keys then, and one that needs two. One row has a key, or several do, and a processor finds them in each of its ways.
    /// </summary>
    [Theory]
    [InlineData(0, 5, 1), InlineData(5, 0, 1), InlineData(100, 50, 1), InlineData(3_000, 900, 3), InlineData(50_000, 1_000, 1), InlineData(50_000, 20_000, 1), InlineData(50_000, 20_000, 4)]
    [Trait("Takes", "Long")]
    public void What_a_join_needs_is_beside_the_key(int rows, int others, int times)
    {
        var host = Build.Load(Besides).GetType("Host")!;
        var far = Canopy.Cpu.CpuBounds.Usual with { NearBytes = 0, TurnRows = 64 };
        var seldom = Canopy.Cpu.CpuBounds.Usual with { SampledRows = 1, SeldomFound = 257 };
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel, new Canopy.Cpu.CpuDevice(new(5, 64) { Bounds = far }), new Canopy.Cpu.CpuDevice(new(5, 64) { Bounds = seldom })])
        {
            var (expected, given) = ((string, string))host.GetMethod("Of")!.Invoke(null, [rows, others, times, device])!;
            Assert.True(expected == given, $"{device.Name}: {given[..Math.Min(given.Length, 2000)]}, expected {expected[..Math.Min(expected.Length, 2000)]}");
        }
    }

    /// <summary>What kernels want of rows is found for all of them: a lookup has a value beside its keys only where nobody wants anything else.</summary>
    [Fact]
    public void Only_what_all_want_is_beside_the_keys()
    {
        var trees = Build.Compile(Besides).Compilation.SyntaxTrees;
        string Of(string pipeline) => trees.Single(t => System.IO.Path.GetFileName(t.FilePath) == $"{pipeline}.Pipeline.g.cs").ToString();
        Assert.Contains("Beside: ", Of("P"));
        Assert.Contains("Beside: ", Of("Q"));
        Assert.Contains("Beside: ", Of("M"));
        Assert.DoesNotContain("Beside: ", Of("R"));
    }

    /// <summary>The same with keys of two columns, where two keys each have the same number in the first.</summary>
    static readonly string TotalsOfPairs = Totals
        .Replace("struct A(int Key, ", "struct A(int Key, int Part, ").Replace("struct B(int Key, ", "struct B(int Key, int Part, ")
        .Replace("on x.Key equals y.Key", "on new { x.Key, x.Part } equals new { y.Key, y.Part }")
        .Replace("static int First(int key) => key;", "static int First(int key) => key / 7919 / 2 * 7919;")
        .Replace("Add(new(First(key), ", "Add(new(First(key), key / 7919 % 2, ");

    /// <summary>All rows of a join become one, whose key is written in the rule: a processor keeps the total at hand.</summary>
    [Theory]
    [InlineData(0, 5, 1, false), InlineData(0, 5, 1, true), InlineData(5, 0, 1, false), InlineData(5, 0, 1, true), InlineData(1, 1, 1, false), InlineData(1, 1, 1, true), InlineData(100, 50, 1, false), InlineData(100, 50, 1, true), InlineData(3_000, 900, 3, false), InlineData(3_000, 900, 3, true), InlineData(50_000, 1_000, 1, false), InlineData(50_000, 1_000, 1, true), InlineData(50_000, 20_000, 1, false), InlineData(50_000, 20_000, 1, true), InlineData(50_000, 20_000, 4, false), InlineData(50_000, 20_000, 4, true)]
    [Trait("Takes", "Long")]
    public void A_join_that_becomes_one_row_is_that_of_plain_loops(int rows, int others, int times, bool isPair)
    {
        var host = Build.Load(isPair ? TotalsOfPairs : Totals).GetType("Host")!;
        // What is looked in is asked for ahead where the last cache does not hold it, and here always.
        var far = Canopy.Cpu.CpuBounds.Usual with { NearBytes = 0 };
        // And here a filter says which keys are not there, however many are.
        var seldom = Canopy.Cpu.CpuBounds.Usual with { SampledRows = 1, SeldomFound = 257 };
        foreach (var device in (Device[])[Device.Scalar, .. Devices.Parallel, new Canopy.Cpu.CpuDevice(new(1, int.MaxValue) { Bounds = far }), new Canopy.Cpu.CpuDevice(new(5, 64) { Bounds = far }), new Canopy.Cpu.CpuDevice(new(1, int.MaxValue) { Bounds = seldom }), new Canopy.Cpu.CpuDevice(new(5, 64) { Bounds = seldom })])
        {
            var (expected, given) = ((string, string))host.GetMethod("Of")!.Invoke(null, [rows, others, times, device])!;
            Assert.True(expected == given, $"{device.Name}: {given}, expected {expected}");
        }
    }
}
