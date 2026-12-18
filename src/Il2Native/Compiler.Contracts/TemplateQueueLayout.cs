namespace Il2Native.Compiler.Resident;

// Queue and cooperative worker handoff layout. Import workers publish their
// result into the job they own; only the middle-end join extends the tail.
internal static class TemplateQueueLayout
{
    internal const int Workers = 8, Job = 13, Scratch = Workers * Job;
    internal const int Tail = 0, Used = 1, Error = 2, ProtectedCalls = 3, Head = 10, SymbolicInstances = 11, DiagnosticMethod = 12;
}
