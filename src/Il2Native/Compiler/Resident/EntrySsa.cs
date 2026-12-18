namespace Il2Native.Compiler.Resident;

/// <summary>Import a parameterless i32 entry and summarize its SSA graph.</summary>
internal static class EntrySsa
{
    internal static void Define<T, TOps, TSource, TBytes>(TOps op, int capacity, TSource image, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> signature, ReadOnlySpan<T> headers, ReadOnlySpan<T> generics, ReadOnlySpan<T> raw, Span<T> body, Span<T> row, bool includeExports, TOps exports,
        TBytes bytes, bool linked, TOps catalog)
        where TBytes : IByteSlice<T>, allows ref struct
        where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (metadata.Length != 8 || signature.Length != 30 || raw.Length != 8 || body.Length != 8 || row.Length != 8)
            throw new ArgumentException("Invalid SSA row width");

        var graph = MethodQueue.Import(op, capacity, bytes, metadata, signature, headers, generics, raw, includeExports, exports, linked, catalog);
        raw[..6].CopyTo(body);
        body[6] = graph.ConstantShape;
        body[7] = graph.Value;

        T zero = op.Literal(0), one = op.Literal(1), two = op.Literal(2), three = op.Literal(3);
        var method = IntegerSignatures.List(op, image, metadata, signature[0], locals: false);
        T unsupported = op.Literal(IntegerSignatures.Unsupported);
        T Require(T value, T expected, T status) => op.IfEqual(value, expected, status, unsupported);
        T status = Require(method.Result, op.Literal(IntegerSignatures.I4), Require(method.Count, zero, zero));
        status = IntegerSignatures.CheckMethod(op, signature[1], signature[2], status);
        status = op.IfEqual(method.Status, zero, status, method.Status);
        T selected = op.IfEqual(status, zero, one, op.IfEqual(signature[3], zero, one, zero));
        T token = op.IfEqual(body[0], zero, op.IfEqual(selected, one, graph.DiagnosticToken, zero), zero);
        op.Store(op.Literal((uint)MethodQueue.DiagnosticMethodIndex(capacity)), token, one);
        status = op.IfEqual(status, zero, graph.Status, status);
        status = op.IfEqual(signature[3], zero, graph.Status, status);
        status = op.IfEqual(body[0], zero, status, body[0]);

        T library = includeExports ? op.IfEqual(signature[3], zero, exports.Load(one), zero) : zero;
        T active = op.IfEqual(status, zero, op.Or(signature[3], library), zero);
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
