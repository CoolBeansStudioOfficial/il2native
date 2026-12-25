using Canopy;
using Canopy.Compiler;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace CanopyTests;

/// <summary>
/// An editor and a compiler that stays have the generator run again after every change. What the change does not touch is
/// not solved, divided and written again, and the analyzer beside the generator does not read the project a second time.
/// </summary>
public class IncrementalTests
{
    const string Rules = """
        [Table] public readonly partial record struct N(int X);
        [Fact(Combine.Any)] public readonly partial record struct A(Ref<N> N);
        [Stage(Reads = [typeof(N)])] public static class One { [Rule] static Facts<A> R(Table<N> ns) => from n in ns.Rows where n.X == 1 select new A(n); }
        [Pipeline(Inputs = [typeof(N)], Stages = [typeof(One)], Outputs = [typeof(A)])] public static partial class P;
        """;

    const string Elsewhere = "static class Elsewhere { public static int F() => 1; }";

    static readonly CSharpParseOptions Options = new(LanguageVersion.CSharp14);

    static SyntaxTree Tree(string source, string path) => CSharpSyntaxTree.ParseText(source, Options, path);

    static CSharpCompilation Project(string rules, string elsewhere) => CSharpCompilation.Create(
        "Program", [Tree(rules, "Rules.cs"), Tree(elsewhere, "Elsewhere.cs"), Tree("global using Canopy;", "Usings.cs")],
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal) || path == typeof(Table<>).Assembly.Location)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))],
        new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    static GeneratorDriver Driver() => CSharpGeneratorDriver.Create(
        [new CanopyGenerator().AsSourceGenerator()], parseOptions: Options, driverOptions: new(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));

    static IncrementalStepRunReason Reason(GeneratorDriver driver, string step) =>
        Assert.Single(Assert.Single(driver.GetRunResult().Results).TrackedSteps[step]).Outputs[0].Reason;

    static List<string> Files(GeneratorDriver driver) =>
        [.. driver.GetRunResult().GeneratedTrees.Select(t => t.FilePath + t).Order(StringComparer.Ordinal)];

    [Theory]
    [InlineData(Rules, "static class Elsewhere { public static int F() => 2; }")]
    [InlineData("// Above everything.\n\n" + Rules, Elsewhere)]
    public void A_change_that_touches_no_declaration_writes_nothing_again(string rules, string elsewhere)
    {
        var first = Driver().RunGenerators(Project(Rules, Elsewhere));
        var second = first.RunGenerators(Project(rules, elsewhere));
        Assert.Contains(Reason(second, CanopyGenerator.WritingStep), (IncrementalStepRunReason[])[IncrementalStepRunReason.Cached, IncrementalStepRunReason.Unchanged]);
        Assert.Equal(Files(first), Files(second));

        // What is said of the pipeline moves with it.
        var said = Assert.Single(second.GetRunResult().Diagnostics, d => d.Id == "CANOPY012");
        Assert.Equal(rules == Rules ? 3 : 5, said.Location.GetLineSpan().StartLinePosition.Line);
    }

    [Fact]
    public void What_is_written_for_a_pipeline_depends_on_no_other()
    {
        const string Mine = """
            [Table] public readonly partial record struct M(int X, int Y);
            [Fact(Combine.Any)] public readonly partial record struct C(Ref<M> M);
            [Stage(Reads = [typeof(M)])] public static class Three { [Rule] static Facts<C> R(Table<M> ms) => from m in ms.Rows where m.X == m.Y select new C(m); }
            [Pipeline(Inputs = [typeof(M)], Stages = [typeof(Three)], Outputs = [typeof(C)])] public static partial class Q;
            """;
        const string Before = """
            [Fact(Combine.Any)] public readonly partial record struct D(Ref<M> M);
            [Stage(Reads = [typeof(M)])] public static class Four { [Rule] static Facts<D> S(Table<M> ms) => from m in ms.Rows where m.Y == m.X + 1 select new D(m); }
            [Pipeline(Inputs = [typeof(M)], Stages = [typeof(Four)], Outputs = [typeof(D)])] public static partial class O;
            """;
        // The plan that a pipeline carries is left out: reading numbers variables through all rules of a project, so it does depend on them.
        static string Written(string rules) => System.Text.RegularExpressions.Regex.Replace(
            Assert.Single(Driver().RunGenerators(Project(rules, Elsewhere)).GetRunResult().GeneratedTrees, t => t.FilePath.EndsWith("Q.Pipeline.g.cs", StringComparison.Ordinal)).ToString(),
            "Unpack\\(\"[^\"]*\"", "");
        Assert.Equal(Written(Mine), Written(Before + "\n" + Mine));
    }

    [Fact]
    public void A_change_to_a_rule_is_written()
    {
        var first = Driver().RunGenerators(Project(Rules, Elsewhere));
        var second = first.RunGenerators(Project(Rules.Replace("n.X == 1", "n.X == 2"), Elsewhere));
        Assert.Equal(IncrementalStepRunReason.Modified, Reason(second, CanopyGenerator.WritingStep));
        Assert.NotEqual(Files(first), Files(second));
        Assert.Equal(Files(Driver().RunGenerators(Project(Rules.Replace("n.X == 1", "n.X == 2"), Elsewhere))), Files(second));
    }

    [Fact]
    public async Task The_analyzer_takes_what_the_generator_read_of_the_same_files()
    {
        var project = Project(Rules.Replace("where n.X == 1", "where 10 / n.X == 1"), Elsewhere);
        Assert.Null(SharedReading.Find(project));
        Driver().RunGeneratorsAndUpdateCompilation(project, out var generated, out _);
        var taken = SharedReading.Find(generated);
        Assert.Equal("CANOPY006", Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<Diagnostic>>(taken)).Id);
        Assert.Null(SharedReading.Find(generated.AddSyntaxTrees(Tree("class Other;", "Other.cs"))));

        // Alone, it reads the project itself and finds the same.
        var alone = await project.WithAnalyzers([new CanopyAnalyzer()]).GetAnalyzerDiagnosticsAsync();
        Assert.Contains(alone, d => d.Id == "CANOPY006");
    }

    /// <summary>Everything that a run gives: its files, and what it says with where and how loudly.</summary>
    static List<string> All(GeneratorDriver driver) =>
        [.. Files(driver), .. driver.GetRunResult().Diagnostics.Select(d => $"{d.Severity} {d.Id} {d.Location.GetLineSpan()} {d.GetMessage()}").Order(StringComparer.Ordinal)];

    /// <summary>A run after a change gives what a run that has seen nothing else gives, and not what was given before it.</summary>
    static void IsAsNew(Compilation before, Compilation after, (string, string)[] set, (string, string)[] then)
    {
        var first = Driver().WithUpdatedAnalyzerConfigOptions(new Build.Properties(set)).RunGenerators(before);
        var second = first.WithUpdatedAnalyzerConfigOptions(new Build.Properties(then)).RunGenerators(after);
        Assert.Equal(All(Driver().WithUpdatedAnalyzerConfigOptions(new Build.Properties(then)).RunGenerators(after)), All(second));
        Assert.NotEqual(All(first), All(second));
    }

    [Theory]
    [InlineData("CanopyMerging", "false")]
    [InlineData("CanopyCards", "false")]
    [InlineData("CanopyReport", "true")]
    [InlineData("CanopyMostKernels", "1")]
    [InlineData("CanopyMostKernelSize", "100")]
    public void A_property_that_is_set_between_two_runs_counts(string property, string value) =>
        IsAsNew(Project(Rules, Elsewhere), Project(Rules, Elsewhere), [], [(property, value)]);

    [Fact]
    public void A_pipeline_that_moves_to_a_namespace_is_written_there() =>
        IsAsNew(Project(Rules, Elsewhere), Project(Rules.Replace("[Table]", "namespace Somewhere; [Table]"), Elsewhere), [], []);

    [Fact]
    public void A_message_follows_the_pipeline_it_is_about() =>
        IsAsNew(Project(Rules, Elsewhere), Project("\n" + Rules, Elsewhere), [], []);

    [Fact]
    public void A_table_that_is_no_longer_public_is_written_as_it_now_is()
    {
        var after = Project(Rules.Replace("public readonly partial record struct N", "internal readonly partial record struct N").Replace("public readonly partial record struct A", "internal readonly partial record struct A").Replace("public static", "internal static"), Elsewhere);
        var second = Driver().RunGenerators(Project(Rules, Elsewhere)).RunGenerators(after);
        Assert.Equal(All(Driver().RunGenerators(after)), All(second));
    }

    [Fact]
    public void A_rule_of_a_referenced_library_that_changes_is_written_again()
    {
        const string Stages = """
            [Table] public readonly partial record struct N(int X);
            [Fact(Combine.Any)] public readonly partial record struct A(Ref<N> N);
            [Stage(Reads = [typeof(N)])] public static class One { [Rule] public static Facts<A> R(Table<N> ns) => from n in ns.Rows where n.X == 1 select new A(n); }
            """;
        const string Pipeline = "[Pipeline(Inputs = [typeof(N)], Stages = [typeof(One)], Outputs = [typeof(A)])] public static partial class P;";
        Compilation With(string stages) => Project(Pipeline, Elsewhere)
            .AddReferences(MetadataReference.CreateFromImage(Build.Emit(Build.Compile(stages, "Stages").Compilation)));
        IsAsNew(With(Stages), With(Stages.Replace("n.X == 1", "n.X == 2")), [], []);
    }
}
