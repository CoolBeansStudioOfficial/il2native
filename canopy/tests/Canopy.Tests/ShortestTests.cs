using Canopy;
using Canopy.Compiler.Plan;
using Canopy.Compiler.Solving;

namespace CanopyTests;

/// <summary>Detours that rules take are left out only where that is the same. Rules that merely look alike stay as they are.</summary>
public class ShortestTests
{
    const string Start = """
        using Canopy;
        using System.Linq;
        [Table] public readonly partial record struct N(bool Has, bool Odd);
        [Table] public readonly partial record struct L(Ref<N> From, Ref<N> To, int X);
        [Fact(Combine.Max)] public readonly partial record struct Up(Ref<N> N, Ref<N> Above);
        [Fact(Combine.Any)] public readonly partial record struct Tree(Ref<N> N);
        [Fact(Combine.Only)] public readonly partial record struct In(Ref<N> N, Ref<N> First);
        [Fact(Combine.Any)] public readonly partial record struct Keeps(Ref<N> First);
        [Fact(Combine.Any)] public readonly partial record struct Gives(Ref<N> From, Ref<N> To);
        [Fact(Combine.Any)] public readonly partial record struct Of(Ref<N> First);
        [Fact(Combine.Any)] public readonly partial record struct Got(Ref<N> N);
        [Stage(Reads = [typeof(N), typeof(L)], Rules = [typeof(R)])]
        public static class S
        {

        """;

    const string End = """
        [Pipeline(Inputs = [typeof(N), typeof(L)], Stages = [typeof(S)], Outputs = [typeof(Got)])] public static partial class P;
        public static class Fill
        {
            // Links upwards only go to later rows, so those can form no loop.
            public static object Of(int size, int links, int seed)
            {
                var random = new System.Random(seed);
                var input = new P.Input();
                var all = input.N.Reserve(size);
                for (var i = 0; i < size; i++) input.N[all[i]] = new(random.Next(6) == 0, random.Next(2) == 0);
                for (var i = 0; i < links; i++)
                {
                    var (a, b) = (random.Next(size), random.Next(size));
                    input.L.Add(new(all[a], all[b], b > a ? 1 + random.Next(2) : 0));
                }

                return input;
            }
        }
        """;

    static string ByTree(string up = "where l.X > 0", string start = "false", string step = "has || n.Has", string after = "step.After", string given = "") => $$"""
            [Rule] static Facts<Up> Ups(Table<L> ls) => from l in ls {{up}} select new Up(l.From, l.To);
            [Rule] static Facts<Tree> Down(Table<N> ns) => from step in ns.SolveDown(n => n.Up, {{start}}, (n, has) => {{step}}) where {{after}} select new Tree(step.Row);
        }
        [Repeat(BoundedBy = "paths")] static class R
        {
            [Rule] static Facts<Got> First(Table<Tree> trees) => from t in trees select new Got(t.N);
            [Rule] static Facts<Got> Given(Table<L> ls) => from l in ls where l.To.Got {{given}} select new Got(l.From);
        }

        """;

    static string ByGroup(string link = "l => l.From, l => l.To", string given = "", string gives = "where a != b", string member = "", string keeps = "where n.Has", string pair = "a, b") => $$"""
            [Rule] static Facts<In> Groups(Table<L> ls) => from m in ls.Collapse({{link}}) select new In(m.Row, m.Group);
            [Rule] static Facts<Keeps> Keep(Table<N> ns) => from n in ns.Rows {{keeps}} from g in n.In select new Keeps(g);
            [Rule] static Facts<Gives> Give(Table<L> ls) => from l in ls {{given}} from a in l.From.In from b in l.To.In {{gives}} select new Gives({{pair}});
            [Rule] static Facts<Got> Members(Table<N> ns) => from n in ns.Rows {{member}} from g in n.In where g.Of select new Got(n);
        }
        [Repeat(BoundedBy = "paths")] static class R
        {
            [Rule] static Facts<Of> First(Table<Keeps> keeps) => from k in keeps select new Of(k.First);
            [Rule] static Facts<Of> Given(Table<Gives> gives) => from g in gives where g.To.Of select new Of(g.From);
        }

        """;

    static string Spread(string from, string over = "") => $$"""
        }
        [Repeat(BoundedBy = "paths")] static class R
        {
            [Rule] static Facts<Got> First({{from}};
            [Rule] static Facts<Got> Given(Table<L> ls) => from l in ls where l.From.Got {{over}} select new Got(l.To);
        }

        """;

    public static TheoryData<string, string, bool> Ways => new()
    {
        { "begins at links with a certain number", Spread("Table<L> ls) => from l in ls where l.X == 2 select new Got(l.From)"), true },
        { "begins at rows with equal values", Spread("Table<N> ns) => from n in ns.Rows where n.Has == n.Odd select new Got(n)"), true },
        { "begins where a link leads to itself", Spread("Table<L> ls) => from l in ls where l.From == l.To select new Got(l.To)"), true },
        { "goes on along links with a certain number", Spread("Table<N> ns) => from n in ns.Rows where n.Has select new Got(n)", "&& l.X == 0"), true },
        { "tree along links with a certain number", ByTree(up: "where l.X == 1"), true },
        { "tree that begins at rows with equal values", ByTree(step: "has || n.Has == n.Odd"), true },
        { "group that gives along links with a certain number", ByGroup(given: "where l.X == 0"), false },
        { "group that keeps rows with equal values", ByGroup(keeps: "where n.Has == n.Odd"), true },
        { "tree", ByTree(), true },
        { "tree along other links", ByTree(up: "where l.X > 1"), true },
        { "tree that skips some rows", ByTree(step: "(has && n.Odd) || n.Has"), true },
        { "tree along links that nothing spreads along", ByTree(given: "&& l.X != 1"), false },
        { "tree that turns round", ByTree(step: "!has || n.Has"), false },
        { "tree that begins with something", ByTree(start: "true", step: "has && n.Odd"), false },
        { "what a tree does not have", ByTree(after: "!step.After"), false },
        { "what a parent has", ByTree(after: "step.Before"), false },
        { "group", ByGroup(), true },
        { "group that gives to itself", ByGroup(gives: ""), true },
        { "group of the other way", ByGroup(link: "l => l.To, l => l.From"), true },
        { "group by more links than it spreads along", ByGroup(given: "where l.X > 0"), false },
        { "group by fewer links", ByGroup(link: "l => l.X > 0 ? l.From : null, l => l.To"), true },
        { "group that gives the other way", ByGroup(pair: "b, a"), true },
        { "only some members", ByGroup(member: "where n.Odd"), false },
        { "only groups that differ in another way", ByGroup(gives: "where a != b && l.X != 1"), false },
        { "begins with some rows only", ByGroup(keeps: "where n.Has && n.Odd"), true },
    };

    [Theory]
    [MemberData(nameof(Ways))]
    public void Only_detours_are_left_out(string name, string rules, bool isDetour)
    {
        var program = Build.Load(Start + rules + End);
        var type = program.GetType("P")!;
        var solved = Solver.Solve(PlanText.Read<Pipeline>((string)type.GetProperty("Plan")!.GetValue(null)!));
        var steps = solved.Contents.Stages.SelectMany(s => s.Steps).ToList();
        Assert.True(isDetour == steps is [Repeat], $"{name} became\n{string.Join("\n", steps.Select(PlanText.Write))}");

        var fill = program.GetType("Fill")!.GetMethod("Of")!;
        for (var seed = 0; seed < 30; seed++)
        {
            var size = 1 + seed * 2;
            var input = fill.Invoke(null, [size, seed % 3 * size, seed])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            foreach (var device in (Device[])[Device.SingleCore, Device.OnCores(4)])
            {
                Agreement.Same(type, expected, Agreement.Run(type, input, device), $"{name}, seed {seed}, {device.Name}");
                Agreement.SameSolved(type, input, expected, device, $"{name}, seed {seed}, {device.Name}");
            }
        }
    }
}
