using System.Collections.Immutable;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// The verified low-stage product. The driver, not the middle end, invokes the writer.
internal sealed record LoweredProgram(LowModuleView Module, bool Optimize)
{
    internal ImmutableArray<Diagnostic> Diagnostics { get; init; } = [];
}
