using System.Text;
using Canopy.Compiler.Generation;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace Canopy.Compiler;

/// <summary>Adds to a project what its tables, rules and pipelines need to be used and run.</summary>
[Generator]
public sealed class CanopyGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(
            context.CompilationProvider.Combine(context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
                !(options.GlobalOptions.TryGetValue("build_property.CanopyMerging", out var merging) && merging == "false"))),
            static (output, source) => Generate(output, source.Left, source.Right));

    static void Generate(SourceProductionContext output, Compilation compilation, bool isMerged)
    {
        var tables = ProgramReader.ReadTables(compilation, output.CancellationToken);
        var trees = new List<SyntaxTree>();
        var options = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions;
        foreach (var (table, code) in tables.Tables.Zip(TableWriter.Write(tables.Tables, tables.Model)))
        {
            var text = SourceText.From(code, code.Length, Encoding.UTF8);
            output.AddSource($"{table.Table.Name}.g.cs", text);
            trees.Add(CSharpSyntaxTree.ParseText(text, options, cancellationToken: output.CancellationToken));
        }

        // Rules use the properties that were just written, so they are read with them in place.
        var program = ProgramReader.Read(compilation.AddSyntaxTrees(trees), output.CancellationToken);
        foreach (var holder in program.Rules.GroupBy(r => r.Symbol.ContainingType, SymbolEqualityComparer.Default))
        {
            var type = (INamedTypeSymbol)holder.Key!;
            output.AddSource($"{Names.Of(type)}.Rules.g.cs", PipelineWriter.WriteRules(type, holder));
        }

        if (program.Library is { } library) output.AddSource("Library.g.cs", PipelineWriter.WriteLibrary(library));
        foreach (var pipeline in program.Pipelines)
            output.AddSource($"{pipeline.Plan.Name}.Pipeline.g.cs", PipelineWriter.Write(pipeline, isMerged));
    }
}
