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

    static string AlongLargest(string more) => $$"""
            [Rule] static Facts<Up> Ups(Table<L> ls) => from l in ls select new Up(l.From, l.To);
        }
        [Repeat(BoundedBy = "paths")] static class R
        {
            {{more}}
            [Rule] static Facts<Got> ByLargest(Table<N> ns) => from n in ns.Rows from up in n.Up where up.Got select new Got(n);
            [Rule] static Facts<Got> First(Table<N> ns) => from n in ns.Rows where n.Has select new Got(n);
        }

        """;

    public static TheoryData<string, string, bool> Ways => new()
    {
        { "all links and the largest of them", AlongLargest("[Rule] static Facts<Got> Given(Table<L> ls) => from l in ls where l.To.Got select new Got(l.From);"), true },
        { "some links and the largest of all", AlongLargest("[Rule] static Facts<Got> Given(Table<L> ls) => from l in ls where l.To.Got && l.X > 0 select new Got(l.From);"), false },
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

    static string Along(
        string made = "from l in ls where l.X > 0 select new Edge(l.From, l.To)", string next = "from e in edges where e.From.Got select new Got(e.To)", string first = "from n in ns.Rows where n.Has select new Got(n)",
        string more = "", string inRepeat = "") => $$"""
            [Rule] static Facts<Edge> Edges(Table<L> ls) => {{made}};
            {{more}}
        }
        [Fact(Combine.Any)] public readonly partial record struct Edge(Ref<N> From, Ref<N> To);
        [Fact(Combine.Any)] public readonly partial record struct Seen(Ref<Edge> Edge);
        [Fact(Combine.Min)] public readonly partial record struct Far(Ref<N> N, int Links);
        [Repeat(BoundedBy = "paths")] static class R
        {
            [Rule] static Facts<Got> First(Table<N> ns) => {{first}};
            [Rule] static Facts<Got> Next(Table<Edge> edges, Table<Edge> others) => {{next}};
            {{inRepeat}}
        }

        """;

    public static TheoryData<string, string, bool> Betweens => new()
    {
        { "links that some rule chooses", Along(), true },
        { "links that two rules choose", Along(more: "[Rule] static Facts<Edge> Back(Table<L> ls) => from l in ls where l.X == 0 select new Edge(l.To, l.From);"), true },
        { "links of more than one row", Along(made: "from l in ls from up in l.From.Up select new Edge(up, l.To)", more: "[Rule] static Facts<Up> Ups(Table<L> ls) => from l in ls where l.X > 0 select new Up(l.From, l.To);"), true },
        { "links that are gone over twice", Along(next: "from e in edges where e.From.Got join o in others on e.To equals o.From select new Got(o.To)"), false },
        { "links that are remembered", Along(inRepeat: "[Rule] static Facts<Seen> Sees(Table<Edge> edges) => from e in edges.Rows where e.From.Got select new Seen(e);"), false },
        { "links that are counted", Along(inRepeat: "[Rule] static Facts<Far> Fars(Table<Edge> edges) => from e in edges where e.From.Got select new Far(e.To, 1);"), false },
        { "links that others need", Along(more: "[Rule] static Facts<Keeps> Keep(Table<Edge> edges) => from e in edges group e by e.To into g where g.Count() > 1 select new Keeps(g.Key);", first: "from n in ns.Rows where n.Has || n.Keeps select new Got(n)"), false },
        { "links by their place", Along(made: "from o in (from l in ls.Rows orderby l select l).Number() where o.Position % 3 != 1 select new Edge(o.Row.From, o.Row.To)"), false },
    };

    /// <summary>A repeat goes over what a fact is made from only where that leaves the fact without a use.</summary>
    [Theory]
    [MemberData(nameof(Betweens))]
    public void Only_facts_that_nothing_else_needs_are_gone_around(string name, string rules, bool isGone) =>
        Agree(name, Start + rules + End, solved => Assert.True(isGone == solved.Contents.Tables.All(t => t.Name != "Edge"), $"{name} became\n{PlanText.Write(solved)}"));

    [Theory]
    [MemberData(nameof(Ways))]
    [Trait("Takes", "Long")]
    public void Only_detours_are_left_out(string name, string rules, bool isDetour)
    {
        Agree(name, Start + rules + End, solved =>
        {
            var steps = solved.Contents.Stages.SelectMany(s => s.Steps).ToList();
            Assert.True(isDetour == steps is [Repeat], $"{name} became\n{string.Join("\n", steps.Select(PlanText.Write))}");
        });
    }

    /// <summary>
    /// A program whose rules say much of the same in several ways: facts that spread along links, along what other rules make of links, along a
    /// tree, or in a repeat before.
    /// </summary>
    static string Random(int seed)
    {
        var random = new Random(seed);
        string One(params string[] ways) => ways[random.Next(ways.Length)];
        string Test(string row) => One($"{row}.Has", $"{row}.Odd", $"!{row}.Odd", $"{row}.Has && {row}.Odd", $"{row}.Has || {row}.Odd", $"{row}.Has == {row}.Odd");
        string Links(string also = "") => One("", "", "where l.X > 0", "where l.X == 1", "where l.X != 2", "where l.From.Has", "where l.From == l.To") + also;

        string Begin(string fact) => One(
            $"[Rule] static Facts<{fact}> NAME(Table<N> ns) => from n in ns.Rows where {Test("n")} select new {fact}(n);",
            $"[Rule] static Facts<{fact}> NAME(Table<L> ls) => from l in ls {Links()} select new {fact}(l.{One("From", "To")});",
            $"[Rule] static Facts<{fact}> NAME(Table<N> ns) => from n in ns.Rows where n.Up != null select new {fact}(n);",
            $"[Rule] static Facts<{fact}> NAME(Table<Gives> gs) => from g in gs where {Test("g.From")} select new {fact}(g.To);",
            $"[Rule] static Facts<{fact}> NAME(Table<N> ns) => from n in ns.Rows from up in n.{One("Up", "Least")} where {Test("up")} select new {fact}({One("n", "up")});");

        string Go(string fact) => One(
            $"[Rule] static Facts<{fact}> NAME(Table<L> ls) => from l in ls where l.{One("From.", "To.")}{fact} {One("", "", "&& l.X > 0", "&& l.X == 1", "&& l.X != 2", "&& l.To.Odd")} select new {fact}(l.{One("From", "To")});",
            $"[Rule] static Facts<{fact}> NAME(Table<Gives> gs) => from g in gs where g.{One("From", "To")}.{fact} {One("", "", "&& g.From != g.To", "&& g.To.Odd")} select new {fact}(g.{One("From", "To")});",
            $"[Rule] static Facts<{fact}> NAME(Table<N> ns) => from n in ns.Rows from up in n.{One("Up", "Least")} where up.{fact} {One("", "", "&& n.Odd")} select new {fact}(n);",
            $"[Rule] static Facts<{fact}> NAME(Table<N> ns) => from n in ns.Rows from up in n.{One("Up", "Least")} where n.{fact} select new {fact}(up);",
            $"[Rule] static Facts<{fact}> NAME(Table<L> ls, Table<L> others) => from l in ls where l.From.{fact} join o in others on l.To equals o.From {One("", "where o.X > 0", "where o.To.Has")} select new {fact}({One("o.To", "l.To")});",
            $"[Rule] static Facts<{fact}> NAME(Table<L> ls, Table<Gives> gs) => from l in ls where l.From.{fact} join g in gs on l.To equals g.From select new {fact}({One("g.To", "l.To")});",
            $"[Rule] static Facts<{fact}> NAME(Table<L> ls) => from l in ls where l.From.{fact} && l.To.{fact} select new {fact}(l.{One("From", "To")});");

        var rules = new List<string>();
        for (var i = random.Next(1, 3); i > 0; i--) rules.Add(Begin("Got"));
        for (var i = random.Next(1, 4); i > 0; i--) rules.Add(Go("Got"));
        if (random.Next(2) == 0) rules.Add("[Rule] static Facts<Got> NAME(Table<Tree> ts) => from t in ts select new Got(t.N);");
        if (random.Next(2) == 0) rules.Add(One("[Rule] static Facts<Got> NAME(Table<Of> all) => from one in all select new Got(one.First);", "[Rule] static Facts<Got> NAME(Table<N> ns) => from n in ns.Rows where n.Of select new Got(n);"));
        if (random.Next(3) == 0) rules.Add(rules[random.Next(rules.Count)]);
        string Named(IEnumerable<string> all, string name) => string.Join("\n    ", all.OrderBy(_ => random.Next()).Select((rule, i) => rule.Replace("NAME", $"{name}{i}")));
        return Start.Replace("[typeof(R)]", "[typeof(Q), typeof(R)]") + $$"""
                [Rule] static Facts<Up> Ups(Table<L> ls) => from l in ls where l.X {{One("> 0", "== 1", "== 2")}} select new Up(l.From, l.To);
                [Rule] static Facts<Least> Leasts(Table<L> ls) => from l in ls {{Links()}} select new Least(l.From, l.To);
                [Rule] static Facts<Tree> Down(Table<N> ns) => from step in ns.SolveDown(n => n.Up, false, (n, has) => {{One("has || n.Has", "(has && n.Odd) || n.Has", "has || (n.Has && n.Odd)", "n.Odd ? has : n.Has", "n.Odd ? n.Has : !has")}}) where step.After select new Tree(step.Row);
                [Rule] static Facts<Gives> Give(Table<L> ls) => from l in ls {{Links()}} select new Gives({{One("l.From, l.To", "l.To, l.From", "l.From, l.From")}});
                {{One("", "[Rule] static Facts<Gives> More(Table<N> ns) => from n in ns.Rows from up in n.Up select new Gives(n, up);")}}
            }
            [Fact(Combine.Min)] public readonly partial record struct Least(Ref<N> N, Ref<N> Of);
            [Repeat(BoundedBy = "paths")] static class Q
            {
                {{Named([Begin("Of"), Go("Of"), .. random.Next(2) == 0 ? new[] { Go("Of") } : []], "Q")}}
            }
            [Repeat(BoundedBy = "paths")] static class R
            {
                {{Named(rules, "R")}}
            }

            """ + End;
    }

    /// <summary>Whatever is left out, the same is found.</summary>
    [Theory]
    [InlineData(0, 40)]
    [InlineData(1000, 40)]
    [Trait("Takes", "Long")]
    public void Random_detours_agree(int from, int count) => Parallel.For(from, from + count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, seed => Agree($"program {seed}", Random(seed), _ => { }));

    /// <summary>A test of many parts is taken apart and written again in order, however many they are.</summary>
    [Fact]
    public void A_hundred_conditions_say_what_they_said()
    {
        var random = new Random(7);
        var conditions = Enumerable.Range(0, 100).Select(i => (i % 10) switch { 0 => "l.From.Has", 1 => "!l.To.Odd", 2 => "l.X > 0", _ => $"l.X != {i + 5}" }).OrderBy(_ => random.Next());
        var rules = Spread("Table<N> ns) => from n in ns.Rows where n.Has select new Got(n)", "&& " + string.Join(" && ", conditions));
        Agree("a hundred conditions", Start + rules + End, _ => { });
    }

    static void Agree(string name, string source, Action<Pipeline> check)
    {
        var program = Build.Load(source);
        var type = program.GetType("P")!;
        check(Solver.Solve(PlanText.Read<Pipeline>((string)type.GetProperty("Plan")!.GetValue(null)!)));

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
