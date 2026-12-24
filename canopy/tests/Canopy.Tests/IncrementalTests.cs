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
}
