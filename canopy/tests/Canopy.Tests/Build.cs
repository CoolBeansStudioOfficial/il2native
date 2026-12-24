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

    /// <summary>The options of a project that turns merging off.</summary>
    sealed class Unmerged : AnalyzerConfigOptionsProvider
    {
        sealed class Options(bool isGlobal) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) =>
                (value = isGlobal && key == "build_property.CanopyMerging" ? "false" : null) is not null;
        }

        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(true);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options(false);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options(false);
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
        CSharpGeneratorDriver.Create([new CanopyGenerator().AsSourceGenerator()], parseOptions: options, optionsProvider: isMerged ? null : new Unmerged())
            .RunGeneratorsAndUpdateCompilation(compilation, out var generated, out var failures);
        var found = generated.WithAnalyzers([new CanopyAnalyzer()]).GetAllDiagnosticsAsync().GetAwaiter().GetResult();
        return (generated, [.. failures.Concat(found).Where(d => d.Severity >= DiagnosticSeverity.Warning && !d.IsSuppressed)]);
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
