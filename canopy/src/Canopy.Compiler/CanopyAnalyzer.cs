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
        context.RegisterCompilationAction(static analysis =>
        {
            foreach (var problem in ProgramReader.Read(analysis.Compilation, analysis.CancellationToken).Problems)
                analysis.ReportDiagnostic(problem);
        });
    }
}
