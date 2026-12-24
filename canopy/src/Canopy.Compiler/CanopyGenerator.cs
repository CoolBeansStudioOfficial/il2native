using System.Text;
using Canopy.Compiler.Generation;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Canopy.Compiler;

/// <summary>
/// The most kernels that a pipeline may have for one back end, over its solved and unsolved forms, and the most characters they may be
/// together. A project sets others as CanopyMostKernels and CanopyMostKernelSize.
/// </summary>
/// <param name="IsShown">
/// Whether what each pipeline came to is printed in the build output, which a project asks for as CanopyReport. Otherwise it is only
/// information, which an editor shows.
/// </param>
readonly record struct Budget(int Kernels, long Size, bool IsShown = false)
{
    public static Budget Usual => new(4096, 16_000_000);
}

/// <summary>Adds to a project what its tables, rules and pipelines need to be used and run.</summary>
[Generator]
public sealed class CanopyGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context) =>
        context.RegisterSourceOutput(
            context.CompilationProvider.Combine(context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
                (Is(options.GlobalOptions, "CanopyMerging"), Is(options.GlobalOptions, "CanopyCards"), BudgetOf(options.GlobalOptions)))),
            static (output, source) => Generate(output, source.Left, source.Right.Item1, source.Right.Item2, source.Right.Item3));

    /// <summary>Whether a project leaves something on, as it is unless it says otherwise.</summary>
    static bool Is(AnalyzerConfigOptions options, string property) => !(options.TryGetValue($"build_property.{property}", out var value) && value == "false");

    static Budget BudgetOf(AnalyzerConfigOptions options) => new(
        options.TryGetValue("build_property.CanopyMostKernels", out var kernels) && int.TryParse(kernels, out var most) ? most : Budget.Usual.Kernels,
        options.TryGetValue("build_property.CanopyMostKernelSize", out var size) && long.TryParse(size, out var largest) ? largest : Budget.Usual.Size,
        options.TryGetValue("build_property.CanopyReport", out var shown) && shown == "true");

    static void Generate(SourceProductionContext output, Compilation compilation, bool isMerged, bool hasCards, Budget budget)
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
        foreach (var missing in program.Missing) output.ReportDiagnostic(missing);
        foreach (var (name, code) in PipelineWriter.Write(program, isMerged, hasCards, budget, output.ReportDiagnostic)) output.AddSource(name, SourceText.From(code, code.Length, Encoding.UTF8));
        if (program.Library is { } library) output.AddSource("Library.g.cs", PipelineWriter.WriteLibrary(library));
    }
}
