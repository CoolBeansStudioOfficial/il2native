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
    /// <summary>The name of the step that reads a project, for whoever follows which steps run again.</summary>
    public const string ReadingStep = "CanopyReading";

    /// <summary>The name of the step that solves, divides and writes the pipelines.</summary>
    public const string WritingStep = "CanopyWriting";

    /// <summary>The numbers that decide how steps are put into kernels. Only a test and the tool that measures them give others than the recorded ones.</summary>
    internal IReadOnlyList<Rules.Chosen> Measured { get; init; } = Division.Measured.All;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var measured = Measured;
        var settings = context.AnalyzerConfigOptionsProvider.Select(static (options, _) =>
            (IsMerged: Is(options.GlobalOptions, "CanopyMerging"), HasCards: Is(options.GlobalOptions, "CanopyCards"), Budget: BudgetOf(options.GlobalOptions)));

        // Reading is done again after every change. What it comes to decides what is written again.
        var read = context.CompilationProvider.Combine(settings)
            .Select(static (source, cancel) => RoomForDepth.Run(() => Read(source.Left, source.Right.IsMerged, source.Right.HasCards, source.Right.Budget, cancel)))
            .WithTrackingName(ReadingStep);
        var written = read.Select(static (read, _) => read.Declared).Select((declared, _) => RoomForDepth.Run(() => Written.Of(declared, measured))).WithTrackingName(WritingStep);

        context.RegisterSourceOutput(read, static (output, read) =>
        {
            foreach (var (name, code) in read.Tables) output.AddSource(name, code);
            foreach (var missing in read.Missing) output.ReportDiagnostic(missing);
        });
        context.RegisterSourceOutput(written.Combine(read.Select(static (read, _) => read.Places)), static (output, source) =>
        {
            foreach (var (name, code) in source.Left.Files) output.AddSource(name, code);
            foreach (var (pipeline, problem, arguments) in source.Left.Reports)
                output.ReportDiagnostic(Diagnostic.Create(problem, source.Right[pipeline], arguments));
        });
    }

    /// <summary>What one reading of a project came to.</summary>
    /// <param name="Tables">What Canopy adds to each table.</param>
    /// <param name="Declared">All that the writer of the pipelines reads.</param>
    /// <param name="Places">Where each pipeline is declared.</param>
    sealed record ProjectReading(
        IReadOnlyList<(string Name, SourceText Code)> Tables, Declared Declared, IReadOnlyList<Diagnostic> Missing, Places Places);

    /// <summary>Where pipelines are, equal if all of them are where they were.</summary>
    sealed class Places(IReadOnlyList<Location?> all) : IEquatable<Places>
    {
        public Location? this[int pipeline] => all[pipeline];

        public bool Equals(Places? other) => other is not null && all.Count == other.Count && Enumerable.Range(0, all.Count).All(i => Equals(all[i], other[i]));

        int Count => all.Count;

        public override bool Equals(object? other) => Equals(other as Places);

        public override int GetHashCode() => all.Count;
    }

    /// <summary>The files of the rules and pipelines, and what is to be said of each pipeline.</summary>
    sealed record Written(IReadOnlyList<(string Name, SourceText Code)> Files, IReadOnlyList<(int Pipeline, DiagnosticDescriptor Problem, object[] Arguments)> Reports)
    {
        public static Written Of(Declared declared, IReadOnlyList<Rules.Chosen> measured)
        {
            var reports = new List<(int, DiagnosticDescriptor, object[])>();
            var files = PipelineWriter.Write(declared, measured, (pipeline, problem, arguments) => reports.Add((pipeline, problem, arguments)))
                .Select(f => (f.Name, SourceText.From(f.Code, f.Code.Length, Encoding.UTF8))).ToList();
            if (declared.Library is { } library) files.Add(("Library.g.cs", SourceText.From(PipelineWriter.WriteLibrary(library), Encoding.UTF8)));
            return new(files, reports);
        }
    }

    static ProjectReading Read(Compilation compilation, bool isMerged, bool hasCards, Budget budget, CancellationToken cancel)
    {
        var tables = ProgramReader.ReadTables(compilation, cancel);
        var trees = new List<SyntaxTree>();
        var files = new List<(string, SourceText)>();
        var options = compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions;
        foreach (var (table, code) in tables.Tables.Zip(TableWriter.Write(tables.Tables, tables.Model)))
        {
            var text = SourceText.From(code, code.Length, Encoding.UTF8);
            files.Add(($"{table.Table.Name}.g.cs", text));
            trees.Add(CSharpSyntaxTree.ParseText(text, options, cancellationToken: cancel));
        }

        // Rules use the properties that were just written, so they are read with them in place.
        var whole = compilation.AddSyntaxTrees(trees);
        var program = ProgramReader.Read(whole, cancel);
        SharedReading.Keep(compilation, [.. program.Problems]);
        // What is refused is not copied: the copies would only say the same again.
        var (exact, rules) = ExactRules.Write(whole, program.Problems.Any(p => p.Severity == DiagnosticSeverity.Error) ? [] : [.. program.Rules.Select(r => r.Symbol)], cancel);
        files.AddRange(exact.Select(f => (f.Name, SourceText.From(f.Code, Encoding.UTF8))));
        return new(
            files, Declared.Of(program, isMerged, hasCards, budget, rules), program.Missing,
            new([.. program.Pipelines.Select(p => p.Symbol.Locations.FirstOrDefault())]));
    }

    /// <summary>Whether a project leaves something on, as it is unless it says otherwise.</summary>
    static bool Is(AnalyzerConfigOptions options, string property) => !(options.TryGetValue($"build_property.{property}", out var value) && value == "false");

    static Budget BudgetOf(AnalyzerConfigOptions options) => new(
        options.TryGetValue("build_property.CanopyMostKernels", out var kernels) && int.TryParse(kernels, out var most) ? most : Budget.Usual.Kernels,
        options.TryGetValue("build_property.CanopyMostKernelSize", out var size) && long.TryParse(size, out var largest) ? largest : Budget.Usual.Size,
        options.TryGetValue("build_property.CanopyReport", out var shown) && shown == "true");
}
