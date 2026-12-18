namespace Il2Native.Compiler.Resident;

/// <summary>Import a parameterless i32 entry and summarize its SSA graph.</summary>
internal static class EntrySsa
{
    internal static void Define<T, TOps, TBytes>(TOps op, int capacity, T entryStatus, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> signature, ReadOnlySpan<T> headers, ReadOnlySpan<T> generics, ReadOnlySpan<T> raw, Span<T> body, Span<T> row, bool includeExports, TOps exports,
        TBytes bytes, bool linked, TOps catalog)
        where TBytes : IByteSlice<T>, allows ref struct
        where TOps : IQueueWords<T>
    {
        if (metadata.Length != 8 || signature.Length != 30 || raw.Length != 8 || body.Length != 8 || row.Length != 8)
            throw new ArgumentException("Invalid SSA row width");

        var graph = MethodQueue.Import(op, capacity, bytes, metadata, signature, headers, generics, raw, includeExports, exports, linked, catalog);
        EntryGraphPublication.Define(op, capacity, graph, signature[3], entryStatus,
            raw, body, row, includeExports, exports);
    }
}
