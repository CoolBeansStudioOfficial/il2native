using Canopy;

namespace CanopyTests;

/// <summary>
/// Rules that make expressions out of expressions. What stands for one is found through what stands for its parts, so rules go from one
/// growing fact to another, and to rows that the same repeat makes.
/// </summary>
public class TermTests
{
    static readonly Lazy<System.Reflection.Assembly> Program = new(() => Build.Load("""
        using Canopy;
        using System.Linq;

        public enum Kind { False, True, Name, Not, And, Or, Choose }
        // a tree as it is given
        [Table] public readonly partial record struct Given(Kind Kind, int Is, Ref<Given>? A, Ref<Given>? B, Ref<Given>? C);
        // an expression, once for each that is different
        [Fact(Combine.Any, Nesting = 200)] public readonly partial record struct Term(Kind Kind, int Is, Ref<Term>? A, Ref<Term>? B, Ref<Term>? C);
        [Fact(Combine.Only)] public readonly partial record struct Simple(Ref<Given> Given, Ref<Term> Term);
        // what to write for a node whose parts are simple: one of them, or a term of its own
        public enum Way { New, A, B, C, True, False, NotA, AndAB, OrAC }
        [Repeat(BoundedBy = "how deep expressions are")]
        static class Simplifying
        {
            static bool Is(Ref<Term>? t, Kind kind) => t is { } known && known.Kind == kind;
            static Way WayOf(Kind kind, Ref<Term>? a, Ref<Term>? b, Ref<Term>? c) => kind switch
            {
                Kind.Not => Is(a, Kind.True) ? Way.False : Is(a, Kind.False) ? Way.True : Is(a, Kind.Not) ? Way.NotA : Way.New,
                Kind.And => Is(a, Kind.True) ? Way.B : Is(b, Kind.True) || a == b ? Way.A : Is(a, Kind.False) || Is(b, Kind.False) ? Way.False : Way.New,
                Kind.Or => Is(a, Kind.False) ? Way.B : Is(b, Kind.False) || a == b ? Way.A : Is(a, Kind.True) || Is(b, Kind.True) ? Way.True : Way.New,
                _ => Way.New,
            };
            static Ref<Term>? Known(Way way, Ref<Term>? a, Ref<Term>? b) => way switch { Way.A => a, Way.B => b, Way.NotA => a is { } not ? not.A : null, _ => null };

            [Rule] static Facts<Term> Constants(Table<Given> given) => from g in given.Rows where g.Kind <= Kind.Name select new Term(g.Kind, g.Is, null, null, null);
            [Rule] static Facts<Term> Always(Table<Given> given) => from g in given.Rows where g.Kind > Kind.Name select new Term(Kind.True, 0, null, null, null);
            [Rule] static Facts<Term> Never(Table<Given> given) => from g in given.Rows where g.Kind > Kind.Name select new Term(Kind.False, 0, null, null, null);
            [Rule] static Facts<Simple> Itself(Table<Given> given, Table<Term> terms) =>
                from t in terms.Rows where t.Kind <= Kind.Name join g in given.Rows on new { t.Kind, t.Is } equals new { g.Kind, g.Is } select new Simple(g, t);

            // One part
            [Rule] static Facts<Term> One(Table<Given> given) =>
                from g in given.Rows where g.Kind == Kind.Not from a in g.A from s in a.Simple where WayOf(g.Kind, s, null, null) == Way.New select new Term(g.Kind, 0, s, null, null);
            [Rule] static Facts<Term> Two(Table<Given> given) =>
                from g in given.Rows where g.Kind is Kind.And or Kind.Or from a in g.A from s in a.Simple from b in g.B from t in b.Simple where WayOf(g.Kind, s, t, null) == Way.New select new Term(g.Kind, 0, s, t, null);
            [Rule] static Facts<Simple> Part(Table<Given> given) =>
                from g in given.Rows where g.Kind is Kind.And or Kind.Or from a in g.A from s in a.Simple from b in g.B from t in b.Simple from known in Known(WayOf(g.Kind, s, t, null), s, t) select new Simple(g, known);
            [Rule] static Facts<Simple> Twice(Table<Given> given) =>
                from g in given.Rows where g.Kind == Kind.Not from a in g.A from s in a.Simple from known in Known(WayOf(g.Kind, s, null, null), s, null) select new Simple(g, known);
            [Rule] static Facts<Simple> FoundOne(Table<Given> given, Table<Term> terms) =>
                from g in given.Rows where g.Kind == Kind.Not from a in g.A from s in a.Simple
                join t in terms.Rows on new { g.Kind, A = (Ref<Term>?)s } equals new { t.Kind, t.A } select new Simple(g, t);
            [Rule] static Facts<Simple> FoundTwo(Table<Given> given, Table<Term> terms) =>
                from g in given.Rows where g.Kind is Kind.And or Kind.Or from a in g.A from s in a.Simple from b in g.B from u in b.Simple where WayOf(g.Kind, s, u, null) == Way.New
                join t in terms.Rows on new { g.Kind, A = (Ref<Term>?)s, B = (Ref<Term>?)u } equals new { t.Kind, t.A, t.B } select new Simple(g, t);
            [Rule] static Facts<Simple> Settled(Table<Given> given, Table<Term> terms) =>
                from g in given.Rows where g.Kind > Kind.Name from a in g.A from s in a.Simple from b in (g.B is { } other ? other : g.A) from u in b.Simple
                let way = WayOf(g.Kind, s, u, null) where way is Way.True or Way.False
                join t in terms.Rows on way == Way.True ? Kind.True : Kind.False equals t.Kind select new Simple(g, t);
        }
        [Stage(Reads = [typeof(Given)], Rules = [typeof(Simplifying)])] public static class S;
        [Pipeline(Inputs = [typeof(Given)], Stages = [typeof(S)], Outputs = [typeof(Simple), typeof(Term)])] public static partial class Terms;

        public static class Host
        {
            public static object Fill(int seed, int size)
            {
                var random = new System.Random(seed);
                var input = new Terms.Input();
                var all = input.Given.Reserve(size);
                for (var i = 0; i < size; i++)
                {
                    var kind = (Kind)random.Next(i < 2 ? 3 : 6);
                    Ref<Given> Part() => all[random.Next(System.Math.Max(0, i - 40), i)];
                    input.Given[all[i]] = kind <= Kind.Name ? new(kind, kind == Kind.Name ? random.Next(4) : 0, null, null, null) : new(kind, 0, Part(), kind == Kind.Not ? null : Part(), null);
                }

                return input;
            }

            public static int Found(object result) => ((RunResult<Terms.Output>)result).Output!.Simple.Count;
        }
        """));

    [Theory]
    [InlineData(12, 60)]
    [InlineData(300, 4)]
    [Trait("Takes", "Long")]
    public void Every_expression_gets_its_simplest_form(int size, int seeds)
    {
        var (type, host) = (Program.Value.GetType("Terms")!, Program.Value.GetType("Host")!);
        for (var seed = 0; seed < seeds; seed++)
        {
            var input = host.GetMethod("Fill")!.Invoke(null, [seed, size])!;
            var expected = Agreement.Run(type, input, Device.Scalar);
            Assert.Equal(size, host.GetMethod("Found")!.Invoke(null, [expected]));
            Agreement.Check(type, expected, seed);
            foreach (var device in seed < 8 ? Devices.For(size) : Devices.For(size).Where(d => d.Name.Contains("core"))) Agreement.Same(type, expected, Agreement.Run(type, input, device), $"seed {seed}, {device.Name}");
        }
    }
}
