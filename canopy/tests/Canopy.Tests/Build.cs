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

    public static (Compilation Compilation, ImmutableArray<Diagnostic> Errors) Compile(string source, string name = "Program", params MetadataReference[] references)
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp14);
        var compilation = CSharpCompilation.Create(
            name, [CSharpSyntaxTree.ParseText(source, options), CSharpSyntaxTree.ParseText(Usings, options)],
            [.. References, .. references],
            new(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create([new CanopyGenerator().AsSourceGenerator()], parseOptions: options)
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

    public static Assembly Load(string source)
    {
        var (compilation, errors) = Compile(source);
        Assert.True(errors.IsEmpty, string.Join("\n", errors.Select(e => $"{e}\n  {e.Location.SourceTree?.GetText().Lines.GetLineFromPosition(e.Location.SourceSpan.Start)}")));
        return Assembly.Load(Emit(compilation));
    }
}
