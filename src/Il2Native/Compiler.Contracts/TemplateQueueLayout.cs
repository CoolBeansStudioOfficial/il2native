using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Queue and cooperative worker handoff layout. Import workers publish their
// result into the job they own; only the middle-end join extends the tail.
internal static class TemplateQueueLayout
{
    internal const int Workers = 8, DecodedTemplate = 13, Job = 14, Scratch = Workers * Job;
    internal const uint ReusedTemplate = 0x40000000;
    internal const int Tail = 0, Used = 1, Error = 2, ProtectedCalls = 3, Head = 10, SymbolicInstances = 11, DiagnosticMethod = 12, TemplatesDecoded = 13, StateWidth = 14;
}

[InlineArray(8)]
internal struct TemplateBody<T> { private T first; }

internal readonly record struct ScannedEntry<T>(T Status, T Instructions, T Reached, T Edges, T LastOffset,
    T ConstantShape, T Value, T DiagnosticToken);

internal interface ITemplateBodySource<T>
{
    void Describe(T definition, T suppressed, scoped Span<T> body);
}
