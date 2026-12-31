using Microsoft.CodeAnalysis.Diagnostics;

namespace CanopyTests;

/// <summary>What the build rejects, and that it says so at the offending code.</summary>
public class RejectionTests
{
    const string Tables = """
        public enum Kind { A, B }
        public enum Many { M0, M1, M2, M3, M4, M5, M6, M7, M8 }
        public readonly record struct Wide(Many A, Many B);
        [Table] public readonly partial record struct N(Ref<N>? Next, int X, Kind Kind, Range<M> Items, double D);
        [Table] public readonly partial record struct M(int K);
        [Fact(Combine.Any)] public readonly partial record struct Hit(Ref<N> N);
        [Fact(Combine.Any)] public readonly partial record struct Miss(Ref<N> N);
        [Fact(Combine.Min)] public readonly partial record struct Low(Ref<N> N, int V);
        [Fact(Combine.Max)] public readonly partial record struct High(Ref<N> N, int V);
        [Fact(Combine.Sum)] public readonly partial record struct Total(Ref<N> N, int V);
        [Fact(Combine.Only)] public readonly partial record struct One(Ref<N> N, int V);
        [Fact(Combine.Union, Limit = 2)] public readonly partial record struct Some(Ref<N> N, int V);

        """;

    static void Rejects(string id, string at, string source)
    {
        // That a pipeline is not generated is said besides.
        var errors = Build.Compile(Tables + source).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error && e.Id != "CANOPY014");
        var error = Assert.Single(errors);
        Assert.True(id == error.Id, $"{error.Id}: {error.GetMessage()}");
        var text = error.Location.SourceTree!.GetText().ToString(error.Location.SourceSpan);
        Assert.True(text.Contains(at), $"Reported at '{text}': {error.GetMessage()}");
    }

    [Theory]
    // A C# error inside a rule.
    [InlineData("CS0103", "static class S { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.X == missing select new Hit(n); }")]
    // A recursion outside a repeat.
    [InlineData("CANOPY011", "static class S { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.Miss select new Hit(n); [Rule] static Facts<Miss> Q(Table<N> ns) => from n in ns.Rows where n.Hit select new Miss(n); }")]
    // A stage that wants a fact that nobody makes.
    [InlineData("CANOPY010", "static class S { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.Miss select new Hit(n); }")]
    // A stage that says that it reads a fact that nobody makes.
    [InlineData("CANOPY0", "static class S { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.Miss select new Hit(n); }", "typeof(N), typeof(Miss)")]
    public void A_pipeline_that_is_not_generated_is_said_to_be_so(string cause, string stage, string reads = "typeof(N)")
    {
        var errors = Build.Compile(Tables + $"[Stage(Reads = [{reads}])] " + stage + " [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(S)], Outputs = [typeof(Hit)])] static partial class P;").Errors;
        Assert.True(errors.Any(e => e.Id == "CANOPY014"), string.Join(" | ", errors));
        var said = Assert.Single(errors, e => e.Id == "CANOPY014");
        Assert.Contains("Pipeline", said.Location.SourceTree!.GetText().ToString(said.Location.SourceSpan));
        Assert.Contains("P is not generated. The first cause at line ", said.GetMessage());
        Assert.Contains(cause, said.GetMessage());
    }

    /// <summary>A rule may be called like the type that rules give, and the pipeline is generated.</summary>
    [Fact]
    public void A_rule_may_be_called_Facts() => Assert.Empty(Build.Compile(Tables + """
        [Stage(Reads = [typeof(N)])] static class S
        {
            [Rule] static Facts<Hit> Facts(Table<N> ns) => from n in ns.Rows select new Hit(n);
            [Rule] static Facts<Miss> Other(Table<Hit> hits) => from h in hits select new Miss(h.N);
        }
        [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(S)], Outputs = [typeof(Miss)])] static partial class P;
        """).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

    [Theory]
    // Unsupported types.
    [InlineData("CANOPY002", "Name", "[Table] public readonly partial record struct T(string Name);")]
    [InlineData("CANOPY002", "Items", "[Table] public readonly partial record struct T(int[] Items);")]
    [InlineData("CANOPY002", "To", "[Table] public readonly partial record struct T(Ref<Kind> To);")]
    [InlineData("CANOPY002", "T", "[Table] public readonly partial record struct T(int? X);")]
    [InlineData("CANOPY002", "Rows", "[Table] public readonly partial record struct T(Range<M>? Rows);")]
    // Rules that use such a table, or one that refers to it, leave the fault at its column.
    [InlineData("CANOPY002", "T", "[Table] public readonly partial record struct T(int? X); [Table] public readonly partial record struct U(Ref<T> Of, Range<T> All); [Stage(Reads = [typeof(T), typeof(U)])] static class Read { [Rule] static Facts<Hit> Q(Table<T> ts, Table<U> us, Table<N> ns) => from t in ts.Rows from u in us.Rows from n in ns.Rows select new Hit(n); }")]
    [InlineData("CANOPY002", "T", "[Table] public readonly partial record struct T(long? X); [Table] public readonly partial record struct U(Ref<T> Of, int V); [Stage(Reads = [typeof(U)])] static class Read { [Rule] static Facts<Hit> Q(Table<U> us, Table<N> ns) => from u in us.Rows from n in ns.Rows select new Hit(n); }")]
    [InlineData("CANOPY002", "T", "[Table] public readonly partial record struct T(bool? X); [Stage(Reads = [typeof(T)])] static class Read { [Rule] static Facts<Hit> Q(Table<T> ts, Table<N> ns) => from t in ts.Rows from n in ns.Rows select new Hit(n); }")]
    [InlineData("CANOPY002", "T", "public enum E { A, B } [Table] public readonly partial record struct T(E? X); [Stage(Reads = [typeof(T)])] static class Read { [Rule] static Facts<Hit> Q(Table<T> ts, Table<N> ns) => from t in ts.Rows from n in ns.Rows select new Hit(n); }")]
    [InlineData("CANOPY002", "T", "public readonly record struct P(int A); [Table] public readonly partial record struct T(P? X); [Stage(Reads = [typeof(T)])] static class Read { [Rule] static Facts<Hit> Q(Table<T> ts, Table<N> ns) => from t in ts.Rows from n in ns.Rows select new Hit(n); }")]
    [InlineData("CANOPY002", "X", "[Table] public readonly partial record struct T(int[] X); [Stage(Reads = [typeof(T)])] static class Read { [Rule] static Facts<Hit> Q(Table<T> ts, Table<N> ns) => from t in ts.Rows from n in ns.Rows select new Hit(n); }")]
    [InlineData("CANOPY002", "X", "[Table] public readonly partial record struct T(string? X); [Stage(Reads = [typeof(T)])] static class Read { [Rule] static Facts<Hit> Q(Table<T> ts, Table<N> ns) => from t in ts.Rows from n in ns.Rows select new Hit(n); }")]
    // Malformed declarations.
    [InlineData("CANOPY001", "T", "[Table] public partial record struct T(int X);")]
    [InlineData("CANOPY001", "T", "[Table] public readonly partial record struct T(int X) { public int Y => X; }")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.All)] public readonly partial record struct T(int X);")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Sum)] public readonly partial record struct T(int X, double Y);")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Min, Limit = 3)] public readonly partial record struct T(int X, int Y);")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Only)] public readonly partial record struct T(double X, int Y);")]
    [InlineData("CANOPY001", "Kind", "static partial class In { [Fact(Combine.Only)] public readonly partial record struct Kind(Ref<N> N, int V); }")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Union, Nesting = 2)] public readonly partial record struct T(int X, int Y);")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Sum, Nesting = 2)] public readonly partial record struct T(int X, int Y);")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Any, Nesting = 2)] public readonly partial record struct T(int Nesting);")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Max)] public readonly partial record struct T(int X, double Y);")]
    [InlineData("CANOPY001", "Fact", "[Fact(Combine.Only)] public readonly partial record struct T(int X, Ref<N>? Y);")]
    [InlineData("CANOPY001", "T", "[Table, Fact(Combine.Any)] public readonly partial record struct T(int X);")]
    [InlineData("CANOPY001", "T", "static class In { [Table] public readonly partial record struct T(int X); }")]
    [InlineData("CANOPY001", "T", "static partial class In { [Table] private readonly partial record struct T(int X); }")]
    [InlineData("CANOPY002", "Pair", "public readonly record struct Pair(int A, Ref<N> B); [Table] public readonly partial record struct T(Pair X);")]
    [InlineData("CANOPY002", "Text", "public readonly record struct Named(int A, string Text); [Table] public readonly partial record struct T(Named X);")]
    public void Declarations(string id, string at, string source) => Rejects(id, at, source);

    [Theory]
    // What a row function cannot take, give or hold, whatever the model says of the type.
    [InlineData("w", "static int F(Write w) => 1;", "F(Write.Nothing)")]
    [InlineData("s", "static int F(string s) => 1;", "F(\"a\")")]
    [InlineData("p", "static int F((int A, int B) p) => 1;", "F((n.X, n.X))")]
    [InlineData("a", "static int F(int[] a) => 1;", "F(new[] { n.X })")]
    [InlineData("f", "static int F(System.Func<int, int> f) => 1;", "F(x => x)")]
    [InlineData("t", "static int F(Table<N> t) => 1;", "F(ns)")]
    [InlineData("o", "static int F(object o) => 1;", "F(n.X)")]
    [InlineData("s", "static int F(int x) { var s = \"a\"; return x; }", "F(n.X)")]
    [InlineData("F", "static string F(int x) => \"a\";", "F(n.X).Length")]
    [InlineData("Most(x)", "static int Most(int x) => x == 1 ? 16 : 48; static int F(int x) => (x + Most(x) - 1) / Most(x);", "F(n.X)")]
    [InlineData("Most(x)", "static int Most(int x) => x == 1 ? 16 : 48; static int G(int x) => System.Math.Min((x + Most(x) - 1) / Most(x), 256); static int F(int x) => G(x) - 1;", "F(n.X)")]
    public void Types_that_rules_cannot_have(string at, string function, string call)
    {
        var errors = Build.Compile(Tables + $"[Stage(Reads = [typeof(N)])] static class S {{ {function} [Rule] static Facts<Low> R(Table<N> ns) => from n in ns.Rows select new Low(n, {call}); }} "
            + "[Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(S)], Outputs = [typeof(Low)])] static partial class P;").Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        var all = string.Join(" | ", errors);

        // Every refusal names what it refuses and where, and the pipeline says the first of them.
        Assert.DoesNotContain("does not know why", all);
        Assert.DoesNotContain("could not be read", all);
        Assert.DoesNotContain("nothing says why", all);
        Assert.True(errors.Any(e => e.Id != "CANOPY014" && e.Location.SourceTree!.GetText().ToString(e.Location.SourceSpan).Contains(at)), all);
        Assert.Single(errors, e => e.Id == "CANOPY014");
    }

    /// <summary>Two values of a fact are no property of a row. What C# says of that is in a function that the rule calls, and is what the pipeline names.</summary>
    [Fact]
    public void What_is_wrong_in_a_function_is_the_cause()
    {
        var errors = Build.Compile(Tables + """
            [Fact(Combine.Only)] public readonly partial record struct Two(Ref<N> Of, int A, int B);
            [Stage(Reads = [typeof(N)])] static class First { [Rule] static Facts<Two> R(Table<N> ns) => from n in ns.Rows select new Two(n, n.X, 1); }
            [Stage(Reads = [typeof(N), typeof(Two)])] static class S
            {
                static bool Has(Ref<N> n) => Really(n);
                static bool Really(Ref<N> n) => n.Two is not null;
                [Rule] static Facts<Low> R(Table<N> ns) => from n in ns.Rows where Has(n) select new Low(n, 1);
            }
            [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(First), typeof(S)], Outputs = [typeof(Low)])] static partial class P;
            """).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        Assert.Contains("CS1061", Assert.Single(errors, e => e.Id == "CANOPY014").ToString());
    }

    /// <summary>What a library declares has no source here, so that a column cannot have such a type is said at the column.</summary>
    [Theory]
    [InlineData("[Table] public readonly partial record struct T(int X, Write Said);")]
    [InlineData("[Table] public readonly partial record struct T(int X, Write? Said);")]
    [InlineData("public readonly record struct Pair(int A, Write Said); [Table] public readonly partial record struct T(Pair X);")]
    public void Types_of_libraries_are_refused_where_they_are_used(string source)
    {
        var errors = Build.Compile(Tables + source).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        var all = string.Join(" | ", errors);
        Assert.True(errors.Count > 0, "Nothing is refused.");
        Assert.All(errors, e => Assert.True(e.Location.IsInSource, all));
        Assert.True(errors.Any(e => e.Location.SourceTree!.GetText().ToString(e.Location.SourceSpan).Contains("Said")), all);
    }

    /// <summary>A rule that uses a table that is declared wrong has that declaration as its cause.</summary>
    [Fact]
    public void A_wrong_table_is_the_cause_of_a_rule_that_uses_it()
    {
        var errors = Build.Compile(Tables + "[Table] public readonly partial record struct T(string Name); [Stage(Reads = [typeof(T)])] static class S { [Rule] static Facts<Hit> R(Table<T> ts, Table<N> ns) => from t in ts.Rows from n in ns.Rows select new Hit(n); } "
            + "[Pipeline(Inputs = [typeof(T), typeof(N), typeof(M)], Stages = [typeof(S)], Outputs = [typeof(Hit)])] static partial class P;").Errors;
        var said = Assert.Single(errors, e => e.Id == "CANOPY014");
        Assert.Contains("CANOPY002", said.GetMessage());
    }

    [Theory]
    [InlineData("CANOPY008", "S", "[Fact(Combine.Any)] public readonly partial record struct T(int X, Ref<T>? Of); [Repeat(BoundedBy = \"depth\")] static class Again { [Rule] static Facts<T> R(Table<N> ns) => from n in ns select new T(n.X, null); [Rule] static Facts<T> S(Table<T> ts) => from t in ts.Rows select new T(t.X, t); }")]
    [InlineData("CANOPY008", "S", "[Fact(Combine.Any, Nesting = 3)] public readonly partial record struct T(int X, Ref<T>? Of); [Fact(Combine.Max)] public readonly partial record struct Last(int X, Ref<T> T); [Repeat(BoundedBy = \"depth\")] static class Again { [Rule] static Facts<T> R(Table<N> ns) => from n in ns select new T(n.X, null); [Rule] static Facts<Last> S(Table<T> ts) => from t in ts.Rows select new Last(t.X, t); }")]
    [InlineData("CANOPY001", "Repeat", "[Repeat(BoundedBy = \"a\")] static class Outer { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows select new Hit(n); [Repeat(BoundedBy = \"b\")] static class Inner { [Rule] static Facts<Miss> S(Table<N> ns) => from n in ns.Rows select new Miss(n); } }")]
    public void Repeats(string id, string at, string source) => Rejects(id, at, source);

    const string Nested = """
        [Fact(Combine.Any, Nesting = 3)] public readonly partial record struct T(int X, Ref<T>? Of);
        [Fact(Combine.Any)] public readonly partial record struct Seen(Ref<T> T);
        """;

    /// <summary>Section 2.6: rows of a nested fact refer to each other, so one repeat makes all of them.</summary>
    [Fact]
    public void A_nested_fact_that_two_repeats_make() => Rejects("CANOPY008", "S", Nested + """
        [Repeat(BoundedBy = "a")] static class First { [Rule] static Facts<T> R(Table<N> ns) => from n in ns select new T(n.X, null); }
        [Repeat(BoundedBy = "b")] static class Second { [Rule] static Facts<T> S(Table<N> ns) => from n in ns select new T(n.X + 1, null); }
        [Stage(Reads = [typeof(N)], Rules = [typeof(First), typeof(Second)])] static class Both;
        """);

    [Fact]
    public void A_nested_fact_that_two_stages_make() => Rejects("CANOPY001", "Pipeline", Nested + """
        [Stage(Reads = [typeof(N)])] static class Earlier { [Rule] static Facts<T> R(Table<N> ns) => from n in ns select new T(n.X, null); }
        [Stage(Reads = [typeof(N)])] static class Later { [Rule] static Facts<T> S(Table<N> ns) => from n in ns select new T(n.X + 1, null); }
        [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(Earlier), typeof(Later)], Outputs = [typeof(T)])] static partial class P;
        """);

    /// <summary>A set that may become unknown contains every row, also those that the repeat has yet to make.</summary>
    [Fact]
    public void A_repeat_that_asks_a_set_that_may_become_unknown_about_unfinished_rows() => Rejects("CANOPY008", "Ask", Nested + """
        [Fact(Combine.Union, Limit = 2)] public readonly partial record struct Holds(Ref<N> N, Ref<T> T);
        [Repeat(BoundedBy = "a")] static class Again
        {
            [Rule] static Facts<T> Make(Table<N> ns) => from n in ns select new T(n.X, null);
            [Rule] static Facts<Holds> Keep(Table<N> ns, Table<T> ts) => from n in ns.Rows join t in ts.Rows on n.X equals t.X select new Holds(n, t);
            [Rule] static Facts<Seen> Ask(Table<N> ns) => from n in ns.Rows from t in n.Holds select new Seen(t);
        }
        """);

    [Fact]
    public void Bytes_written_in_a_repeat() => Rejects("CANOPY008", "Out", """
        [Repeat(BoundedBy = "a")] static class Again
        {
            [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows select new Hit(n);
            [Rule] static Bytes Out(Table<N> ns) => (from n in ns.Rows orderby n select n).WriteBytes(n => Write.Byte(1));
        }
        """);

    /// <summary>Which fact a set is of is known when kernels are written.</summary>
    [Theory]
    [InlineData("chosen = other", "static bool Has(Set<int> one, Set<int> other) { var chosen = one; if (one.IsUnknown) chosen = other; return chosen.IsUnknown; }")]
    [InlineData("return", "static Set<int> Pick(Set<int> one, Set<int> other) => one.IsUnknown ? other : one; static bool Has(Set<int> one, Set<int> other) => Pick(one, other).IsUnknown")]
    public void A_set_that_could_be_of_either_of_two_facts(string at, string functions) => Rejects(
        "CANOPY003", at == "return" ? "one.IsUnknown ? other : one" : at,
        $"[Stage(Reads = [typeof(N), typeof(Some)])] static class S {{ {functions.TrimEnd(';')}{(at == "return" ? ";" : "")} [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where Has(n.Some, n.Some) select new Hit(n); }}");

    [Theory]
    // Side effects, and what Canopy cannot see into.
    [InlineData("CANOPY004", "seen", "static int seen; [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.X == seen select new Hit(n);")]
    [InlineData("CANOPY004", "seen++", "static int seen; [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.X == seen++ select new Hit(n);")]
    [InlineData("CANOPY004", "Console.Read()", "[Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where Console.Read() == 1 select new Hit(n);")]
    [InlineData("CANOPY004", "Math.Sin", "[Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where Math.Sin(n.D) > 0 select new Hit(n);")]
    [InlineData("CANOPY004", "last", "static int last; static int F(int x) { last = x; return x; } [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X));")]
    // Descriptions of bytes.
    [InlineData("CANOPY007", "W(x - 1)", "static Write W(int x) => x == 0 ? Write.Nothing : W(x - 1); [Rule] static Bytes R(Table<N> ns) => (from n in ns.Rows orderby n select n).WriteBytes(n => W(n.X));")]
    [InlineData("CANOPY003", "for", "static Write W(int x) { var w = Write.Nothing; for (var i = 0; i < 3; i++) w = w + Write.Byte(1); return w; } [Rule] static Bytes R(Table<N> ns) => (from n in ns.Rows orderby n select n).WriteBytes(n => W(n.X));")]
    // Unsupported operations.
    [InlineData("CANOPY003", "throw", "static int F(int x) { if (x > 1) throw new Exception(); return x; } [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X));")]
    [InlineData("CANOPY003", "n.Next!", "[Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows select new Hit(n.Next!);")]
    [InlineData("CANOPY003", "v", "[Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows let v = n.Next where v.X > 1 select new Hit(n);")]
    [InlineData("CANOPY003", "g.Key.Next", "[Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows group n by new { n.X, n.Next } into g select new Hit(g.Key.Next);")]
    [InlineData("CANOPY003", "default", "[Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(default)); static int F(Range<M> r) => 1;")]
    [InlineData("CANOPY003", "x + 1", "[Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); static int F(int x) { return checked(x + 1); }")]
    [InlineData("CANOPY003", "ms", "[Rule] static Facts<Hit> R(Table<N> ns, Table<M> ms) => from n in ns.Rows from m in ms where m.K == n.X select new Hit(n);")]
    [InlineData("CANOPY003", "table", "[Rule] static Facts<Hit> R(Table<Some> table) => from s in table select new Hit(s.N);")]
    [InlineData("CANOPY003", "n.Some", "[Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows from v in n.Some select new One(n, v);")]
    // Division.
    [InlineData("CANOPY006", "n.X / n.X", "[Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, n.X / n.X);")]
    [InlineData("CANOPY006", "7 % (n.X | 1)", "[Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, 7 % (n.X | 1));")]
    // Loops and recursion.
    [InlineData("CANOPY007", "while", "static int F(int x) { while (x > 0) x--; return x; } [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X));")]
    [InlineData("CANOPY007", "for", "static int F(int x) { for (var i = 0; i < x; i++) { } return x; } [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X));")]
    [InlineData("CANOPY007", "for", "static int F(int x) { for (var i = 0; i < 9; i++) i = 2; return x; } [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X));")]
    [InlineData("CANOPY007", "F(x - 1)", "static int F(int x) => x < 0 ? 0 : F(x - 1); [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X));")]
    // Ties.
    [InlineData("CANOPY005", "Number()", "[Rule] static Facts<One> R(Table<N> ns) => from p in (from n in ns.Rows orderby n.X select n).Number() select new One(p.Row, p.Position);")]
    [InlineData("CANOPY005", "Number()", "[Rule] static Facts<One> R(Table<N> ns) => from p in (from n in ns.Rows from m in n.Items.Rows orderby m select n).Number() select new One(p.Row, p.Position);")]
    [InlineData("CANOPY005", "WriteBytes", "[Rule] static Bytes R(Table<N> ns) => (from n in ns orderby n.X, n.Kind select n).WriteBytes(n => Write.Byte(1));")]
    // Tree states.
    [InlineData("CANOPY009", "=>", "[Rule] static Facts<Hit> R(Table<N> ns) => from s in ns.SolveSequence(new Wide(Many.M0, Many.M0), (N n, Wide w) => w) select new Hit(s.Row);")]
    [InlineData("CANOPY009", "=>", "[Rule] static Facts<Hit> R(Table<N> ns) => from s in ns.SolveSequence(0, (N n, int w) => w) select new Hit(s.Row);")]
    [InlineData("CANOPY009", "=>", "[Rule] static Facts<Hit> R(Table<N> ns) => from s in ns.SolveSequence(Kind.A, (N n, Kind k) => (Kind)n.X) select new Hit(s.Row);")]
    [InlineData("CANOPY009", "=>", "[Rule] static Facts<Hit> R(Table<N> ns) => from s in ns.SolveSequence(Kind.A, (N n, Kind k) => n.Kind) select new Hit(s.Row);")]
    public void Rules(string id, string at, string source) => Rejects(id, at, $"static class Rules {{ {source} }}");

    [Theory]
    [InlineData("Facts<Hit> R(Table<N> ns) => from n in ns.Rows where !n.Hit select new Hit(n)")]
    [InlineData("Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.Low is null select new Hit(n)")]
    [InlineData("Facts<Hit> R(Table<N> ns) => from n in ns.Rows from v in n.Low where v > 3 select new Hit(n)")]
    [InlineData("Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.Low == 3 select new Hit(n)")]
    [InlineData("Facts<Low> R(Table<N> ns) => from n in ns.Rows from v in n.Low select new Low(n, v + 1)")]
    [InlineData("Facts<Low> R(Table<N> ns) => from n in ns.Rows from v in n.High select new Low(n, v)")]
    [InlineData("Facts<Low> R(Table<N> ns) => from n in ns.Rows from v in n.Low select new Low(n, Arithmetic.SubtractSaturating(3, v))")]
    [InlineData("Facts<One> R(Table<N> ns) => from n in ns.Rows from v in n.Low select new One(n, v)")]
    [InlineData("Facts<Total> R(Table<N> ns) => from n in ns.Rows where n.Hit select new Total(n, 1)")]
    [InlineData("Facts<One> R(Table<Hit> hits) => from h in hits group h by h.N into g select new One(g.Key, g.Count())")]
    [InlineData("Facts<One> R(Table<Hit> hits) => from p in (from h in hits orderby h.N select h).Number() select new One(p.Row.N, p.Position)")]
    [InlineData("Facts<Hit> R(Table<N> ns) => from n in ns.Rows where Low(n) select new Hit(n); static bool Low(Ref<N> n) => !n.Hit")]
    public void A_repeat_that_could_withdraw_a_fact(string rule) => Rejects(
        "CANOPY008", "R",
        $$"""
        [Repeat(BoundedBy = "nothing")]
        static class Again
        {
            [Rule] static {{rule}};
            [Rule] static Facts<Hit> Hits(Table<N> ns) => from n in ns.Rows where n.X == 1 select new Hit(n);
            [Rule] static Facts<Low> Lows(Table<N> ns) => from n in ns.Rows select new Low(n, n.X);
            [Rule] static Facts<High> Highs(Table<N> ns) => from n in ns.Rows select new High(n, n.X);
        }
        """);

    [Fact]
    public void A_repeat_without_a_bound() => Rejects(
        "CANOPY001", "Repeat",
        "[Repeat(BoundedBy = \"\")] static class Again { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows select new Hit(n); }");

    const string Keys = "[Fact(Combine.Any)] public readonly partial record struct Here(int At); [Fact(Combine.Any)] public readonly partial record struct There(int At); ";

    static string Repeated(string rules) => Keys + "[Repeat(BoundedBy = \"a\")] static class Again { [Rule] static Facts<Here> First(Table<N> ns) => from n in ns select new Here(n.X); " + rules + " }";

    [Theory]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all select new Here(here.At + 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At > 0 select new Here(here.At + 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At < 9 select new Here(here.At - 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At < 9 || here.At == 20 select new Here(here.At + 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At % 2 < 9 select new Here(here.At + 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At < 9 select new Here(Twice(here.At)); static int Twice(int x) => x * 2;")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all let after = here.At * 3 select new Here(after);")]
    public void A_repeat_that_makes_keys_without_end(string rules) => Rejects("CANOPY007", "Next", Repeated(rules));

    /// <summary>The message names the end that nothing keeps the key from going past.</summary>
    [Theory]
    [InlineData("here.At + 1", "true", "going up without end")]
    [InlineData("here.At - 1", "true", "going below without end")]
    [InlineData("here.At * 2 + 1", "true", "going either way without end")]
    [InlineData("here.At * 2 + 1", "here.At < 4", "going below without end")]
    [InlineData("here.At * 2 + 1", "here.At >= 0", "going up without end")]
    public void The_open_end_of_a_key_is_named(string key, string condition, string says) => Assert.Contains(says, Assert.Single(Build.Compile(Tables + Repeated(
        $"[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where {condition} select new Here({key});")).Errors, e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).GetMessage());

    [Theory]
    [InlineData("[Rule] static Facts<There> Next(Table<Here> all) => from here in all select new There(here.At + 1); [Rule] static Facts<Here> Back(Table<There> all) => from there in all select new Here(there.At);")]
    public void A_repeat_that_makes_keys_without_end_through_two_facts(string rules) => Rejects("CANOPY007", "Next", Repeated(rules));

    [Theory]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At < 100 select new Here(here.At + 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At > 0 select new Here(here.At - 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all, Table<N> ns) => from here in all join n in ns on here.At equals n.X select new Here(here.At + 1);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all let after = here.At + 2 where after <= 100 select new Here(after);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all where here.At < 100 && here.At > -100 select new Here(Twice(here.At)); static int Twice(int x) => x * 2;")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all select new Here(Math.Min(here.At + 1, 100));")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all select new Here((here.At + 1) % 100);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all select new Here((here.At * 5) & 255);")]
    [InlineData("[Rule] static Facts<Here> Next(Table<Here> all) => from here in all select new Here(here.At / 2);")]
    [InlineData("[Rule] static Facts<There> Next(Table<Here> all) => from here in all select new There(here.At + 1);")]
    public void A_repeat_whose_new_keys_are_bounded(string rules) =>
        Assert.Empty(Build.Compile(Tables + Repeated(rules)).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

    const string Levels = "[Table] public readonly partial record struct Block(int Growth); [Table] public readonly partial record struct Edge(Ref<Block> From, Ref<Block> To); "
        + "[Fact(Combine.Only)] public readonly partial record struct Depth(Ref<Block> At, int Values); [Fact(Combine.Only)] public readonly partial record struct Height(int At, int Values); "
        + "[Fact(Combine.Any)] public readonly partial record struct Seen(int At); ";

    static string Levelled(string rules) => Levels + "[Repeat(BoundedBy = \"a\")] static class Again { " + rules + " }";

    /// <summary>There is only one value for each row of an input, so a value that grows along its links ends: a second one is a defect.</summary>
    [Theory]
    [InlineData("[Rule] static Facts<Depth> First(Table<Block> all) => from b in all.Rows where b.Growth == 0 select new Depth(b, 0); [Rule] static Facts<Depth> Next(Table<Edge> edges) => from edge in edges from depth in edge.From.Depth select new Depth(edge.To, depth + edge.From.Growth);")]
    [InlineData("[Rule] static Facts<Depth> First(Table<Block> all) => from b in all.Rows where b.Growth == 0 select new Depth(b, 0); [Rule] static Facts<Seen> Told(Table<Depth> all) => from d in all select new Seen(d.Values); [Rule] static Facts<Depth> Next(Table<Edge> edges, Table<Seen> seen) => from edge in edges from depth in edge.From.Depth join one in seen on depth equals one.At select new Depth(edge.To, one.At + 1);")]
    public void A_repeat_with_one_value_for_each_row_of_an_input_is_accepted(string rules) =>
        Assert.Empty(Build.Compile(Tables + Levelled(rules)).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

    [Fact]
    public void A_repeat_with_one_value_for_each_computed_key_is_rejected_if_it_makes_keys_without_end() => Rejects("CANOPY007", "Next", Levelled(
        "[Rule] static Facts<Height> First(Table<Block> all) => from b in all.Rows select new Height(b.Growth, 0); [Rule] static Facts<Height> Next(Table<Height> all) => from h in all select new Height(h.Values + 1, h.Values + 1);"));

    [Fact]
    public void A_stage_that_reads_what_it_was_not_given() => Rejects(
        "CANOPY010", "R",
        "[Stage(Reads = [typeof(N)])] static class S { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows where n.Miss select new Hit(n); }");

    const string TwoStages = """
        [Stage(Reads = [typeof(N)])] static class Earlier { [Rule] static Facts<Hit> A(Table<N> ns) => from n in ns.Rows where n.X == 1 select new Hit(n); }
        [Stage(Reads = [typeof(N)])] static class Later
        {
            [Rule] static Facts<Hit> B(Table<N> ns) => from n in ns.Rows where n.X == 2 select new Hit(n);
            [Rule] static Facts<Miss> R(Table<N> ns) => from n in ns.Rows where n.Hit select new Miss(n);
        }
        [Pipeline(Inputs = [typeof(N), typeof(M)], Stages = [typeof(Earlier), typeof(Later)], Outputs = [typeof(Miss)])] static partial class P;
        """;

    /// <summary>A stage that makes a fact itself still has to say that it reads what an earlier stage made of it.</summary>
    [Fact]
    public void A_stage_that_reads_what_an_earlier_one_made_without_saying() => Rejects("CANOPY010", "R", TwoStages);

    [Fact]
    public void A_stage_that_says_that_it_reads_what_an_earlier_one_made() => Assert.Empty(
        Build.Compile(Tables + TwoStages.Replace("[Stage(Reads = [typeof(N)])] static class Later", "[Stage(Reads = [typeof(N), typeof(Hit)])] static class Later"))
            .Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

    /// <summary>An editor shows what analyzers say of the files that are open, which is not what they say of a whole project.</summary>
    [Fact]
    public async Task An_open_file_shows_what_is_wrong_in_it()
    {
        var (compilation, _) = Build.Compile(Tables + "static class Rules { [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows select new One(n, 1 / n.X); }");
        var checkedBy = compilation.WithAnalyzers([new Canopy.Compiler.CanopyAnalyzer()]);
        var said = new List<Microsoft.CodeAnalysis.Diagnostic>();
        foreach (var tree in compilation.SyntaxTrees) said.AddRange(await checkedBy.GetAnalyzerSemanticDiagnosticsAsync(compilation.GetSemanticModel(tree), null, default));
        var error = Assert.Single(said);
        Assert.Equal("CANOPY006", error.Id);
        Assert.Contains("1 / n.X", error.Location.SourceTree!.GetText().ToString(error.Location.SourceSpan));
    }

    [Fact]
    public void Rules_that_depend_on_each_other_outside_a_repeat() => Rejects(
        "CANOPY011", "R",
        """
        [Stage(Reads = [typeof(N)])] static class S
        {
            [Rule] static Facts<One> After(Table<N> ns) => from n in ns.Rows where n.Hit select new One(n, 1);
            [Rule] static Facts<Hit> R1(Table<N> ns) => from n in ns.Rows where n.Miss select new Hit(n);
            [Rule] static Facts<Miss> R2(Table<N> ns) => from n in ns.Rows where n.Hit select new Miss(n);
        }
        """);

    [Fact]
    public void Two_rules_with_one_name() => Rejects(
        "CANOPY001", "R",
        "[Stage(Reads = [typeof(N), typeof(M)])] static class S { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows select new Hit(n); [Rule] static Facts<Miss> R(Table<N> ns, Table<M> ms) => from n in ns.Rows select new Miss(n); }");

    [Fact]
    public void Every_rule_that_is_wrong_is_named()
    {
        var errors = Build.Compile(Tables + """
            [Stage(Reads = [typeof(N)])] static class S
            {
                [Rule] static Facts<Hit> First(Table<N> ns) => from n in ns.Rows where n.Miss select new Hit(n);
                [Rule] static Facts<One> Second(Table<N> ns) => from n in ns.Rows where n.Miss select new One(n, 1);
            }
            """).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
        Assert.Equal(["First", "Second"], errors.Select(e => e.Location.SourceTree!.GetText().ToString(e.Location.SourceSpan)).Order());
    }

    [Theory]
    [InlineData("Inputs = [typeof(N)], Stages = [typeof(S)], Outputs = [typeof(Hit)]")]
    [InlineData("Inputs = [typeof(N), typeof(M)], Stages = [typeof(S)], Outputs = [typeof(Miss)]")]
    [InlineData("Inputs = [typeof(N), typeof(M), typeof(Hit)], Stages = [typeof(S)]")]
    [InlineData("Inputs = [typeof(N), typeof(M)], Stages = [typeof(S2), typeof(S)]")]
    [InlineData("Inputs = [typeof(N), typeof(M)], Stages = [typeof(S), typeof(S)]")]
    [InlineData("Inputs = [typeof(N), typeof(M)], Stages = [typeof(N)]")]
    public void A_malformed_pipeline(string parts) => Rejects(
        "CANOPY001", "Pipeline",
        $$"""
        [Stage(Reads = [typeof(N)])] static class S { [Rule] static Facts<Hit> R(Table<N> ns) => from n in ns.Rows select new Hit(n); }
        [Stage(Reads = [typeof(N), typeof(Hit)])] static class S2 { [Rule] static Facts<One> R(Table<N> ns) => from n in ns.Rows where n.Hit select new One(n, 1); }
        [Pipeline({{parts}})] static partial class P;
        """);

    [Fact]
    public void A_state_may_be_found_out_from_any_value_of_an_enum() => Assert.Empty(Build.Compile(Tables + """
        static class Fine
        {
            [Rule] static Facts<Hit> R(Table<N> ns) => from s in ns.SolveSequence(Kind.A, (N n, Kind k) => n.Kind == Kind.B ? Kind.B : k) select new Hit(s.Row);
        }
        """).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error));

    [Fact]
    public void A_wrong_fact_that_rules_make()
    {
        // Rules that make it have the compiler look at it a second time, and the C# that uses it finds nothing made for it.
        var errors = Build.Compile(Tables + "[Fact(Combine.Max)] public readonly partial record struct T(int X, float Y); static class Rules { [Rule] static Facts<T> R(Table<N> ns) => from n in ns.Rows select new T(n.X, 1f); }").Errors
            .Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        Assert.Single(errors, e => e.Id == "CANOPY001");
        Assert.DoesNotContain(errors, e => e.GetMessage().Contains("Exception"));
    }

    [Fact]
    public void Nothing_that_only_looks_wrong() => Assert.Empty(Build.Compile(Tables + """
        static class Fine
        {
            [Rule] static Facts<One> Divide(Table<N> ns) => from n in ns.Rows select new One(n, n.X / 3 + 7 / Math.Max(n.X, 1) + (int)(9 % ((uint)n.X | 1)));
            [Rule] static Facts<One> Checked(Table<N> ns) => from n in ns where n.Next != null && n.Next.X > 1 from next in n.Next select new One(next, 1);
            [Rule] static Bytes Facts(Table<One> ones) => (from o in ones orderby o.N select o).WriteBytes(o => Write.Signed(o.V));
            [Rule] static Facts<One> Joined(Table<N> ns, Table<Hit> hits) =>
                from p in (from n in ns.Rows join h in hits on n equals h.N orderby n.X, h.N select n).Number() select new One(p.Row, p.Position);
        }

        [Repeat(BoundedBy = "nothing")]
        static class Again
        {
            [Rule] static Facts<Hit> Final(Table<N> ns) => from n in ns.Rows where !n.Miss && n.Total == 0 select new Hit(n);
            [Rule] static Facts<Hit> Rises(Table<N> ns) => from n in ns.Rows from v in n.Low where v < 3 || n.High > 4 && n.Hit select new Hit(n);
            [Rule] static Facts<Low> Falls(Table<N> ns) => from n in ns.Rows from v in n.Low from next in n.Next select new Low(next, Arithmetic.AddSaturating(Math.Min(v, 9), n.X));
        }
        """).Errors);

    /// <summary>Sections 2.3 to 2.9: what the build rejects and no test tries.</summary>
    [Theory]
    [InlineData("CANOPY003", "allocates an array", "static class R { static int F(int x) => new int[3].Length + x; [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); }")]
    [InlineData("CANOPY003", "allocates an object", "static class R { static int F(int x) => new object() is null ? 0 : x; [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); }")]
    [InlineData("CANOPY00", "uses a delegate", "static class R { static int F(int x) { Func<int, int> f = y => y + 1; return f(x); } [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); }")]
    [InlineData("CANOPY003", "has a local function", "static class R { static int F(int x) { return G(x); static int G(int y) => y + 1; } [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); }")]
    [InlineData("CANOPY004", "takes an argument by reference", "static class R { static int F(in int x) => x; [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); }")]
    [InlineData("CANOPY007", "calls itself through another", "static class R { static int F(int x) => x < 0 ? 0 : G(x - 1); static int G(int x) => F(x); [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); }")]
    [InlineData("CANOPY007", "loops with do", "static class R { static int F(int x) { do { x--; } while (x > 0); return x; } [Rule] static Facts<One> A(Table<N> ns) => from n in ns.Rows select new One(n, F(n.X)); }")]
    [InlineData("CANOPY004", "takes the smaller of two doubles", "static class R { [Rule] static Facts<Hit> A(Table<N> ns) => from n in ns.Rows where Math.Min(n.D, 1.0) > 0 select new Hit(n); }")]
    [InlineData("CANOPY003", "orders by a double", "static class R { [Rule] static Facts<One> A(Table<N> ns) => from p in (from n in ns.Rows orderby n.D, n select n).Number() select new One(p.Row, p.Position); }")]
    [InlineData("CANOPY005", "leaves its rows in an order with ties", "static class R { [Rule] static Facts<Hit> A(Table<N> ns) => from n in ns.Rows orderby n.X select new Hit(n); }")]
    [InlineData("CANOPY008", "writes bytes in a repeat", "[Repeat(BoundedBy = \"a\")] static class R { [Rule] static Facts<Hit> A(Table<N> ns) => from n in ns.Rows select new Hit(n); [Rule] static Bytes B(Table<N> ns) => (from n in ns.Rows orderby n select n).WriteBytes(n => Write.Byte(1)); }")]
    [InlineData("CANOPY008", "makes a nested fact outside of its repeat", "[Repeat(BoundedBy = \"a\")] static class R { [Rule] static Facts<Box> A(Table<Box> all) => from b in all.Rows where b.Nesting < 2 select new Box(b.X, b); } [Stage(Reads = [typeof(N)], Rules = [typeof(R)])] static class S { [Rule] static Facts<Box> B(Table<N> ns) => from n in ns.Rows select new Box(n.X, null); }")]
    [InlineData("CANOPY001", "nests a sum", "[Fact(Combine.Sum, Nesting = 2)] public readonly partial record struct T(int X, int Y);")]
    public void What_the_language_leaves_out(string id, string does, string source)
    {
        var errors = Build.Compile("""
            [Table] public readonly partial record struct N(int X, double D);
            [Fact(Combine.Any)] public readonly partial record struct Hit(Ref<N> N);
            [Fact(Combine.Only)] public readonly partial record struct One(Ref<N> N, int V);
            [Fact(Combine.Any, Nesting = 2)] public readonly partial record struct Box(int X, Ref<Box>? In);

            """ + source).Errors.Where(e => e.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error).ToList();
        Assert.True(errors.Count > 0 && errors.All(e => e.Id.StartsWith(id, StringComparison.Ordinal)), $"{does}: {string.Join("\n", errors)}");
    }
}
