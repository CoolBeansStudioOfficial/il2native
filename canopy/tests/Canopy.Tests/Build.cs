using System.Collections.Immutable;
using System.Reflection;
using Canopy;
using Canopy.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace CanopyTests;

/// <summary>Builds a project from source as the SDK would: generator, compiler and analyzer.</summary>
static class Build
{
    static readonly ImmutableArray<MetadataReference> References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(path => Path.GetFileName(path).StartsWith("System.", StringComparison.Ordinal) || path == typeof(Table<>).Assembly.Location)
            .Select(path => MetadataReference.CreateFromFile(path))];

    const string Usings = "global using System; global using System.Numerics; global using Canopy;";

    /// <summary>The options of a project that sets some properties.</summary>
    public sealed class Properties(params (string Name, string Value)[] set) : AnalyzerConfigOptionsProvider
    {
        sealed class Options(IEnumerable<(string Name, string Value)> set) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) =>
                (value = set.Where(p => key == $"build_property.{p.Name}").Select(p => p.Value).FirstOrDefault()) is not null;
        }

        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(set);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options([]);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options([]);
    }

    public static (Compilation Compilation, ImmutableArray<Diagnostic> Errors) Compile(string source, string name = "Program", params MetadataReference[] references) =>
        Compile(source, name, true, references);

    static (Compilation Compilation, ImmutableArray<Diagnostic> Errors) Compile(string source, string name, bool isMerged, MetadataReference[] references)
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp14);
        var compilation = CSharpCompilation.Create(
            name, [CSharpSyntaxTree.ParseText(source, options), CSharpSyntaxTree.ParseText(Usings, options)],
            [.. References, .. references],
            new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new CanopyGenerator().AsSourceGenerator()], parseOptions: options, optionsProvider: isMerged ? null : new Properties(("CanopyMerging", "false")))
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var failures);
        var found = generated.WithAnalyzers([new CanopyAnalyzer()]).GetAllDiagnosticsAsync().GetAwaiter().GetResult();
        return (generated, [.. failures.Concat(found).Where(d => d.Severity >= DiagnosticSeverity.Warning && !d.IsSuppressed)]);
    }

    /// <summary>A program as a compiler of the test's own writes it: what is built, and the text of all its files.</summary>
    public static (Compilation Compilation, string Files) With(string source, CanopyGenerator canopy)
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp14);
        var compilation = CSharpCompilation.Create(
            "Program", [CSharpSyntaxTree.ParseText(source, options), CSharpSyntaxTree.ParseText(Usings, options)], References,
            new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        var driver = CSharpGeneratorDriver.Create([canopy.AsSourceGenerator()], parseOptions: options).RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _);
        return (generated, string.Concat(driver.GetRunResult().Results.Single().GeneratedSources.Select(s => s.SourceText.ToString())));
    }

    /// <summary>What the generator itself says of a project with these properties.</summary>
    public static ImmutableArray<Diagnostic> Reported(string source, params (string Name, string Value)[] properties)
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp14);
        var compilation = CSharpCompilation.Create(
            "Program", [CSharpSyntaxTree.ParseText(source, options), CSharpSyntaxTree.ParseText(Usings, options)], References,
            new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new CanopyGenerator().AsSourceGenerator()], parseOptions: options, optionsProvider: new Properties(properties))
            .RunGeneratorsAndUpdateCompilation(compilation, out _, out var reported);
        return reported;
    }

    public static byte[] Emit(Compilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics));
        return stream.ToArray();
    }

    /// <param name="isMerged">Whether steps are merged into larger kernels, and programs solved.</param>
    public static Assembly Load(string source, bool isMerged = true) => Assembly.Load(Image(source, isMerged));

    /// <summary>A program that must compile, as an assembly.</summary>
    public static byte[] Image(string source, bool isMerged = true)
    {
        var (compilation, errors) = Compile(source, "Program", isMerged, []);
        Assert.True(errors.IsEmpty, string.Join("\n", errors.Select(e => $"{e}\n  {e.Location.SourceTree?.GetText().Lines.GetLineFromPosition(e.Location.SourceSpan.Start)}")));
        return Emit(compilation);
    }
}
