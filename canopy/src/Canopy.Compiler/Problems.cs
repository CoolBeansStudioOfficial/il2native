using Microsoft.CodeAnalysis;

namespace Canopy.Compiler;

/// <summary>Everything the build rejects. The messages say what is wrong and what to do instead.</summary>
static class Problems
{
    public static readonly DiagnosticDescriptor Declaration = New(1, "Malformed declaration");
    public static readonly DiagnosticDescriptor Type = New(2, "Unsupported type");
    public static readonly DiagnosticDescriptor Operation = New(3, "Unsupported operation");
    public static readonly DiagnosticDescriptor SideEffect = New(4, "Side effect");
    public static readonly DiagnosticDescriptor Tie = New(5, "Possible tie");
    public static readonly DiagnosticDescriptor Division = New(6, "Unguarded division");
    public static readonly DiagnosticDescriptor Unbounded = New(7, "Loop or recursion without a constant limit");
    public static readonly DiagnosticDescriptor Withdrawal = New(8, "A repeat could withdraw a fact");
    public static readonly DiagnosticDescriptor States = New(9, "Unsuitable tree state");
    public static readonly DiagnosticDescriptor NotGiven = New(10, "A stage reads what it was not given");
    public static readonly DiagnosticDescriptor Cycle = New(11, "Rules depend on each other outside a repeat");

    public static readonly DiagnosticDescriptor Kernels = new("CANOPY012", "What a pipeline came to", "{0}: {1}", "Canopy", DiagnosticSeverity.Info, isEnabledByDefault: true);
    // The build output has only warnings and errors, so a project that asks for the report gets it as a warning.
    public static readonly DiagnosticDescriptor ShownKernels = new("CANOPY012", "What a pipeline came to", "{0}: {1}", "Canopy", DiagnosticSeverity.Warning, isEnabledByDefault: true);
    public static readonly DiagnosticDescriptor OverBudget = new(
        "CANOPY013", "A pipeline has more kernels than its budget", "{0}: {1}. Fewer rules or outputs make it smaller, or the project raises CanopyMostKernels or CanopyMostKernelSize.",
        "Canopy", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    /// <summary>Said by the generator itself: a build that fails for what is missing does not show what an analyzer found.</summary>
    public static readonly DiagnosticDescriptor NotGenerated = New(14, "A pipeline is not generated");

    public static readonly DiagnosticDescriptor[] All =
        [Declaration, Type, Operation, SideEffect, Tie, Division, Unbounded, Withdrawal, States, NotGiven, Cycle];

    static DiagnosticDescriptor New(int number, string title) =>
        new($"CANOPY{number:000}", title, "{0}", "Canopy", DiagnosticSeverity.Error, isEnabledByDefault: true);
}

/// <summary>Stops reading a declaration because it is not valid Canopy.</summary>
sealed class Rejected(DiagnosticDescriptor problem, Location? location, string message) : Exception(message)
{
    public Diagnostic Diagnostic { get; } = Diagnostic.Create(problem, location ?? Location.None, message);
}

/// <summary>Stops reading a declaration that the C# compiler reports itself.</summary>
sealed class NotCSharp : Exception;
