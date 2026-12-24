using System.Reflection;
using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Reading;
using Canopy.Compiler.Solving;

namespace CanopyTests;

/// <summary>
/// Section 3.2: a step over states has the fewest states there are. Those that cannot be reached go, and those that nothing tells apart are
/// one, so that a machine with each state several times has as many as a plain minimizer finds, and gives what it gave.
/// </summary>
public class MinimizingTests
{
    const int Letters = 3;

    /// <summary>What two states are together where no states are taken together.</summary>
    static int[][] Alone => [.. Enumerable.Range(0, 4).Select(_ => new int[4])];

    /// <summary>
    /// A machine of states 0 up to <c>Next.Length</c>: what a letter makes of each, what a reader of the state sees, what two states are together,
    /// and what it starts with.
    /// </summary>
    sealed record Machine(int[][] Next, int[] Seen, int[][] Join, int Start);

    /// <summary>A machine of a few states, each of which is there several times under other numbers, with states that nothing reaches.</summary>
    static Machine Copied(int seed, bool isJoined)
    {
        var random = new Random(seed);
        var (kinds, copies, idle) = (random.Next(2, 4), random.Next(1, 4), random.Next(3));
        var count = kinds * copies + idle;

        // Which kind each number is, or -1 for one that nothing leads to.
        var kind = Enumerable.Range(0, count).Select(i => i < kinds * copies ? i % kinds : -1).OrderBy(_ => random.Next()).ToArray();
        var moves = Enumerable.Range(0, kinds).Select(_ => Enumerable.Range(0, Letters).Select(_ => random.Next(kinds)).ToArray()).ToArray();

        // The largest of two is the same in any order and grouping.
        int Copy(int of) => Array.IndexOf(kind, of) is var one && random.Next(copies) is var skip ? Enumerable.Range(0, count).Where(i => kind[i] == of).ElementAt(skip) : one;
        int Any() => random.Next(count);
        var seen = Enumerable.Range(0, kinds).Select(_ => random.Next(2)).ToArray();
        return new(
            [.. kind.Select(k => Enumerable.Range(0, Letters).Select(l => k < 0 ? Any() : Copy(moves[k][l])).ToArray())],
            [.. kind.Select(k => k < 0 ? random.Next(2) : seen[k])],
            [.. kind.Select(a => kind.Select(b => !isJoined ? 0 : a < 0 || b < 0 ? Any() : Copy(Math.Max(a, b))).ToArray())],
            Copy(0));
    }

    /// <summary>How many states a plain minimizer finds: those reached, and of those the ones that something tells apart.</summary>
    static int Fewest(Machine machine, string shape, Func<int, int> seen)
    {
        var reached = new HashSet<int> { machine.Start };
        for (var more = true; more;)
        {
            var added = reached.SelectMany(s => machine.Next[s]).ToList();
            if (shape == "Up") added.AddRange(reached.SelectMany(a => reached.Select(b => machine.Join[a][b])));
            more = false;
            foreach (var state in added) more |= reached.Add(state);
        }

        var all = reached.ToList();
        var group = all.ToDictionary(s => s, seen);
        while (true)
        {
            string Signature(int s) =>
                $"{group[s]}:{string.Join(',', machine.Next[s].Select(n => group[n]))}"
                + (shape == "Up" ? ";" + string.Join(',', all.Select(o => $"{group[machine.Join[s][o]]}/{group[machine.Join[o][s]]}")) : "");
            var names = all.Select(Signature).Distinct().ToList();
            var next = all.ToDictionary(s => s, s => names.IndexOf(Signature(s)));
            var isSame = next.Values.Distinct().Count() == group.Values.Distinct().Count();
            group = next;
            if (isSame) return names.Count;
        }
    }

    static string Source(Machine machine, string shape, bool isEmitted)
    {
        var count = machine.Next.Length;
        string Choice(string on, Func<int, string> of, int values, string name) =>
            string.Join("", Enumerable.Range(0, values - 1).Select(i => $"{on} == {name}{i} ? {of(i)} : ")) + of(values - 1);
        var step = Choice("s", s => "(" + Choice("l", l => $"S.S{machine.Next[s][l]}", Letters, "L.L") + ")", count, "S.S");
        var seen = Choice("s", s => machine.Seen[s] == 1 ? "true" : "false", count, "S.S");
        var join = Choice("a", a => "(" + Choice("b", b => $"S.S{machine.Join[a][b]}", count, "S.S") + ")", count, "S.S");
        var start = $"S.S{machine.Start}";
        var rule = shape switch
        {
            "Along" => $"from s in ns.SolveSequence({start}, (N n, S was) => Machine.Step(was, n.Letter)) select new Got(s.Row, {(isEmitted ? "s.After" : "Machine.Seen(s.After)")})",
            "Down" => $"from s in ns.SolveDown(n => n.Up, {start}, (Ref<N> n, S was) => Machine.Step(was, n.Letter)) select new Got(s.Row, {(isEmitted ? "s.After" : "Machine.Seen(s.After)")})",
            _ => $"from s in ns.SolveUp(n => n.Up, {start}, (a, b) => Machine.Join(a, b), (Ref<N> n, S was) => Machine.Step(was, n.Letter)) select new Got(s.Row, {(isEmitted ? "s.After" : "Machine.Seen(s.After)")})",
        };
        return $$"""
            public enum S : byte { {{string.Join(", ", Enumerable.Range(0, count).Select(i => "S" + i))}} }
            public enum L : byte { L0, L1, L2 }
            [Table] public readonly partial record struct N(Ref<N>? Up, L Letter);
            [Fact(Combine.Only)] public readonly partial record struct Got(Ref<N> N, {{(isEmitted ? "S" : "bool")}} Is);
            public static class Machine
            {
                public static S Step(S s, L l) => {{step}};
                public static bool Seen(S s) => {{seen}};
                public static S Join(S a, S b) => {{join}};
            }
            [Stage(Reads = [typeof(N)])] public static class Stepping { [Rule] static Facts<Got> All(Table<N> ns) => {{rule}}; }
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Stepping)], Outputs = [typeof(Got)])] public static partial class P;
            public static class Make
            {
                public static P.Input Rows(int seed, int size)
                {
                    var (random, input) = (new System.Random(seed), new P.Input());
                    var all = new System.Collections.Generic.List<Ref<N>>();
                    for (var i = 0; i < size; i++)
                        all.Add(input.N.Add(new(i == 0 || random.Next(8) == 0 ? null : all[random.Next(2) == 0 ? i - 1 : random.Next(i)], (L)random.Next(3))));
                    return input;
                }
            }
            """;
    }

    /// <summary>Requires the number of states that a plain minimizer finds, and the same results with them as without, on every device.</summary>
    static void Check(Machine machine, string shape, bool isEmitted, int fewest, string where)
    {
        var (compilation, errors) = Build.Compile(Source(machine, shape, isEmitted));
        Assert.Empty(errors);
        var plan = Solver.Solve(Assert.Single(ProgramReader.Read(compilation, default).Pipelines).Plan);
        var states = Nodes.All(plan.Contents).Concat(plan.Contents.Stages.SelectMany(s => s.Steps).SelectMany(Nodes.All))
            .Select(n => n switch { CarriedState carried => carried.States, Transition transition => transition.States, _ => 0 }).Where(n => n > 0).Distinct().ToList();
        Assert.True(states.SequenceEqual([fewest]), $"{where}: {string.Join(' ', states)} states, but the fewest are {fewest}.");

        var assembly = Assembly.Load(Build.Emit(compilation));
        var pipeline = assembly.GetType("P")!;
        foreach (var size in (int[])[1, 40, 3000])
        {
            var input = assembly.GetType("Make")!.GetMethod("Rows")!.Invoke(null, [size, size])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            foreach (var device in Devices.For(size)) Agreement.SameSolved(pipeline, input, expected, device, $"{where}, {size} rows, {device.Name}");
        }
    }

    [Theory]
    [InlineData("Along", 1)]
    [InlineData("Along", 2)]
    [InlineData("Along", 3)]
    [InlineData("Down", 4)]
    [InlineData("Down", 5)]
    [InlineData("Up", 6)]
    [InlineData("Up", 7)]
    public void Copies_and_idle_states_go(string shape, int seed)
    {
        var machine = Copied(seed, shape == "Up");
        Check(machine, shape, false, Math.Max(1, Fewest(machine, shape, s => machine.Seen[s])), $"{shape} {seed}");
    }

    /// <summary>States that lead to the same and differ only in what a reader sees of them stay apart.</summary>
    [Fact]
    public void A_reader_tells_states_apart()
    {
        // 1 and 2 lead to the same, and so does every state that no letter leads to.
        var machine = new Machine([[1, 2, 0], [0, 0, 0], [0, 0, 0], [0, 0, 0]], [0, 0, 1, 1], Alone, 0);
        Check(machine, "Along", false, 3, "reader");
        Check(machine with { Seen = [0, 1, 1, 0] }, "Along", false, 2, "reader alike");
    }

    /// <summary>A state that is an output keeps its number: only what cannot be reached goes.</summary>
    [Theory]
    [InlineData("Along")]
    [InlineData("Down")]
    public void A_state_that_is_put_out_keeps_its_number(string shape)
    {
        var machine = new Machine([[1, 2, 0], [0, 0, 0], [0, 0, 0], [0, 0, 0]], [0, 0, 0, 0], Alone, 0);
        Check(machine, shape, true, 3, "put out");
    }

    /// <summary>Two trees that rows of one step climb have variables of their own, and each loses its own states.</summary>
    [Fact]
    public void Trees_in_one_step_are_minimized_apart()
    {
        var assembly = Build.Load("""
            public enum S : byte { A, B, C }
            [Table] public readonly partial record struct N(Ref<N>? Up, int X);
            [Fact(Combine.Only)] public readonly partial record struct One(Ref<N> N, S Is);
            [Fact(Combine.Only)] public readonly partial record struct Two(Ref<N> N, bool Is);
            static class Rules
            {
                [Rule] static Facts<One> First(Table<N> ns) => from s in ns.SolveDown(n => n.Up, S.A, (Ref<N> n, S was) => n.X > 3 ? (was == S.A ? S.B : S.A) : was) select new One(s.Row, s.After);
                [Rule] static Facts<Two> Second(Table<N> ns) => from s in ns.SolveDown(n => n.Up, S.A, (Ref<N> n, S was) => n.X > 5 ? (was == S.A ? S.B : was == S.B ? S.C : S.A) : was) select new Two(s.Row, s.After != S.A);
            }
            [Stage(Reads = [typeof(N)], Rules = [typeof(Rules)])] public static class Stepping;
            [Pipeline(Inputs = [typeof(N)], Stages = [typeof(Stepping)], Outputs = [typeof(One), typeof(Two)])] public static partial class P;
            public static class Make
            {
                public static P.Input Rows(int size)
                {
                    var (random, input) = (new System.Random(size), new P.Input());
                    var all = new System.Collections.Generic.List<Ref<N>>();
                    for (var i = 0; i < size; i++) all.Add(input.N.Add(new(i == 0 ? null : all[random.Next(2) == 0 ? i - 1 : random.Next(i)], random.Next(10))));
                    return input;
                }
            }
            """);
        var pipeline = assembly.GetType("P")!;
        foreach (var size in (int[])[1, 40, 3000])
        {
            var input = assembly.GetType("Make")!.GetMethod("Rows")!.Invoke(null, [size])!;
            var expected = Agreement.Run(pipeline, input, Device.Scalar);
            foreach (var device in Devices.For(size)) Agreement.SameSolved(pipeline, input, expected, device, $"{size} rows, {device.Name}");
        }
    }
}
