using System.Text;
using Canopy.Compiler.Generation;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Canopy.Compiler;

/// <summary>Adds to a project what its tables, rules and pipelines need to be used and run.</summary>
[Generator]
public sealed class CanopyGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(
            context.CompilationProvider.Combine(context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
                (Is(options.GlobalOptions, "CanopyMerging"), Is(options.GlobalOptions, "CanopyCards")))),
            static (output, source) => Generate(output, source.Left, source.Right.Item1, source.Right.Item2));

    /// <summary>Whether a project leaves something on, as it is unless it says otherwise.</summary>
    static bool Is(AnalyzerConfigOptions options, string property) => !(options.TryGetValue($"build_property.{property}", out var value) && value == "false");

    static void Generate(SourceProductionContext output, Compilation compilation, bool isMerged, bool hasCards)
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
        foreach (var (name, code) in PipelineWriter.Write(program, isMerged, hasCards)) output.AddSource(name, SourceText.From(code, code.Length, Encoding.UTF8));
        if (program.Library is { } library) output.AddSource("Library.g.cs", PipelineWriter.WriteLibrary(library));
    }
}
