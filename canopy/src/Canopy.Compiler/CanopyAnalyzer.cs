using System.Collections.Immutable;
using Canopy.Compiler.Reading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Canopy.Compiler;

/// <summary>Reports, at the offending code, everything that is C# but not Canopy.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class CanopyAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [.. Problems.All];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            // An editor asks about the files that are open, so what is said of a file is reported when that file is looked at. The rules
            // of a project are read as one whole, once for each compilation, by whichever file is looked at first.
            var found = new Found(start.Compilation);
            start.RegisterSemanticModelAction(model =>
            {
                foreach (var problem in found.Read(model.CancellationToken))
                    if (problem.Location.SourceTree == model.SemanticModel.SyntaxTree)
                        model.ReportDiagnostic(problem);
            });
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var problem in found.Read(end.CancellationToken))
                    if (problem.Location.SourceTree is null)
                        end.ReportDiagnostic(problem);
            });
        });
    }

    /// <summary>What is wrong with one compilation. A reading that was cancelled is begun again by who asks next.</summary>
    sealed class Found(Compilation compilation)
    {
        readonly Lock turn = new();
        IReadOnlyList<Diagnostic>? problems;

        public IReadOnlyList<Diagnostic> Read(CancellationToken cancel)
        {
            lock (turn) return problems ??= SharedReading.Find(compilation) ?? RoomForDepth.Run(() => ProgramReader.Read(compilation, cancel)).Problems;
        }
    }
}
