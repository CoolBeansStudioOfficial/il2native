namespace Il2Native.Compiler.Resident;

// This join publishes the scan result and prior entry facts. There is
// no assembly access in the graph publication rule.
internal static class EntryGraphPublication
{
    internal static void Define<T, TOps>(TOps op, int capacity, ScannedEntry<T> graph, T entryToken, T entryStatus,
        ReadOnlySpan<T> raw, Span<T> body, Span<T> row, bool includeExports, TOps exports)
        where TOps : IIndexedWords<T>
    {
        raw[..6].CopyTo(body);
        body[6] = graph.ConstantShape;
        body[7] = graph.Value;

        T zero = op.Literal(0), one = op.Literal(1), two = op.Literal(2), three = op.Literal(3);
        T status = entryStatus;
        T selected = op.IfEqual(status, zero, one, op.IfEqual(entryToken, zero, one, zero));
        T token = op.IfEqual(body[0], zero, op.IfEqual(selected, one, graph.DiagnosticToken, zero), zero);
        op.Store(op.Literal((uint)MethodDirectory.DiagnosticMethodIndex(capacity)), token, one);
        status = op.IfEqual(status, zero, graph.Status, status);
        status = op.IfEqual(entryToken, zero, graph.Status, status);
        status = op.IfEqual(body[0], zero, status, body[0]);

        T library = includeExports ? op.IfEqual(entryToken, zero, exports.Load(one), zero) : zero;
        T active = op.IfEqual(status, zero, op.Or(entryToken, library), zero);
        // The directory is usable only when the root signature also passed.
        T end = op.Literal((uint)(op.Capacity - 1));
        op.Store(end, zero, op.IfEqual(active, zero, one, zero));
        T Emit(T value) => op.IfEqual(active, zero, zero, value);
        T Summary(T constant, T general) => Emit(op.IfEqual(graph.ConstantShape, one, constant, general));
        row[0] = status;
        row[1] = op.IfEqual(library, zero, Summary(one, three), Emit(op.Literal(EntryClosure.Library)));
        row[2] = Emit(one); // i32
        row[3] = Summary(graph.Value, graph.Instructions);
        row[4] = zero; // entry offset
        row[5] = Summary(two, graph.Reached);
        row[6] = Summary(zero, graph.Edges);
        row[7] = Emit(graph.LastOffset);
    }
}
