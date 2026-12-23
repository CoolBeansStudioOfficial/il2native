using System.Collections.Immutable;
using System.Runtime.Loader;
using Canopy;
using Canopy.Compiler;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace CanopyTests;

/// <summary>Canopy's compiler has rules of its own, so it builds itself.</summary>
public class ItselfTests
{
    static string Folder([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "../../src/Canopy.Compiler"));

    /// <summary>What a Canopy makes of a project, by the names of the files.</summary>
    static (Compilation Compilation, ImmutableSortedDictionary<string, string> Files) Made(IIncrementalGenerator canopy, CSharpCompilation project, CSharpParseOptions options)
    {
        var driver = CSharpGeneratorDriver.Create([canopy.AsSourceGenerator()], parseOptions: options).RunGeneratorsAndUpdateCompilation(project, out var compilation, out var failures);
        Assert.Empty(failures);
        return (compilation, driver.GetRunResult().Results.Single().GeneratedSources.ToImmutableSortedDictionary(s => s.HintName, s => s.SourceText.ToString()));
    }

    [Fact]
    public void Canopy_builds_itself()
    {
        var options = new CSharpParseOptions(LanguageVersion.CSharp14);
        var sources = Directory.GetFiles(Folder(), "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));
        const string Usings = "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq; global using System.Threading; global using System.Threading.Tasks;";
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is var name && (name.StartsWith("System.", StringComparison.Ordinal) || name.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal) || p == typeof(Table<>).Assembly.Location))
            .Select(p => MetadataReference.CreateFromFile(p));
        var compiling = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable, deterministic: true);
        var project = CSharpCompilation.Create("Canopy.Compiler", [.. sources.Select(f => CSharpSyntaxTree.ParseText(File.ReadAllText(f), options, f)), CSharpSyntaxTree.ParseText(Usings, options)], references, compiling);

        // This Canopy builds the next one, and that one writes the same.
        var (compilation, first) = Made(new CanopyGenerator(), project, options);
        Assert.Contains(first.Keys, name => name.EndsWith(".Pipeline.g.cs", StringComparison.Ordinal));
        var next = new AssemblyLoadContext("the next Canopy", isCollectible: true);
        using var image = new MemoryStream();
        var built = compilation.Emit(image);
        Assert.True(built.Success, string.Join("\n", built.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
        image.Position = 0;
        var (_, second) = Made((IIncrementalGenerator)Activator.CreateInstance(next.LoadFromStream(image).GetType("Canopy.Compiler.CanopyGenerator")!)!, project, options);
        Assert.Equal(first.Keys, second.Keys);
        foreach (var (name, text) in first) Assert.True(text == second[name], $"{name} differs.");
    }
}
