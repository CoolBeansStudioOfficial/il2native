using Canopy.Parallel;
using System.Reflection;
using Canopy;
using Canopy.WebGpu;

namespace CanopyTests;

/// <summary>Trees and repeats over shapes that take many rounds, or that never end.</summary>
public class RoundTests
{
    static readonly Lazy<System.Reflection.Assembly> Program = new(() => Build.Load("""
        using Canopy;
        using System.Linq;

        public enum Mood { Calm, Busy, Lost }
        public readonly record struct Two(Mood First, bool Second);
        [Table] public readonly partial record struct N(Ref<N>? Up, int X, bool Start);
        [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To);
        [Fact(Combine.Only)] public readonly partial record struct Down(Ref<N> N, Two Before, Two After);
        [Fact(Combine.Only)] public readonly partial record struct Up(Ref<N> N, Mood Before, Mood After);
        [Fact(Combine.Only)] public readonly partial record struct Top(Ref<N> N, Mood Before, Mood After);
        [Fact(Combine.Only)] public readonly partial record struct End(Ref<N> N, Ref<N> Last, int Steps);
        [Fact(Combine.Any)] public readonly partial record struct Seen(Ref<N> N);
        [Fact(Combine.Only)] public readonly partial record struct Line(Ref<N> N, Mood Before, Mood After);
        [Fact(Combine.Any)] public readonly partial record struct Live(Ref<N> N);
        [Fact(Combine.Min)] public readonly partial record struct Depth(Ref<N> N, int V);
        [Fact(Combine.Union, Limit = 2)] public readonly partial record struct Sources(Ref<N> N, Ref<N> V);
        [Fact(Combine.Only)] public readonly partial record struct Copied(Ref<N> N, int V);

        static class Trees
        {
            static Mood Next(int x, Mood s) => x switch { 0 => Mood.Busy, 1 => s == Mood.Busy ? Mood.Lost : Mood.Calm, _ => s };
            static Mood Join(Mood a, Mood b) => a == b ? a : a == Mood.Calm ? b : b == Mood.Calm ? Mood.Calm : Mood.Lost;

            [Rule] static Facts<Line> Lines(Table<N> ns) => from s in ns.SolveSequence(Mood.Calm, (N n, Mood s) => Next(n.X, s)) select new Line(s.Row, s.Before, s.After);
            [Rule] static Facts<Down> Downs(Table<N> ns) => from s in ns.SolveDown(n => n.Up, new Two(Mood.Calm, true), (n, s) => new Two(Next(n.X, s.First), n.X == 3 ? !s.Second : s.Second)) select new Down(s.Row, s.Before, s.After);
            [Rule] static Facts<Up> Ups(Table<N> ns) => from s in ns.SolveUp(n => n.Up, Mood.Calm, (a, b) => Join(a, b), (n, s) => Next(n.X, s)) select new Up(s.Row, s.Before, s.After);
            // The most of the children, which may come in any order.
            [Rule] static Facts<Top> Tops(Table<N> ns) => from s in ns.SolveUp(n => n.Up, Mood.Calm, (a, b) => a > b ? a : b, (n, s) => n.X == 3 ? Mood.Lost : n.X == 1 && s == Mood.Calm ? Mood.Busy : s) select new Top(s.Row, s.Before, s.After);
            [Rule] static Facts<End> Ends(Table<N> ns) => from s in ns.Follow(n => n.Up) select new End(s.Row, s.End, s.Steps);
        }

        static class Visits
        {
            [Rule] static Facts<Seen> Visit(Table<N> ns) => from n in ns.Follow(n => n.Start, n => n.Up) select new Seen(n);
        }

        [Repeat(BoundedBy = "the longest path")]
        static class Paths
        {
            [Rule] static Facts<Live> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new Live(n);
            [Rule] static Facts<Live> Reach(Table<L> ls) => from l in ls where l.From.Live select new Live(l.To);
            [Rule] static Facts<Depth> First(Table<N> ns) => from n in ns.Rows where n.Start select new Depth(n, 0);
            [Rule] static Facts<Depth> Deeper(Table<L> ls) => from l in ls from d in l.From.Depth select new Depth(l.To, Arithmetic.AddSaturating(d, 1));
            [Rule] static Facts<Sources> Own(Table<N> ns) => from n in ns.Rows where n.Start select new Sources(n, n);
            [Rule] static Facts<Sources> Flow(Table<L> ls) => from l in ls from s in l.From.Sources select new Sources(l.To, s);
        }

        [Repeat(BoundedBy = "the longest path")]
        static class Copies
        {
            [Rule] static Facts<Copied> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new Copied(n, n.X);
            [Rule] static Facts<Copied> Copy(Table<L> ls) => from l in ls from v in l.From.Copied select new Copied(l.To, v);
        }

        [Table] public readonly partial record struct M(int X);
        [Table] public readonly partial record struct NM(Ref<N> From, Ref<M> To);
        [Table] public readonly partial record struct MN(Ref<M> From, Ref<N> To);
        [Table] public readonly partial record struct Both(Ref<N> One, Ref<M> Other, Ref<N> To);
        [Fact(Combine.Any)] public readonly partial record struct A(Ref<N> N);
        [Fact(Combine.Any)] public readonly partial record struct B(Ref<M> M);
        [Fact(Combine.Any)] public readonly partial record struct C(Ref<N> N);

        [Repeat(BoundedBy = "the longest path")]
        static class Turns
        {
            [Rule] static Facts<A> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new A(n);
            [Rule] static Facts<B> There(Table<NM> ls) => from l in ls where l.From.A select new B(l.To);
            [Rule] static Facts<C> Back(Table<MN> ls) => from l in ls where l.From.B select new C(l.To);
            [Rule] static Facts<A> Same(Table<N> ns) => from n in ns.Rows where n.C && n.X != 4 select new A(n);
            [Rule] static Facts<A> Up(Table<N> ns) => from n in ns.Rows where n.A from up in n.Up select new A(up);
            [Rule] static Facts<C> Two(Table<Both> bs) => from b in bs where b.One.A && b.Other.B select new C(b.To);
        }

        [Stage(Reads = [typeof(N), typeof(M), typeof(NM), typeof(MN), typeof(Both)], Rules = [typeof(Turns)])] static class TurnStage;
        [Pipeline(Inputs = [typeof(N), typeof(M), typeof(NM), typeof(MN), typeof(Both)], Stages = [typeof(TurnStage)], Outputs = [typeof(A), typeof(B), typeof(C)])] public static partial class TurnRun;

        [Fact(Combine.Max)] public readonly partial record struct Widest(Ref<N> N, Mood Is);
        [Repeat(BoundedBy = "the longest path")]
        static class Widening
        {
            [Rule] static Facts<Widest> Own(Table<N> ns) => from n in ns.Rows where n.X < 3 select new Widest(n, (Mood)n.X);
            [Rule] static Facts<Widest> Next(Table<L> ls) => from l in ls from w in l.From.Widest select new Widest(l.To, w);
        }

        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Widening)])] static class WideStage;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(WideStage)], Outputs = [typeof(Widest)])] public static partial class WideRun;

        [Stage(Reads = [typeof(N)], Rules = [typeof(Trees)])] static class TreeStage;
        [Stage(Reads = [typeof(N)], Rules = [typeof(Visits)])] static class VisitStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Paths)])] static class PathStage;
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Copies)])] static class CopyStage;

        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(TreeStage)], Outputs = [typeof(Line), typeof(Down), typeof(Up), typeof(Top), typeof(End)])] public static partial class TreeRun;
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(VisitStage)], Outputs = [typeof(Seen)])] public static partial class VisitRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(PathStage)], Outputs = [typeof(Live), typeof(Depth), typeof(Sources)])] public static partial class PathRun;
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(CopyStage)], Outputs = [typeof(Copied)])] public static partial class CopyRun;

        public static class Fill
        {
            /// <summary>One way through both tables in an order of its own, which may end where it begins, and some other links.</summary>
            public static object Turns(int size, int seed, bool isCircle, int others)
            {
                var random = new System.Random(seed);
                var input = new TurnRun.Input();
                var (ns, ms) = (input.N.Reserve(size), input.M.Reserve(size + 5));
                var (a, b) = (Enumerable.Range(0, size).ToArray(), Enumerable.Range(0, size + 5).ToArray());
                random.Shuffle(a);
                random.Shuffle(b);
                for (var i = 0; i < size; i++) input.N[ns[i]] = new(random.Next(size) < 3 ? ns[random.Next(size)] : null, i == a[size - 9] ? 4 : 0, i == a[size / 3]);
                for (var i = 0; i < size + 5; i++) input.M[ms[i]] = new(i);
                for (var i = 0; i < size; i++)
                {
                    input.NM.Add(new(ns[a[i]], ms[b[i]]));
                    if (i + 1 < size || isCircle) input.MN.Add(new(ms[b[i]], ns[a[(i + 1) % size]]));
                }

                for (var i = 0; i < others; i++)
                {
                    input.NM.Add(new(ns[random.Next(size)], ms[random.Next(size)]));
                    input.Both.Add(new(ns[random.Next(size)], ms[random.Next(size)], ns[random.Next(size)]));
                }

                return input;
            }

            public static object Nodes(System.Type type, int[] up, int seed, int starts, (int From, int To)[] links)
            {
                var random = new System.Random(seed);
                var input = System.Activator.CreateInstance(type)!;
                var nodes = (TableBuilder<N>)type.GetProperty("N")!.GetValue(input)!;
                var all = nodes.Reserve(up.Length);
                for (var i = 0; i < up.Length; i++) nodes[all[i]] = new(all.At(up[i]), random.Next(5), random.Next(starts) == 0);
                if (type.GetProperty("L")?.GetValue(input) is TableBuilder<L> table)
                    foreach (var (from, to) in links) table.Add(new(all[from], all[to]));
                return input;
            }
        }
        """));

    /// <summary>Runs a pipeline on every device, and requires the status, the reason and the tables of the simple one.</summary>
    static RunStatus Compare(string pipeline, int[] up, string where, int starts = 4, (int, int)[]? links = null)
    {
        var type = Program.Value.GetType(pipeline)!;
        var input = Program.Value.GetType("Fill")!.GetMethod("Nodes")!.Invoke(null, [type.GetNestedType("Input")!, up, up.Length, starts, links ?? []])!;
        var expected = Agreement.TryRun(type, input, Device.Scalar);
        foreach (var device in Devices.For(up.Length))
        {
            var actual = Agreement.TryRun(type, input, device);
            Assert.True(expected.Status == actual.Status, $"{where}, {device.Name}: {actual.Status} {actual.Problem} instead of {expected.Status} {expected.Problem}");
            // The simple device also says which rows broke the promise.
            Assert.True(Reason(expected.Problem) == Reason(actual.Problem), $"{where}, {device.Name}: {actual.Problem} instead of {expected.Problem}");
            if (expected.Status == RunStatus.Done) Agreement.Same(type, expected.Result, actual.Result, $"{where}, {device.Name}");
        }

        return expected.Status;

        static string? Reason(string? problem) =>
            problem is null || !problem.StartsWith("There must be one value") ? problem : problem.Contains("Copied") ? "Copied" : problem;
    }

    public static TheoryData<string> Shapes => ["chain", "chain down", "star", "comb", "random", "wide", "halves"];

    static int[] Shape(string name, int size)
    {
        var random = new Random(size);
        return [.. Enumerable.Range(0, size).Select(i => name switch
        {
            "chain" => i + 1 < size ? i + 1 : -1,
            "chain down" => i - 1,
            "star" => i == 0 ? -1 : 0,
            "comb" => i % 2 == 0 ? i - 2 : i - 1,
            "random" => random.Next(-1, i),
            "wide" => i == 0 ? -1 : (i - 1) / 50,
            _ => i == 0 ? -1 : (i - 1) / 2,
        }).Select(up => Math.Max(up, -1))];
    }

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Trees_of_every_shape_agree(string shape)
    {
        foreach (var size in (int[])[1, 2, 33, 3000])
        {
            Assert.Equal(RunStatus.Done, Compare("TreeRun", Shape(shape, size), $"{shape} of {size}"));
            Assert.Equal(RunStatus.Done, Compare("VisitRun", Shape(shape, size), $"{shape} of {size}", starts: 1 + size / 10));
        }
    }

    /// <summary>
    /// A repeat of so many facts that the steps and the launches of one round have no room near by in one preparation of a card.
    /// </summary>
    [Fact]
    public void A_repeat_of_many_facts_agrees()
    {
        const int Facts = 40;
        var each = Enumerable.Range(0, Facts).ToList();
        var assembly = Build.Load($$"""
            using Canopy;

            [Table] public readonly partial record struct N(int X);
            [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To);
            {{string.Concat(each.Select(i => $"[Fact(Combine.Min)] public readonly partial record struct F{i}(Ref<N> N, int V);\n"))}}
            [Repeat(BoundedBy = "the longest path")]
            static class Round
            {
                [Rule] static Facts<F0> Begin(Table<N> ns) => from n in ns.Rows where n.X == 0 select new F0(n, 0);
                {{string.Concat(each.Select(i => $"[Rule] static Facts<F{(i + 1) % Facts}> From{i}(Table<L> ls) => from l in ls from v in l.From.F{i} select new F{(i + 1) % Facts}(l.To, Arithmetic.AddSaturating(v, 1));\n"))}}
            }

            [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Round)])] static class Rounds;
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(Rounds)], Outputs = [{{string.Join(", ", each.Select(i => $"typeof(F{i})"))}}])] public static partial class ManyRun;

            public static class Fill
            {
                public static object Chain(int size)
                {
                    var random = new System.Random(5);
                    var input = new ManyRun.Input();
                    var all = input.N.Reserve(size);
                    for (var i = 0; i < size; i++) input.N[all[i]] = new(i);
                    for (var i = 0; i + 1 < size; i++) input.L.Add(new(all[i], all[i + 1]));
                    for (var i = 0; i < size / 4; i++) input.L.Add(new(all[random.Next(size / 2, size)], all[random.Next(size)]));
                    return input;
                }
            }
            """);
        var type = assembly.GetType("ManyRun")!;
        var input = assembly.GetType("Fill")!.GetMethod("Chain")!.Invoke(null, [100])!;
        var expected = Agreement.Run(type, input, Device.Scalar);
        foreach (var device in Devices.Parallel) Agreement.Same(type, expected, Agreement.Run(type, input, device), device.Name);
    }

    [Fact]
    public void Loops_are_found_wherever_they_are()
    {
        var statuses = new HashSet<(string, RunStatus)>();
        for (var seed = 0; seed < 12; seed++)
        {
            var random = new Random(seed);
            var size = random.Next(1, 40);
            var up = Enumerable.Range(0, size).Select(i => random.Next(8) == 0 ? random.Next(size) : random.Next(-1, i)).ToArray();
            foreach (var pipeline in (string[])["TreeRun", "VisitRun"])
                statuses.Add((pipeline, Compare(pipeline, up, $"seed {seed}", starts: 12)));
        }

        Assert.Equal(4, statuses.Count);
    }

    [Fact]
    public void Long_paths_and_dense_calls_agree()
    {
        var random = new Random(3);
        int[] none = [.. Enumerable.Repeat(-1, 200)];
        Assert.Equal(RunStatus.Done, Compare("PathRun", none, "path", 40, [.. Enumerable.Range(0, 199).Select(i => (i, i + 1))]));
        Assert.Equal(RunStatus.Done, Compare("PathRun", none, "ring", 40, [.. Enumerable.Range(0, 200).Select(i => (i, (i + 1) % 200))]));
        Assert.Equal(RunStatus.Done, Compare("PathRun", none, "dense", 40, [.. Enumerable.Range(0, 3000).Select(_ => (random.Next(200), random.Next(200)))]));
        Assert.Equal(RunStatus.Done, Compare("PathRun", none, "nothing", 40));
    }

    /// <summary>So long that following one link after another is given up on every graphics card.</summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Long_ways_through_several_facts_agree()
    {
        var type = Program.Value.GetType("TurnRun")!;
        foreach (var size in (int[])[20, 1500])
            foreach (var isCircle in (bool[])[false, true])
                foreach (var others in (int[])[0, 5, size / 4])
                {
                    var input = Program.Value.GetType("Fill")!.GetMethod("Turns")!.Invoke(null, [size, size + others, isCircle, others])!;
                    var expected = Agreement.Run(type, input, Device.Scalar);
                    foreach (var device in Devices.For(size)) Agreement.Same(type, expected, Agreement.Run(type, input, device), $"{size} rows, circle {isCircle}, {others} others, {device.Name}");
                }
    }

    /// <summary>So many rows with so few different values that whatever waits for its turn cannot be divided evenly.</summary>
    [Fact]
    public void Many_rows_with_few_values_agree()
    {
        var random = new Random(4);
        foreach (var size in (int[])[3000, 60_000])
            Assert.Equal(RunStatus.Done, Compare("WideRun", [.. Enumerable.Repeat(-1, size)], $"{size} rows", links: [.. Enumerable.Range(0, 3 * size).Select(_ => (random.Next(size), random.Next(size)))]));
    }

    [Fact]
    public void Two_values_for_one_fact_are_a_defect_in_any_round()
    {
        int[] none = [.. Enumerable.Repeat(-1, 30)];
        var statuses = Enumerable.Range(1, 8).Select(starts =>
            Compare("CopyRun", none, $"one start in {starts * 5}", starts * 5, [.. Enumerable.Range(0, 29).Select(i => (i, i + 1))])).ToHashSet();
        Assert.Equal([RunStatus.Done, RunStatus.Defect], statuses.Order());
    }

    [Fact]
    public void Too_few_rounds_give_no_output_and_then_the_right_one()
    {
        var type = Program.Value.GetType("PathRun")!;
        var links = Enumerable.Range(0, 99).Select(i => (i, i + 1)).ToArray();
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            device.FirstRounds = 4;
            var input = Program.Value.GetType("Fill")!.GetMethod("Nodes")!.Invoke(null, [type.GetNestedType("Input")!, Shape("star", 100), 1, 5, links])!;
            var statuses = new List<RunStatus>();
            object result;
            RunOptions? options = new() { Capture = true };
            do
            {
                result = type.GetMethod("Run")!.Invoke(null, [input, device, options])!;
                options = (RunOptions?)result.GetType().GetProperty("Next")!.GetValue(result);
                statuses.Add((RunStatus)result.GetType().GetProperty("Status")!.GetValue(result)!);
                Assert.Equal(statuses[^1] == RunStatus.Done, result.GetType().GetProperty("Output")!.GetValue(result) is not null);
            }
            while (statuses[^1] == RunStatus.NeedsMoreRounds);

            Assert.Equal(RunStatus.Done, statuses[^1]);
            // Each run that had too few gets many times as many, from 4: the second or the third has enough.
            Assert.InRange(statuses.Count, 2, 3);
            Agreement.Same(type, Agreement.Run(type, input, Device.Scalar), result, device.Name);
        }
    }

    static readonly Lazy<System.Reflection.Assembly> Passing = new(() => Build.Load("""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct Begin(int Last);
            [Fact(Combine.Any)] public readonly partial record struct Here(int At, int Last);
            [Fact(Combine.Any)] public readonly partial record struct There(int At, int Last);
            [Repeat(BoundedBy = "the last number")]
            static class Steps
            {
                [Rule] static Facts<Here> First(Table<Begin> all) => from one in all select new Here(0, one.Last);
                [Rule] static Facts<There> Pass(Table<Here> heres) => from here in heres select new There(here.At, here.Last);
                [Rule] static Facts<Here> Next(Table<There> theres) => from there in theres where there.At < there.Last select new Here(there.At + 1, there.Last);
            }
            [Stage(Reads = [typeof(Begin)], Rules = [typeof(Steps)])] public static class S;
            [Pipeline(Inputs = [typeof(Begin)], Stages = [typeof(S)], Outputs = [typeof(Here)])] public static partial class Passed;
            public static class Host
            {
                public static long Run(Device device, int last, bool mayAsk)
                {
                    var input = new Passed.Input();
                    input.Begin.Add(new(last));
                    var result = Passed.Run(input, device);
                    while (mayAsk && result.Status == RunStatus.NeedsMoreRounds) result = Passed.Run(input, device, result.Next);
                    return result.Output?.Here.Count == last + 1 ? result.Costs.Single(c => c.Rule.EndsWith("Pass")).Rows : -1;
                }

                // How each of some runs ends that are told nothing.
                public static string Alone(Device device, int[] lasts) => string.Join(" ", lasts.Select(last =>
                {
                    var input = new Passed.Input();
                    input.Begin.Add(new(last));
                    var result = Passed.Run(input, device);
                    return $"{last}:{result.Status}:{result.Output?.Here.Count}";
                }));

                // Runs that each begin with what the one before it says, and how many it takes for each number.
                public static string InTurn(Device device, int[] lasts)
                {
                    RunOptions? options = null;
                    return string.Join(" ", lasts.Select(last =>
                    {
                        var input = new Passed.Input();
                        input.Begin.Add(new(last));
                        for (var runs = 1; ; runs++)
                        {
                            var result = Passed.Run(input, device, options);
                            options = result.Next;
                            if (result.Status != RunStatus.NeedsMoreRounds || options is null) return $"{result.Output?.Here.Count == last + 1}:{runs}";
                        }
                    }));
                }
            }
            """));

    static object? Passed(Device device, int last, bool mayAsk) => Passing.Value.GetType("Host")!.GetMethod("Run")!.Invoke(null, [device, last, mayAsk]);

    /// <summary>A rule that only passes facts on looks at each of them once, and not at all of them in each round.</summary>
    [Fact]
    public void Rules_that_pass_facts_on_look_at_what_is_new()
    {
        foreach (var device in Devices.Parallel) Assert.Equal(41L, Passed(device, 40, mayAsk: true));
    }

    /// <summary>Section 4.1: a run depends only on what it is given, so what ran before it changes nothing about how it ends.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Runs_before_change_nothing()
    {
        var alone = Passing.Value.GetType("Host")!.GetMethod("Alone")!;
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        foreach (var device in library.Devices.Cast<GpuDevice>())
        {
            string Of(params int[] lasts) => (string)alone.Invoke(null, [device, lasts])!;
            string[] first = [.. Of(1, 60, 0, 1000, 3, 40).Split(' ').Order()], second = [.. Of(1000, 40, 3, 1, 0, 60).Split(' ').Order()];
            Assert.Equal(first, second);
            Assert.Contains("3:Done:4", first);
            Assert.Contains("1000:NeedsMoreRounds:", first);
        }
    }

    /// <summary>
    /// What a run says to the next one has it record as few rounds as this one took. One that needs more ends so, and with what that one says it
    /// is done.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Rounds_that_are_passed_on_are_no_limit()
    {
        var turn = Passing.Value.GetType("Host")!.GetMethod("InTurn")!;
        using var library = WebGpuLibrary.Open(Devices.LibraryPath);
        foreach (var device in library.Devices.Cast<GpuDevice>())
            foreach (var one in ((string)turn.Invoke(null, [device, (int[])[1000, 1, 60, 0, 500, 3, 3, 40]])!).Split(' '))
                Assert.True(one is "True:1" or "True:2" or "True:3", $"{device.Name}: {one}");
    }

    /// <summary>
    /// Which parts of a text a grammar can make. Rules join what is known of two and of three neighbouring parts, all of it new in some round, so
    /// what is looked up is itself found by looking something up.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Rules_that_join_a_growing_fact_several_times_agree()
    {
        var program = Build.Load("""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct Letter(int Place, int Kind);
            [Table] public readonly partial record struct Two(int Of, int First, int Second);
            [Table] public readonly partial record struct Three(int Of, int First, int Second, int Third);
            [Table] public readonly partial record struct Word(Range<Letter> Letters);
            [Fact(Combine.Any)] public readonly partial record struct Makes(int Kind, int From, int To);
            [Fact(Combine.Min)] public readonly partial record struct Shortest(int Kind, int Length);
            [Repeat(BoundedBy = "the length of the text")]
            static class Parsing
            {
                [Rule] static Facts<Makes> Letters(Table<Letter> letters) => from one in letters select new Makes(one.Kind, one.Place, one.Place + 1);
                [Rule] static Facts<Makes> Pairs(Table<Two> rules, Table<Makes> firsts, Table<Makes> seconds) =>
                    from rule in rules
                    join a in firsts on rule.First equals a.Kind
                    join b in seconds on new { Kind = rule.Second, From = a.To } equals new { b.Kind, b.From }
                    select new Makes(rule.Of, a.From, b.To);
                [Rule] static Facts<Makes> Triples(Table<Three> rules, Table<Makes> firsts, Table<Makes> seconds, Table<Makes> thirds) =>
                    from rule in rules
                    join a in firsts on rule.First equals a.Kind
                    join b in seconds on new { Kind = rule.Second, From = a.To } equals new { b.Kind, b.From }
                    join c in thirds on new { Kind = rule.Third, From = b.To } equals new { c.Kind, c.From }
                    select new Makes(rule.Of, a.From, c.To);

                // The other side goes over ranges.
                [Rule] static Facts<Shortest> Lengths(Table<Makes> all, Table<Makes> others, Table<Word> words) =>
                    from one in all
                    join other in (from word in words from letter in word.Letters.Rows join m in others on letter.Place equals m.From select new { m.Kind, m.From, m.To }) on new { one.Kind, one.To } equals new { other.Kind, To = other.From }
                    select new Shortest(one.Kind, one.To - one.From);
            }

            // What a tree gives is known once it is for all three of its parts, which are asked for from the top.
            [Table] public readonly partial record struct Tree(int Value, Ref<Tree>? A, Ref<Tree>? B, Ref<Tree>? C);
            [Fact(Combine.Any)] public readonly partial record struct Asked(Ref<Tree> Of, int With);
            [Fact(Combine.Only)] public readonly partial record struct Given(Ref<Tree> Of, int With, int Is);
            [Repeat(BoundedBy = "how deep trees are")]
            static class Giving
            {
                [Rule] static Facts<Asked> Top(Table<Tree> trees) => from tree in trees.Rows where tree.Value % 3 == 0 select new Asked(tree, tree.Value % 2);
                [Rule] static Facts<Asked> First(Table<Asked> all) => from one in all from part in one.Of.A select new Asked(part, one.With);
                [Rule] static Facts<Asked> Second(Table<Asked> all) => from one in all from part in one.Of.B select new Asked(part, one.With);
                [Rule] static Facts<Asked> Third(Table<Asked> all) => from one in all from part in one.Of.C select new Asked(part, one.With);
                [Rule] static Facts<Given> Leaves(Table<Asked> all) => from one in all where one.Of.A is null select new Given(one.Of, one.With, one.Of.Value + one.With);
                [Rule] static Facts<Given> Trees(Table<Asked> all, Table<Given> firsts, Table<Given> seconds, Table<Given> thirds) =>
                    from one in all
                    from a in one.Of.A from b in one.Of.B from c in one.Of.C
                    join x in firsts on new { Of = a, one.With } equals new { x.Of, x.With }
                    join y in seconds on new { Of = b, one.With } equals new { y.Of, y.With }
                    join z in thirds on new { Of = c, one.With } equals new { z.Of, z.With }
                    select new Given(one.Of, one.With, (x.Is * 5 + y.Is * 3 + z.Is) % 1000 + one.With);
            }
            [Stage(Reads = [typeof(Letter), typeof(Two), typeof(Three), typeof(Word), typeof(Tree)], Rules = [typeof(Parsing), typeof(Giving)])] public static class S;
            [Pipeline(Inputs = [typeof(Letter), typeof(Two), typeof(Three), typeof(Word), typeof(Tree)], Stages = [typeof(S)], Outputs = [typeof(Makes), typeof(Shortest), typeof(Given)])] public static partial class Parsed;
            public static class Host
            {
                public static object Fill(int seed)
                {
                    var random = new System.Random(seed);
                    var input = new Parsed.Input();
                    var letters = input.Letter.AddRange([.. Enumerable.Range(0, random.Next(2, 15)).Select(i => new Letter(i, random.Next(4)))]);
                    input.Word.Add(new(letters));
                    for (var i = random.Next(1, 6); i > 0; i--) input.Two.Add(new(random.Next(6), random.Next(6), random.Next(6)));
                    for (var i = random.Next(1, 6); i > 0; i--) input.Three.Add(new(random.Next(6), random.Next(6), random.Next(6), random.Next(6)));
                    var trees = input.Tree.Reserve(30);
                    for (var i = 0; i < 30; i++)
                    {
                        Ref<Tree>? Part() => i < 6 ? null : trees[random.Next(i)];
                        input.Tree[trees[i]] = new(random.Next(100), Part(), Part(), Part());
                    }

                    return input;
                }
            }
            """);
        var (type, fill) = (program.GetType("Parsed")!, program.GetType("Host")!.GetMethod("Fill")!);
        for (var seed = 0; seed < 60; seed++)
        {
            var input = fill.Invoke(null, [seed])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            Agreement.Check(type, expected, seed);
            foreach (var device in seed < 12 ? Devices.For(15) : Devices.For(15).Where(d => d.Name.Contains("core")))
            {
                Agreement.Same(type, expected, Agreement.Run(type, input, device), $"seed {seed}, {device.Name}");
                Agreement.SameSolved(type, input, expected, device, $"seed {seed}, {device.Name}");
            }
        }
    }

    /// <summary>One rule of a fact looks at one row alone, and another one at the number of rows before it. A repeat begins with that fact.</summary>
    [Fact]
    public void A_repeat_begins_with_what_was_counted_from_row_to_row()
    {
        var program = Build.Load("""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct N(bool Start, Ref<N>? Next);
            [Fact(Combine.Any)] public readonly partial record struct Mark(Ref<N> N);
            [Fact(Combine.Any)] public readonly partial record struct Got(Ref<N> N);
            [Repeat(BoundedBy = "paths")] static class Getting
            {
                [Rule] static Facts<Got> First(Table<Mark> marks) => from m in marks select new Got(m.N);
                [Rule] static Facts<Got> Next(Table<Got> all) => from one in all from next in one.N.Next select new Got(next);
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Getting)])]
            public static class S
            {
                [Rule] static Facts<Mark> Plainly(Table<N> ns) => from n in ns.Rows where n.Start && n.Next == null select new Mark(n);
                [Rule] static Facts<Mark> Third(Table<N> ns) => from one in (from n in ns.Rows where n.Start orderby n select n).Number() where one.Position == 2 select new Mark(one.Row);
            }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Got)])] public static partial class Paths;
            public static class Host
            {
                public static object Fill(int seed)
                {
                    var random = new System.Random(seed);
                    var input = new Paths.Input();
                    var all = input.N.Reserve(40);
                    for (var i = 0; i < 40; i++) input.N[all[i]] = new(random.Next(3) == 0, random.Next(4) == 0 ? null : all[random.Next(40)]);
                    return input;
                }
            }
            """);
        var (type, fill) = (program.GetType("Paths")!, program.GetType("Host")!.GetMethod("Fill")!);
        for (var seed = 0; seed < 20; seed++)
        {
            var input = fill.Invoke(null, [seed])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            Agreement.Check(type, expected, seed);
            foreach (var device in seed < 4 ? Devices.For(15) : Devices.For(15).Where(d => d.Name.Contains("core"))) Agreement.SameSolved(type, input, expected, device, $"seed {seed}, {device.Name}");
        }
    }

    /// <summary>
    /// Rules of a repeat go over rows of finished facts that are chosen beforehand. These are not where they are in their table, and two rules can
    /// go over the same.
    /// </summary>
    [Fact]
    public void Rules_that_choose_from_finished_facts_agree()
    {
        var program = Build.Load("""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct N(bool Start, int Kind);
            [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To, int Number);
            [Fact(Combine.Any)] public readonly partial record struct Link(Ref<N> From, Ref<N> To, int Number);
            [Fact(Combine.Any)] public readonly partial record struct Way(Ref<N> From, Ref<N> To);
            [Fact(Combine.Any)] public readonly partial record struct Turn(Ref<N> N, int Kind);
            [Fact(Combine.Any)] public readonly partial record struct Got(Ref<N> N);
            [Repeat(BoundedBy = "paths")] static class Turning
            {
                [Rule] static Facts<Turn> First(Table<N> ns) => from n in ns.Rows where n.Start select new Turn(n, n.Kind);
                [Rule] static Facts<Turn> Next(Table<Link> links, Table<Turn> turns) =>
                    from l in links where l.Number % 3 != 1 join t in turns on l.From equals t.N where t.Kind != l.Number select new Turn(l.To, t.Kind);
                [Rule] static Facts<Turn> Back(Table<Turn> turns, Table<Link> links) =>
                    from t in turns join l in (from l in links where l.Number == 1 select l) on t.N equals l.From select new Turn(l.To, l.Number);
            }
            [Repeat(BoundedBy = "paths")] static class Getting
            {
                [Rule] static Facts<Got> First(Table<Turn> turns) => from t in turns where t.Kind == 2 select new Got(t.N);
                [Rule] static Facts<Got> Next(Table<L> ls, Table<Way> ways) => from l in ls where l.From.Got join w in ways on l.To equals w.From select new Got(w.To);
            }
            [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(Turning), typeof(Getting)])]
            public static class S
            {
                [Rule] static Facts<Link> Links(Table<L> ls) => from l in ls select new Link(l.From, l.To, l.Number);
                [Rule] static Facts<Way> Ways(Table<L> ls) => from l in ls where l.Number == 0 select new Way(l.From, l.To);
                [Rule] static Facts<Way> WaysBack(Table<L> ls) => from l in ls where l.Number == 1 select new Way(l.To, l.From);
            }
            [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(Turn), typeof(Got)])] public static partial class Chooses;
            public static class Host
            {
                public static object Fill(int seed)
                {
                    var random = new System.Random(seed);
                    var input = new Chooses.Input();
                    var size = 2 + 3 * seed;
                    var all = input.N.Reserve(size);
                    for (var i = 0; i < size; i++) input.N[all[i]] = new(random.Next(5) == 0, random.Next(4));
                    for (var i = 0; i < 2 * size; i++) input.L.Add(new(all[random.Next(size)], all[random.Next(size)], random.Next(5)));
                    return input;
                }
            }
            """);
        var (type, fill) = (program.GetType("Chooses")!, program.GetType("Host")!.GetMethod("Fill")!);
        for (var seed = 0; seed < 30; seed++)
        {
            var input = fill.Invoke(null, [seed])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(100))
            {
                Agreement.Same(type, expected, Agreement.Run(type, input, device), $"seed {seed}, {device.Name}");
                Agreement.SameSolved(type, input, expected, device, $"seed {seed}, {device.Name}");
            }
        }
    }

    /// <summary>
    /// Two rules of a repeat look up the same table by the same key, one from facts that were known before it and one from those that it makes.
    /// One of them puts the rows into buckets for both, and the other has to find them there.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Rules_that_share_what_one_of_them_looks_up_agree()
    {
        var program = Build.Load("""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct M(bool Start);
            [Table] public readonly partial record struct Call(Ref<M> From, Ref<M> To);
            [Table] public readonly partial record struct Mention(Ref<M> From, Ref<M> Type);
            [Fact(Combine.Any)] public readonly partial record struct Again(Ref<M> M);
            [Fact(Combine.Any)] public readonly partial record struct Taken(Ref<M> M);
            [Repeat(BoundedBy = "how long a chain of calls is")] static class Recopying
            {
                [Rule] static Facts<Again> First(Table<M> all) => from m in all.Rows where m.Start select new Again(m);
                [Rule] static Facts<Again> Called(Table<Again> all, Table<Call> calls) => from one in all join call in calls.Rows on one.M equals call.From select new Again(call.To);
            }
            [Repeat(BoundedBy = "how deep types are inside each other")] static class TakenAlong
            {
                [Rule] static Facts<Taken> OfCopies(Table<Again> all, Table<Mention> mentions) => from one in all join said in mentions.Rows on one.M equals said.From select new Taken(said.Type);
                [Rule] static Facts<Taken> OfTypes(Table<Taken> all, Table<Mention> mentions) => from one in all join said in mentions.Rows on one.M equals said.From select new Taken(said.Type);
            }
            [Stage(Reads = [typeof(M), typeof(Call), typeof(Mention)], Rules = [typeof(Recopying), typeof(TakenAlong)])] public static class S;
            [Pipeline(Inputs = [typeof(M), typeof(Call), typeof(Mention)], Stages = [typeof(S)], Outputs = [typeof(Again), typeof(Taken)])] public static partial class Shares;
            public static class Host
            {
                public static object Fill(int seed)
                {
                    var random = new System.Random(seed);
                    var input = new Shares.Input();
                    var size = 2 + 7 * seed;
                    var all = input.M.Reserve(size);
                    for (var i = 0; i < size; i++) input.M[all[i]] = new(random.Next(6) == 0);
                    for (var i = 0; i < size; i++) input.Call.Add(new(all[random.Next(size)], all[random.Next(size)]));
                    for (var i = 0; i < 2 * size; i++) input.Mention.Add(new(all[random.Next(size)], all[random.Next(size)]));
                    return input;
                }
            }
            """);
        var (type, fill) = (program.GetType("Shares")!, program.GetType("Host")!.GetMethod("Fill")!);
        for (var seed = 0; seed < 30; seed++)
        {
            var input = fill.Invoke(null, [seed])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(100))
            {
                Agreement.Same(type, expected, Agreement.Run(type, input, device), $"seed {seed}, {device.Name}");
                Agreement.SameSolved(type, input, expected, device, $"seed {seed}, {device.Name}");
            }
        }
    }

    /// <summary>
    /// What finds the rows of a growing fact gets longer with it, sometimes with room to spare and sometimes with none. However many rows come in
    /// each round, every one must be found, and once.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Rows_are_found_however_many_come_at_a_time()
    {
        var program = Build.Load("""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct Comes(int Round, int Group, int Number);
            [Table] public readonly partial record struct Follows(int Round, int After);
            [Fact(Combine.Any)] public readonly partial record struct Turn(int Round);
            [Fact(Combine.Any)] public readonly partial record struct There(int Group, int Number);
            [Fact(Combine.Any)] public readonly partial record struct Seen(int Round, int Number);
            [Repeat(BoundedBy = "how many rounds there are")]
            static class Coming
            {
                [Rule] static Facts<Turn> First(Table<Follows> all) => from one in all where one.Round == 0 select new Turn(0);
                [Rule] static Facts<Turn> Next(Table<Turn> turns, Table<Follows> all) => from turn in turns join one in all on turn.Round equals one.Round select new Turn(one.After);
                [Rule] static Facts<There> Rows(Table<Turn> turns, Table<Comes> all) => from turn in turns join one in all on turn.Round equals one.Round select new There(one.Group, one.Number);
                [Rule] static Facts<Seen> See(Table<Turn> turns, Table<There> all) => from turn in turns join one in all on turn.Round % 7 equals one.Group select new Seen(turn.Round, one.Number);
            }
            [Stage(Reads = [typeof(Comes), typeof(Follows)], Rules = [typeof(Coming)])] public static class S;
            [Pipeline(Inputs = [typeof(Comes), typeof(Follows)], Stages = [typeof(S)], Outputs = [typeof(Seen)])] public static partial class Grows;
            public static class Host
            {
                public static object Fill(int seed)
                {
                    var random = new System.Random(seed);
                    var input = new Grows.Input();
                    var (rounds, number) = (random.Next(3, 14), 0);
                    for (var round = 0; round < rounds; round++)
                        for (var i = random.Next(seed % 10 == 9 ? 4000 : random.Next(4) == 0 ? 200 : 40); i > 0; i--) input.Comes.Add(new(round, random.Next(9), number++));
                    for (var round = 0; round < rounds; round++) input.Follows.Add(new(round, round + 1));
                    return input;
                }
            }
            """);
        var (type, fill) = (program.GetType("Grows")!, program.GetType("Host")!.GetMethod("Fill")!);
        for (var seed = 0; seed < 60; seed++)
        {
            var input = fill.Invoke(null, [seed])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.For(15))
            {
                Agreement.Same(type, expected, Agreement.Run(type, input, device), $"seed {seed}, {device.Name}");
                Agreement.SameSolved(type, input, expected, device, $"seed {seed}, {device.Name}");
            }
        }
    }

    static readonly Lazy<System.Reflection.Assembly> Closing = new(() => Build.Load("""
        using Canopy;
        using System.Linq;
        [Table] public readonly partial record struct Edge(int From, int To, int Color);
        [Table] public readonly partial record struct Place(int Number);
        [Table] public readonly partial record struct Way(Ref<Place> From, Ref<Place> To);
        [Fact(Combine.Any)] public readonly partial record struct Path(int From, int To);
        [Fact(Combine.Any)] public readonly partial record struct Colored(int From, int To, int Color);
        [Fact(Combine.Any)] public readonly partial record struct Wide(long Both);
        [Fact(Combine.Union)] public readonly partial record struct Reaches(Ref<Place> From, Ref<Place> To);
        [Fact(Combine.Any)] public readonly partial record struct Reached(Ref<Place> At);

        // New facts meet old ones, and each other, in lists that grow with them.
        [Repeat(BoundedBy = "the longest path")]
        static class Doubling
        {
            [Rule] static Facts<Path> First(Table<Edge> edges) => from edge in edges select new Path(edge.From, edge.To);
            [Rule] static Facts<Path> Further(Table<Path> ones, Table<Path> others) => from one in ones join other in others on one.To equals other.From select new Path(one.From, other.To);
            [Rule] static Facts<Wide> Both(Table<Path> paths) => from path in paths where path.To % 3 == 0 select new Wide(((long)path.From << 33) + path.To);
        }

        [Repeat(BoundedBy = "the longest path")]
        static class Coloring
        {
            [Rule] static Facts<Colored> First(Table<Edge> edges) => from edge in edges select new Colored(edge.From, edge.To, edge.Color);
            [Rule] static Facts<Colored> Further(Table<Colored> ones, Table<Edge> edges) => from one in ones join edge in edges on one.To equals edge.From select new Colored(one.From, edge.To, (one.Color + edge.Color) % 5);
        }

        [Repeat(BoundedBy = "the longest path")]
        static class Reaching
        {
            [Rule] static Facts<Reaches> First(Table<Way> ways) => from way in ways select new Reaches(way.From, way.To);
            [Rule] static Facts<Reaches> Further(Table<Way> ways) => from way in ways from to in way.To.Reaches select new Reaches(way.From, to);
            [Rule] static Facts<Reached> Some(Table<Place> places) => from place in places.Rows from to in place.Reaches where to.Number % 2 == 0 select new Reached(to);
        }

        [Stage(Reads = [typeof(Edge)], Rules = [typeof(Doubling), typeof(Coloring)])] public static class S;
        [Pipeline(Inputs = [typeof(Edge)], Stages = [typeof(S)], Outputs = [typeof(Path), typeof(Colored), typeof(Wide)])] public static partial class Closed;
        [Stage(Reads = [typeof(Place), typeof(Way)], Rules = [typeof(Reaching)])] public static class T;
        [Pipeline(Inputs = [typeof(Place), typeof(Way)], Stages = [typeof(T)], Outputs = [typeof(Reaches), typeof(Reached)])] public static partial class Gone;
        public static class Host
        {
            public static object Edges((int From, int To)[] edges)
            {
                var input = new Closed.Input();
                foreach (var (from, to) in edges) input.Edge.Add(new(from, to, (from ^ to) & 3));
                return input;
            }

            public static object Ways(int size, (int From, int To)[] ways)
            {
                var input = new Gone.Input();
                var places = input.Place.Reserve(size);
                for (var i = 0; i < size; i++) input.Place[places[i]] = new(i);
                foreach (var (from, to) in ways) input.Way.Add(new(places[from], places[to]));
                return input;
            }
        }
        """));

    /// <summary>
    /// Results alone do not show whether a closure was found as one, and twice such a method was lost without a sound: on a processor a command finds it, on
    /// a card the flow that finds the facts is told of it.
    /// </summary>
    [Fact]
    public void Closures_are_found_as_closures()
    {
        var type = Build.Load("""
            [Table] public readonly partial record struct Edge(int From, int To);
            [Fact(Combine.Any)] public readonly partial record struct Path(int From, int To);
            [Repeat(BoundedBy = "the longest path")]
            static class Reaching
            {
                [Rule] static Facts<Path> First(Table<Edge> edges) => from edge in edges select new Path(edge.From, edge.To);
                [Rule] static Facts<Path> Further(Table<Path> paths, Table<Edge> edges) => from path in paths join edge in edges on path.To equals edge.From select new Path(path.From, edge.To);
            }
            [Stage(Reads = [typeof(Edge)], Rules = [typeof(Reaching)])] public static class S;
            [Pipeline(Inputs = [typeof(Edge)], Stages = [typeof(S)], Outputs = [typeof(Path)])] public static partial class P;
            """).GetType("P")!;
        var make = ((string[])["Solution", "Program"])
            .Select(name => type.GetProperty(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?.GetValue(null))
            .OfType<Func<ParallelProgram>>().First();
        var program = make();
        Assert.Contains(CommandProgramTests.Inside(program.CpuSchedule.Commands), c => c is Close);
        Assert.Contains(CommandProgramTests.Inside(program.CudaSchedule.Commands), c => c is Flow { Closure.Length: > 0 });
        Assert.Contains(CommandProgramTests.Inside(program.WebGpuSchedule.Commands), c => c is Advance { Closure.Length: > 0 });
    }

    /// <summary>
    /// Closures of all shapes, whose tables become many times as large as they begin: long ways, on which few facts are new at a time, places with so
    /// many ways that a single fact leads to very many, and those where everything meets everything.
    /// </summary>
    [Theory]
    [InlineData("a long way")]
    [InlineData("many short ways")]
    [InlineData("very many from one")]
    [InlineData("very many through one")]
    [InlineData("a circle")]
    [InlineData("anywhere")]
    [InlineData("at the ends of all numbers")]
    [Trait("Takes", "Long")]
    public void Closures_of_every_shape_agree(string shape)
    {
        var random = new Random(5);
        (int From, int To)[] edges = shape switch
        {
            "a long way" => [.. Enumerable.Range(0, 260).Select(i => (i, i + 1))],
            "many short ways" => [.. Enumerable.Range(0, 6000).Where(i => i % 6 != 5).Select(i => (i, i + 1))],
            "very many from one" => [.. Enumerable.Range(0, 20).Select(i => (i, i + 1)), .. Enumerable.Range(21, 9000).Select(i => (20, i))],
            "very many through one" => [.. Enumerable.Range(1, 250).SelectMany(i => new[] { (i, 0), (0, i + 1000) })],
            "a circle" => [.. Enumerable.Range(0, 150).Select(i => (i, (i + 1) % 150))],
            "anywhere" => [.. Enumerable.Range(0, 400).Select(_ => (random.Next(200), random.Next(200)))],

            // As 64 bits these are what a place says when it has nothing.
            _ => [(-1, -1), (-1, -2), (-2, -1), (0, 0), (0, -1), (-1, 0), (int.MaxValue, int.MinValue), (int.MinValue, int.MaxValue), (-2, 7)],
        };
        Agree("Closed", "Edges", [edges]);
        if (edges.All(e => e is { From: >= 0, To: >= 0 })) Agree("Gone", "Ways", [edges.Max(e => Math.Max(e.From, e.To)) + 1, edges]);

        void Agree(string pipeline, string fill, object[] with)
        {
            var type = Closing.Value.GetType(pipeline)!;
            var input = Closing.Value.GetType("Host")!.GetMethod(fill)!.Invoke(null, with)!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.Parallel)
            {
                if (device is not Canopy.Cuda.CudaDevice card)
                {
                    Agreement.SameSolved(type, input, expected, device, $"{shape}, {device.Name}");
                    continue;
                }

                // More than once, because what a card learned of a program changes the next run, and because its threads never do the same twice. When a kernel
                // must end soon, whatever its threads are in the middle of has to go on in the next one.
                var usual = card.LongestKernel;
                foreach (var longest in (ulong[])[usual, usual, usual, 100_000, 30_000])
                {
                    card.LongestKernel = longest;
                    Agreement.SameSolved(type, input, expected, device, $"{shape}, {device.Name}, {longest} ns");
                }

                card.LongestKernel = usual;
            }
        }
    }

    static readonly Lazy<System.Reflection.Assembly> Along = new(() => Build.Load("""
        using Canopy;
        using System.Linq;
        [Table] public readonly partial record struct Edge(int From, int To);
        [Fact(Combine.Any)] public readonly partial record struct Path(int From, int To);
        [Fact(Combine.Any)] public readonly partial record struct Into(int To, int From);

        [Repeat(BoundedBy = "the longest path")]
        static class Going
        {
            [Rule] static Facts<Path> First(Table<Edge> edges) => from edge in edges select new Path(edge.From, edge.To);
            [Rule] static Facts<Path> Further(Table<Path> paths, Table<Edge> edges) => from path in paths join edge in edges on path.To equals edge.From select new Path(path.From, edge.To);
        }

        // The start is the second column here.
        [Repeat(BoundedBy = "the longest path")]
        static class Coming
        {
            [Rule] static Facts<Into> First(Table<Edge> edges) => from edge in edges select new Into(edge.To, edge.From);
            [Rule] static Facts<Into> Further(Table<Into> paths, Table<Edge> edges) => from edge in edges join path in paths on edge.From equals path.To select new Into(edge.To, path.From);
        }

        [Stage(Reads = [typeof(Edge)], Rules = [typeof(Going)])] public static class S;
        [Stage(Reads = [typeof(Edge)], Rules = [typeof(Coming)])] public static class T;
        [Pipeline(Inputs = [typeof(Edge)], Stages = [typeof(S)], Outputs = [typeof(Path)])] public static partial class Forward;
        [Pipeline(Inputs = [typeof(Edge)], Stages = [typeof(T)], Outputs = [typeof(Into)])] public static partial class Backward;
        public static class Host
        {
            public static object Forwards((int From, int To)[] edges)
            {
                var input = new Forward.Input();
                foreach (var (from, to) in edges) input.Edge.Add(new(from, to));
                return input;
            }

            public static object Backwards((int From, int To)[] edges)
            {
                var input = new Backward.Input();
                foreach (var (from, to) in edges) input.Edge.Add(new(from, to));
                return input;
            }
        }
        """));

    /// <summary>
    /// Closures of one link at a time, which a card finds as rows of bits if there are several links for each place and many places, and in lists otherwise: dense ones, where
    /// nearly everything reaches everything, small ones, and sparse ones, whose rows of bits would be nearly empty. All give the facts of the simple version, in its order.
    /// </summary>
    [Theory]
    [InlineData("dense")]
    [InlineData("dense with circles and negative numbers")]
    [InlineData("sparse")]
    [InlineData("dense but small")]
    [InlineData("sparse and too large for bits")]
    [Trait("Takes", "Long")]
    public void Closures_along_links_agree_on_dense_and_sparse_graphs(string shape)
    {
        var random = new Random(9);
        (int From, int To)[] edges = shape switch
        {
            "dense" => [.. Enumerable.Range(0, 16000).Select(_ => (random.Next(1500), random.Next(1500))).Where(e => e.Item1 < e.Item2)],
            "dense with circles and negative numbers" => [.. Enumerable.Range(0, 6000).Select(_ => (random.Next(-550, 550), random.Next(-550, 550)))],
            "dense but small" => [.. Enumerable.Range(0, 6000).Select(_ => (random.Next(200), random.Next(200)))],
            "sparse" => [.. Enumerable.Range(0, 3000).Where(i => i % 4 != 3).Select(i => (i * 977, (i + 1) * 977))],
            _ => [.. Enumerable.Range(0, 90_000).Where(i => i % 3 != 2).Select(i => (i, i + 1))],
        };
        foreach (var (pipeline, fill) in new[] { ("Forward", "Forwards"), ("Backward", "Backwards") })
        {
            var type = Along.Value.GetType(pipeline)!;
            var input = Along.Value.GetType("Host")!.GetMethod(fill)!.Invoke(null, [edges])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in Devices.Parallel)
                Agreement.SameSolved(type, input, expected, device, $"{shape}, {pipeline}, {device.Name}");
        }
    }

    /// <summary>
    /// Three facts that grow from each other, as in the points-to rules of Graspan (Wang and others, ASPLOS 2017). Once a run has had enough memory, each later one
    /// with its options has, though it is told how much the first had in use and not how its tables got there.
    /// </summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Runs_after_one_that_had_enough_memory_have_enough_too()
    {
        var program = Build.Load("""
            [Table] public readonly partial record struct Assign(int A, int B);
            [Table] public readonly partial record struct Deref(int A, int B);
            [Fact(Combine.Any)] public readonly partial record struct Flow(int X, int Y);
            [Fact(Combine.Any)] public readonly partial record struct Alias(int X, int Y);
            [Fact(Combine.Any)] public readonly partial record struct Mem(int X, int Y);
            [Repeat(BoundedBy = "the pairs of numbers there are")]
            static class Points
            {
                [Rule] static Facts<Flow> Given(Table<Assign> all) => from a in all select new Flow(a.A, a.B);
                [Rule] static Facts<Flow> First(Table<Assign> all) => from a in all select new Flow(a.A, a.A);
                [Rule] static Facts<Flow> Second(Table<Assign> all) => from a in all select new Flow(a.B, a.B);
                [Rule] static Facts<Mem> FirstM(Table<Assign> all) => from a in all select new Mem(a.A, a.A);
                [Rule] static Facts<Mem> SecondM(Table<Assign> all) => from a in all select new Mem(a.B, a.B);
                [Rule] static Facts<Flow> Through(Table<Flow> a, Table<Flow> b) => from f in a join g in b on f.Y equals g.X select new Flow(f.X, g.Y);
                [Rule] static Facts<Flow> ByMemory(Table<Assign> all, Table<Mem> ms) => from a in all join m in ms on a.B equals m.X select new Flow(a.A, m.Y);
                [Rule] static Facts<Mem> Same(Table<Deref> d, Table<Alias> v, Table<Deref> e) => from p in d join a in v on p.A equals a.X join q in e on a.Y equals q.A select new Mem(p.B, q.B);
                [Rule] static Facts<Alias> Both(Table<Flow> a, Table<Flow> b) => from f in a join g in b on f.X equals g.X select new Alias(f.Y, g.Y);
                [Rule] static Facts<Alias> Across(Table<Flow> a, Table<Mem> ms, Table<Flow> b) => from f in a join m in ms on f.X equals m.X join g in b on m.Y equals g.X select new Alias(f.Y, g.Y);
            }
            [Stage(Reads = [typeof(Assign), typeof(Deref)], Rules = [typeof(Points)])] public static class S;
            [Pipeline(Inputs = [typeof(Assign), typeof(Deref)], Stages = [typeof(S)], Outputs = [typeof(Flow), typeof(Alias), typeof(Mem)])] public static partial class P;
            public static class Host
            {
                public static P.Input Fill(int nodes, int size)
                {
                    var (input, random) = (new P.Input(), new System.Random(1));
                    for (var i = 0; i < nodes; i++)
                    {
                        var first = i / size * size;
                        if (i > first && random.Next(100) < 80) input.Assign.Add(new(i, random.Next(first, i)));
                        if (random.Next(1000) < 8) input.Assign.Add(new(i, random.Next(nodes)));
                        if (random.Next(100) < 60) input.Deref.Add(new(i, random.Next(first, System.Math.Min(first + size, nodes))));
                    }

                    return input;
                }

                public static string Run(P.Input input, Device device, int runs)
                {
                    var (options, said, tries) = (new RunOptions { Memory = 3L << 30 }, "", 0);
                    for (var i = 0; i < runs;)
                    {
                        var result = P.Run(input, device, options);
                        options = result.Next ?? options;

                        // Other tests may fill the card at the same time, and then it says no for a moment. That is no lack of memory that this one had.
                        var isRefused = result.Status == RunStatus.NeedsMoreRoom && result.Problem!.Contains("had no memory left");
                        if (i == 0 && result.IsBeyondDevice) return "beyond";
                        if (result.Status != RunStatus.Done && (++tries > 20 || (i > 0 && !isRefused))) return $"run {i} after one that was done: {result.Status} {result.Problem}";
                        if (result.Status != RunStatus.Done) continue;
                        said = $"{result.Output!.Flow.Count} {result.Output.Alias.Count} {result.Output.Mem.Count}";
                        i++;
                    }

                    return said;
                }
            }
            """);
        var host = program.GetType("Host")!;
        foreach (var nodes in (int[])[400, 1200, 2500])
        {
            var input = host.GetMethod("Fill")!.Invoke(null, [nodes, 40])!;
            var expected = (string)host.GetMethod("Run")!.Invoke(null, [input, Device.Cores, 1])!;
            foreach (var device in Devices.Parallel.Where(d => d.Backend != Backend.Cpu))
            {
                var said = (string)host.GetMethod("Run")!.Invoke(null, [input, device, 5])!;

                // A small card that cannot hold the run says so, and then there is no run after it.
                if (said == "beyond" && nodes > 1200 && device.Backend == Backend.WebGpu) continue;
                Assert.True(said == expected, $"{nodes} numbers, {device.Backend}, {device.Name}: {said}, expected {expected}");
            }
        }
    }

    /// <summary>
    /// Every way leads through one place, so that a card finds more facts at the same moment than its first table has places. Threads that have claimed one
    /// wait for those of their group that look for one, and those have to find out by themselves that there is none. No closure is found as bits here.
    /// </summary>
    [Theory]
    [InlineData(300)]
    [InlineData(1000)]
    [InlineData(2000)]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void More_facts_at_once_than_a_table_has_places_are_found(int ends)
    {
        (int From, int To)[] edges = [.. Enumerable.Range(0, ends).SelectMany(i => new[] { (i, 1_000_000), (1_000_000, 2_000_000 + i) })];
        foreach (var (pipeline, fill) in new[] { ("Forward", "Forwards"), ("Backward", "Backwards") })
        {
            var type = Along.Value.GetType(pipeline)!;
            var input = Along.Value.GetType("Host")!.GetMethod(fill)!.Invoke(null, [edges])!;
            var expected = Agreement.Run(type, input, Device.Cores);
            Devices.WithOwn(library =>
            {
                foreach (var device in Devices.On(library).Where(d => d.Backend != Backend.Cpu))
                {
                    if (device is Canopy.Cuda.CudaDevice card) card.Bounds = Canopy.Cuda.CudaBounds.Usual with { CloseAfter = int.MaxValue, FlowRows = 64 };
                    Agreement.SameSolved(type, input, expected, device, $"{ends} ends, {pipeline}, {device.Name}");
                }
            });
        }
    }

    /// <summary>
    /// The same graphs, with several links for each place as rows of bits need, on devices whose bounds let them be taken however few links and facts there are. Ways of
    /// hundreds of places, each of which needs the next few, are gone through by the one workgroup that makes them ready, level after level.
    /// </summary>
    [Theory]
    [InlineData("no rows")]
    [InlineData("only circles")]
    [InlineData("one circle")]
    [InlineData("a long way of places that need the next ones")]
    [InlineData("very many through one")]
    [InlineData("values far apart, some negative")]
    [Trait("Needs", "Cards")]
    [Trait("Takes", "Long")]
    public void Closures_as_bits_agree(string shape)
    {
        var random = new Random(11);
        (int From, int To)[] edges = shape switch
        {
            "no rows" => [],
            "only circles" => [.. Enumerable.Range(0, 600).SelectMany(i => Enumerable.Range(1, 5).Select(k => (i, i / 6 * 6 + (i + k) % 6)))],
            "one circle" => [.. Enumerable.Range(0, 260).SelectMany(i => Enumerable.Range(1, 5).Select(k => (i, (i + k) % 260)))],
            "a long way of places that need the next ones" => [.. Enumerable.Range(0, 320).SelectMany(i => Enumerable.Range(1, 5).Where(k => i + k < 320).Select(k => (i, i + k)))],
            "very many through one" => [.. Enumerable.Range(1, 300).SelectMany(i => new[] { (i, 0), (0, i + 300) }), .. Enumerable.Range(0, 3000).Select(_ => (random.Next(1, 301), random.Next(301, 601)))],
            _ => [.. Enumerable.Range(0, 2000).Select(_ => ((random.Next(200) - 100) * 1_000_003, (random.Next(200) - 100) * 1_000_003))],
        };
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library))
            {
                // The rounds give way to rows of bits at once, beyond as many facts as there are links, beyond four times as many, or never.
                if (device is not (Canopy.WebGpu.GpuDevice or Canopy.Cuda.CudaDevice)) continue;
                foreach (var (pipeline, fill) in new[] { ("Forward", "Forwards"), ("Backward", "Backwards") })
                {
                    var type = Along.Value.GetType(pipeline)!;
                    var input = Along.Value.GetType("Host")!.GetMethod(fill)!.Invoke(null, [edges])!;
                    var expected = Agreement.Run(type, input, Device.Scalar);
                    foreach (var after in (int[])[0, 1, 4, int.MaxValue])
                    {
                        if (device is Canopy.WebGpu.GpuDevice gpu) gpu.Bounds = gpu.Bounds with { CloseAfter = after };
                        if (device is Canopy.Cuda.CudaDevice card) card.Bounds = card.Bounds with { CloseAfter = after };
                        Agreement.SameSolved(type, input, expected, device, $"{shape}, {pipeline}, after {after}, {device.Name}");
                    }
                }
            }
        });
    }

    /// <summary>
    /// Rows of bits on the processor are as long as the part of the graph that their node is in needs: many small parts and one too large for a line of
    /// memory, with circles in them, whose values lie among each other.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Closures_of_many_parts_agree_as_bits_on_cores()
    {
        var random = new Random(5);
        const int Large = 1500, Parts = 400;
        (int From, int To)[] edges =
        [
            .. Enumerable.Range(0, 4 * Large).Select(_ => (random.Next(Large) * Parts, random.Next(Large) * Parts)),
            .. Enumerable.Range(1, Parts - 1).SelectMany(part => Enumerable.Range(0, 3 * (part % 7 + 2)).Select(_ => (random.Next(part % 90 + 2) * Parts + part, random.Next(part % 90 + 2) * Parts + part))),
        ];
        var bounds = Canopy.Cpu.CpuBounds.Usual with { CloseLinks = 0, CloseSetup = 0, ClosePrice = int.MaxValue, CloseShare = 1 };
        foreach (var (pipeline, fill) in new[] { ("Forward", "Forwards"), ("Backward", "Backwards") })
        {
            var type = Along.Value.GetType(pipeline)!;
            var input = Along.Value.GetType("Host")!.GetMethod(fill)!.Invoke(null, [edges])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var cores in (int[])[1, 3, 16])
                Agreement.SameSolved(type, input, expected, new Canopy.Cpu.CpuDevice(new(cores, 64) { Bounds = bounds }), $"{pipeline}, {cores} cores");
        }
    }

    /// <summary>A closure whose rows of bits would take more than an eighth of the memory that the host allows goes by lists.</summary>
    [Fact]
    [Trait("Needs", "Cards")]
    public void Closures_without_room_for_bits_take_lists()
    {
        (int From, int To)[] edges = [.. Enumerable.Range(0, 150).SelectMany(c => Enumerable.Range(0, 20).SelectMany(i => Enumerable.Range(i + 1, 19 - i).Select(j => (20 * c + i, 20 * c + j))))];
        var type = Along.Value.GetType("Forward")!;
        var input = Along.Value.GetType("Host")!.GetMethod("Forwards")!.Invoke(null, [edges])!;
        var expected = Agreement.Run(type, input, Device.Scalar);
        Devices.WithOwn(library =>
        {
            foreach (var device in Devices.On(library))
            {
                if (device is not Canopy.WebGpu.GpuDevice gpu) continue;
                gpu.Bounds = gpu.Bounds with { CloseAfter = 0 };
                var (result, status, problem) = Agreement.TryRun(type, input, device, 16 << 20);
                Assert.True(status == RunStatus.Done, $"{device.Name}: {status} {problem}");
                Agreement.Same(type, expected, result, device.Name);
            }
        });
    }

    static readonly Lazy<System.Reflection.Assembly> Improving = new(() => Build.Load("""
        using Canopy;
        using System;
        using System.Linq;
        [Table] public readonly partial record struct Place(int Of);
        [Table] public readonly partial record struct Way(Ref<Place> From, Ref<Place> To, int Cost);

        [Fact(Combine.Min)] public readonly partial record struct Least(int From, int To, int Cost);
        [Fact(Combine.Max)] public readonly partial record struct Widest(Ref<Place> To, long Width);
        [Fact(Combine.Min)] public readonly partial record struct First(Ref<Place> From, Ref<Place> Reached);
        [Fact(Combine.Max)] public readonly partial record struct Steps(int Of, uint Number);
        [Fact(Combine.Any)] public readonly partial record struct Near(Ref<Place> Of);

        // One fact is found by both of its keys and the others by rows, some rules read two of them, and one is only looked at at the end.
        [Repeat(BoundedBy = "costs that only add up, and widths that are least of others")]
        static class Going
        {
            [Rule] static Facts<Least> Begin(Table<Way> ways) => from way in ways select new Least(way.From.Of, way.To.Of, way.Cost);
            [Rule] static Facts<Least> Double(Table<Least> all) => from a in all join b in all on a.To equals b.From select new Least(a.From, b.To, Arithmetic.AddSaturating(a.Cost, b.Cost));
            [Rule] static Facts<Widest> Start(Table<Place> places) => from place in places.Rows where place.Of == 0 select new Widest(place, 1L << 40);
            [Rule] static Facts<Widest> Pass(Table<Widest> all, Table<Way> ways) => from one in all join way in ways on one.To equals way.From select new Widest(way.To, Math.Min(one.Width, way.Cost * 5_000_000_000L));
            [Rule] static Facts<First> Own(Table<Place> places) => from place in places.Rows select new First(place, place);
            [Rule] static Facts<First> Back(Table<First> all, Table<Way> ways) => from one in all join way in ways on one.From equals way.To select new First(way.From, one.Reached);
            [Rule] static Facts<Near> Close(Table<Least> all, Table<Place> places) => from place in places.Rows join one in all on place.Of equals one.To where one.Cost < 30 select new Near(place);
            [Rule] static Facts<Steps> Count(Table<Near> near, Table<Widest> all) => from place in near join one in all on place.Of equals one.To select new Steps(place.Of.Of % 7, (uint)place.Of.Of);
        }
        [Stage(Reads = [typeof(Place), typeof(Way)], Rules = [typeof(Going)])] public static class S;
        [Pipeline(Inputs = [typeof(Place), typeof(Way)], Stages = [typeof(S)], Outputs = [typeof(Least), typeof(Widest), typeof(First), typeof(Steps), typeof(Near)])] public static partial class Improved;
        public static class Host
        {
            public static object Fill((int From, int To, int Cost)[] ways, int size)
            {
                var input = new Improved.Input();
                var places = input.Place.Reserve(size);
                for (var i = 0; i < size; i++) input.Place[places[i]] = new(i);
                foreach (var (from, to, cost) in ways) input.Way.Add(new(places[from], places[to], cost));
                return input;
            }
        }
        """));

    /// <summary>Facts whose values improve many times before they are final, because the cheap ways are the long ones.</summary>
    [Theory]
    [InlineData("a long way with short cuts")]
    [InlineData("a circle")]
    [InlineData("anywhere")]
    [InlineData("a few")]
    [Trait("Takes", "Long")]
    public void Values_that_improve_agree(string shape)
    {
        var random = new Random(3);
        (int From, int To, int Cost)[] ways = shape switch
        {
            "a long way with short cuts" => [.. Enumerable.Range(0, 119).Select(i => (i, i + 1, 1)), .. Enumerable.Range(0, 60).Select(i => (i, 119 - i, 500 - i)), .. Enumerable.Range(0, 100).Select(i => (i, i + 20, 60))],
            "a circle" => [.. Enumerable.Range(0, 100).Select(i => (i, (i + 1) % 100, 1 + i % 5)), .. Enumerable.Range(0, 100).Select(i => ((i + 7) % 100, i, 900 + i))],
            "anywhere" => [.. Enumerable.Range(0, 450).Select(_ => (random.Next(100), random.Next(100), random.Next(1, 1000)))],
            _ => [(0, 1, 5), (1, 2, 5), (0, 2, 11)],
        };
        var type = Improving.Value.GetType("Improved")!;
        var input = Improving.Value.GetType("Host")!.GetMethod("Fill")!.Invoke(null, [ways, ways.Max(w => Math.Max(w.From, w.To)) + 1])!;
        var expected = Agreement.Run(type, input, Device.Scalar);
        foreach (var device in Devices.Parallel)
        {
            var card = device as Canopy.Cuda.CudaDevice;
            var usual = card?.LongestKernel ?? 0;
            foreach (var longest in card is null ? (ulong[])[0] : [usual, usual, 100_000, 30_000])
            {
                if (card is not null) card.LongestKernel = longest;
                Agreement.SameSolved(type, input, expected, device, $"{shape}, {device.Name}, {longest} ns");
            }

            if (card is not null) card.LongestKernel = usual;
        }
    }

    /// <summary>
    /// A rule in which many rows meet many others several times, through lists. Each row that a thread looks at leads to two more things to do, the next
    /// row of its list and the first of another one, so there is much more to do at the same time than anyone has room for.
    /// </summary>
    [Fact]
    public void Lists_in_lists_in_lists_agree()
    {
        var rules = string.Concat(Enumerable.Range(0, 4).Select(r => $$"""
                [Rule] static Facts<Member> Next{{r}}(Table<Member> all) =>
                    from a in all
                    join b in all on a.Group equals b.Group
                    join c in all on b.Group equals c.Group
                    join d in all on c.Group equals d.Group
                    join e in all on d.Group equals e.Group
                    join f in all on e.Group equals f.Group
                    where a.Of + 2 * b.Of + 3 * c.Of + 5 * d.Of + 7 * e.Of + 11 * f.Of == 29 * a.Of + {{r}}
                    select new Member((a.Group * 3 + b.Of + {{r}}) % 80, (a.Of + f.Of) % 4);

            """));
        var program = Build.Load($$"""
            using Canopy;
            using System.Linq;
            [Table] public readonly partial record struct Seed(int Group, int Of);
            [Fact(Combine.Union)] public readonly partial record struct Member(int Group, int Of);
            [Repeat(BoundedBy = "a few numbers")]
            static class Growing
            {
                [Rule] static Facts<Member> First(Table<Seed> seeds) => from seed in seeds select new Member(seed.Group, seed.Of);
            {{rules}}
            }
            [Stage(Reads = [typeof(Seed)], Rules = [typeof(Growing)])] public static class S;
            [Pipeline(Inputs = [typeof(Seed)], Stages = [typeof(S)], Outputs = [typeof(Member)])] public static partial class Nested;
            public static class Host
            {
                public static object Fill()
                {
                    var input = new Nested.Input();
                    for (var i = 0; i < 160; i++) input.Seed.Add(new(i % 40, i / 40));
                    return input;
                }
            }
            """);
        var type = program.GetType("Nested")!;
        var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, null)!;
        var expected = Agreement.Run(type, input, Device.Scalar);
        foreach (var device in Devices.Parallel) Agreement.SameSolved(type, input, expected, device, device.Name);
    }

    /// <summary>
    /// Many rules of a repeat that use the same long functions. A kernel for CUDA has them only once then, and gives them numbers of every kind, and what may be missing.
    /// </summary>
    [Fact]
    public void Rules_that_share_long_functions_agree()
    {
        const int Rules = 24;
        var steps = string.Concat(Enumerable.Range(0, 40).Select(i => $"x = (x ^ (x << {i % 7 + 1})) * {2 * i + 3} + (flag ? {i} : k); {(i % 20 == 7 ? $"if ((x & {i}) == 0) y = y * 0.5 + {i}; " : "")}flag = !flag || x % {i + 2} == 0;\n"));
        var program = Build.Load($$"""
            using Canopy;
            using System.Linq;
            public readonly record struct Pair(long Low, bool IsOdd, double Part);
            [Table] public readonly partial record struct Seed(int Of, Ref<Seed>? Other);
            [Fact(Combine.Any)] public readonly partial record struct Found(int Of, int Depth, bool IsOdd);
            [Repeat(BoundedBy = "a depth of six")]
            static class Finding
            {
                static Pair Mix(long k, bool flag, double y, int? more)
                {
                    long x = k + (more ?? 7);
            {{steps}}
                    return new Pair(x, flag, y);
                }

                static int Short(int of, int rule) => (int)((Mix(of, rule % 2 == 0, rule * 0.25, rule % 3 == 0 ? of : null).Low & 1023) % 700);
                static bool IsOdd(int of, int rule) => Mix(rule, of % 3 == 0, of, null).IsOdd == Mix(of, true, rule, rule).Part > 3;

                [Rule] static Facts<Found> First(Table<Seed> seeds) => from seed in seeds select new Found(seed.Of, 0, seed.Other is null);
            {{string.Concat(Enumerable.Range(0, Rules).Select(r => $"    [Rule] static Facts<Found> Next{r}(Table<Found> all) => from one in all where one.Depth < 6 && (one.Of + {r}) % 5 == 0 select new Found(Short(one.Of, {r}), one.Depth + 1, IsOdd(one.Of, {r}));\n"))}}
            }
            [Stage(Reads = [typeof(Seed)], Rules = [typeof(Finding)])] public static class S;
            [Pipeline(Inputs = [typeof(Seed)], Stages = [typeof(S)], Outputs = [typeof(Found)])] public static partial class Shared;
            public static class Host
            {
                public static object Fill()
                {
                    var input = new Shared.Input();
                    var all = input.Seed.Reserve(40);
                    for (var i = 0; i < 40; i++) input.Seed[all[i]] = new(i * 17, i % 3 == 0 ? null : all[i / 2]);
                    return input;
                }
            }
            """);
        var type = program.GetType("Shared")!;
        var input = program.GetType("Host")!.GetMethod("Fill")!.Invoke(null, null)!;
        var expected = Agreement.Run(type, input, Device.Scalar);

        // Only CUDA has calls. WebGPU's drivers write all of them out, and AMD's takes 8 s for one of these kernels.
        foreach (var device in Devices.Parallel.Where(d => d is not GpuDevice)) Agreement.SameSolved(type, input, expected, device, device.Name);
    }

    /// <summary>What a repeat makes is merged into what it has, row by row. A kernel that first found which of its rows come twice would pay for it twice.</summary>
    [Fact]
    public void Kernels_of_a_solved_repeat_do_not_look_for_rows_that_come_twice()
    {
        var (compiled, errors) = Build.Compile("""
            [Table] public readonly partial record struct N(bool Start);
            [Table] public readonly partial record struct E(Ref<N> From, Ref<N> To);
            [Fact(Combine.Union)] public readonly partial record struct Sources(Ref<N> Node, Ref<N> Source);
            [Repeat(BoundedBy = "paths")]
            static class Rules
            {
                [Rule] static Facts<Sources> Begin(Table<N> ns) => from n in ns.Rows where n.Start select new Sources(n, n);
                [Rule] static Facts<Sources> Pass(Table<E> es) => from e in es from s in e.From.Sources select new Sources(e.To, s);
            }
            [Stage(Reads = [typeof(N), typeof(E)], Rules = [typeof(Rules)])] public static class S;
            [Pipeline(Inputs = [typeof(N), typeof(E)], Stages = [typeof(S)], Outputs = [typeof(Sources)])] public static partial class Reached;
            """);
        Assert.Empty(errors);
        var kernels = compiled.SyntaxTrees.SelectMany(t => t.ToString().Split('\n')).Where(l => l.Contains("Canopy.Parallel.Produce(")).ToList();
        // Those of the loop are further in than those of the steps around it.
        var around = kernels.Min(l => l.Length - l.TrimStart().Length);
        var inside = kernels.Where(l => l.Length - l.TrimStart().Length > around).ToList();
        Assert.NotEmpty(inside);
        Assert.DoesNotContain(inside, l => l.Contains(", true) {"));
    }

    /// <summary>
    /// On a processor a table takes the facts of a round as a join makes them, many of them twice and some with a better value than the one
    /// that another core has just put there, while the table gets many times as many places. Shortest ways found by joining ways with ways
    /// show all of it.
    /// </summary>
    [Fact]
    [Trait("Takes", "Long")]
    public void Ways_joined_with_ways_take_the_shortest()
    {
        var program = Build.Load("""
            using Canopy;
            [Table] public readonly partial record struct Place(int Number);
            [Table] public readonly partial record struct Way(Ref<Place> From, Ref<Place> To, int Length);
            [Fact(Combine.Min)] public readonly partial record struct Far(Ref<Place> From, Ref<Place> To, int Length);
            [Repeat(BoundedBy = "the longest path")]
            static class Going
            {
                [Rule] static Facts<Far> First(Table<Way> ways) => from way in ways select new Far(way.From, way.To, way.Length);
                [Rule] static Facts<Far> Further(Table<Far> ones, Table<Far> others) => from one in ones join other in others on one.To equals other.From select new Far(one.From, other.To, Arithmetic.AddSaturating(one.Length, other.Length));
            }
            [Stage(Reads = [typeof(Place), typeof(Way)], Rules = [typeof(Going)])] public static class S;
            [Pipeline(Inputs = [typeof(Place), typeof(Way)], Stages = [typeof(S)], Outputs = [typeof(Far)])] public static partial class All;
            public static class Host
            {
                public static object Ways(int count)
                {
                    var input = new All.Input();
                    var places = input.Place.Reserve(count);
                    for (var i = 0; i < count; i++) input.Place[places[i]] = new(i);
                    var random = new System.Random(3);
                    for (var i = 0; i < 3 * count; i++) input.Way.Add(new(places[random.Next(count)], places[random.Next(count)], 1 + random.Next(100)));
                    return input;
                }
            }
            """);
        var type = program.GetType("All")!;
        // A card writes all facts of a round before it sorts out what is known, which are as many as the third power of the places. For 300 of
        // them WebGPU on NVIDIA needs 1.3 GB, where a run has at most 1 GiB there.
        Take(300, Devices.Parallel.Where(d => d is not Canopy.WebGpu.GpuDevice));
        Take(100, Devices.Parallel.OfType<Canopy.WebGpu.GpuDevice>());

        void Take(int places, IEnumerable<Device> devices)
        {
            var input = program.GetType("Host")!.GetMethod("Ways")!.Invoke(null, [places])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in devices) Agreement.SameSolved(type, input, expected, device, device.Name);
        }
    }

    [Fact]
    public void Lengths_of_what_has_parts_and_names_agree()
    {
        // In the kernels of all rules together, one of the lookups needs no list, while the list of another one is made once before the repeat.
        var program = Build.Load("""
            using Canopy;
            [Table] public readonly partial record struct Node(int Parts);
            [Table] public readonly partial record struct Part(Ref<Node> Of, Ref<Node> Child, int Number);
            [Table] public readonly partial record struct Named(Ref<Node> Variable, Ref<Node> Value);
            [Fact(Combine.Max)] public readonly partial record struct Numbered(Ref<Part> Part, int Number);
            [Fact(Combine.Only)] public readonly partial record struct LengthOf(Ref<Node> Node, int Length);
            [Fact(Combine.Only)] public readonly partial record struct LengthUpTo(Ref<Node> Node, int Number, int Length);
            static class Numbering
            {
                [Rule] static Facts<Numbered> All(Table<Part> parts) => from part in parts.Rows select new Numbered(part, part.Number);
            }
            [Repeat(BoundedBy = "how deep nodes are inside each other")]
            static class Measuring
            {
                [Rule] static Facts<LengthOf> Single(Table<Node> nodes) => from node in nodes.Rows where node.Parts == 0 select new LengthOf(node, 1);
                [Rule] static Facts<LengthOf> ByName(Table<Named> names) => from name in names from length in name.Value.LengthOf select new LengthOf(name.Variable, length + 1);
                [Rule] static Facts<LengthUpTo> First(Table<Part> parts) =>
                    from part in parts.Rows from number in part.Numbered where number == 0 from length in part.Child.LengthOf select new LengthUpTo(part.Of, number, length + 1);
                [Rule] static Facts<LengthUpTo> Next(Table<LengthUpTo> all, Table<Part> parts) =>
                    from part in parts.Rows
                    from number in part.Numbered
                    join before in all on new { Node = part.Of, Number = number - 1 } equals new { before.Node, before.Number }
                    from length in part.Child.LengthOf
                    select new LengthUpTo(part.Of, number, before.Length + length);
                [Rule] static Facts<LengthOf> Last(Table<LengthUpTo> all) => from one in all where one.Number == one.Node.Parts - 1 select new LengthOf(one.Node, one.Length);
            }
            [Stage(Reads = [typeof(Part)], Rules = [typeof(Numbering)])] public static class First;
            [Stage(Reads = [typeof(Node), typeof(Part), typeof(Named), typeof(Numbered)], Rules = [typeof(Measuring)])] public static class S;
            [Pipeline(Inputs = [typeof(Node), typeof(Part), typeof(Named)], Stages = [typeof(First), typeof(S)], Outputs = [typeof(LengthOf), typeof(LengthUpTo)])] public static partial class All;
            public static class Host
            {
                // A third of the nodes have no parts, a third are made of earlier ones, and a third are names of earlier ones, which say -1 parts.
                public static object Nodes()
                {
                    const int size = 300;
                    var input = new All.Input();
                    var nodes = input.Node.Reserve(size);
                    var random = new System.Random(3);
                    for (var i = 0; i < size; i++)
                    {
                        var parts = i < 3 || i % 3 != 1 ? 0 : 1 + random.Next(3);
                        input.Node[nodes[i]] = new(i > 3 && i % 3 == 2 ? -1 : parts);
                        for (var j = 0; j < parts; j++) input.Part.Add(new(nodes[i], nodes[random.Next(i)], j));
                        if (i > 3 && i % 3 == 2) input.Named.Add(new(nodes[i], nodes[i - 1]));
                    }

                    return input;
                }
            }
            """);
        var type = program.GetType("All")!;
        var input = program.GetType("Host")!.GetMethod("Nodes")!.Invoke(null, null)!;
        var expected = Agreement.Run(type, input, Device.Scalar);
        foreach (var device in Devices.Parallel) Agreement.SameSolved(type, input, expected, device, device.Name);
    }
}
