namespace Il2Native.Compiler.Resident;

internal readonly record struct WasmLayout(bool Wide, long InitialPages, long? MaximumPages,
    long StackBase, int StackBytes, bool RequireMemory64, bool RequireBulkMemory, bool RequireExceptions)
{
    internal uint AddressBits => Wide ? 64u : 32u;
}
