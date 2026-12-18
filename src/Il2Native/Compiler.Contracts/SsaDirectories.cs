namespace Il2Native.Compiler.Resident;

internal static class MethodDirectory
{
    internal const int Cause = 4, Fields = 5;
    // Set by scan, after its last worker retires. Consumers read the
    // published flag, not the work queue.
    internal static int EffectFlagIndex(int capacity) => checked(capacity * SsaRows.Stride);
    internal static int DiagnosticMethodIndex(int capacity) => checked(EffectFlagIndex(capacity) + 1);
}

internal static class ModuleRanks
{
    internal const int Width = 2; // physical RID base and semantic rank
}
