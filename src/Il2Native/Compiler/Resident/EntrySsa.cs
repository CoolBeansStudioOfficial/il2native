namespace Il2Native.Compiler.Resident;

/// <summary>Import a parameterless i32 entry and summarize its SSA graph.</summary>
internal static class EntrySsa
{
    internal static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> signature, ReadOnlySpan<T> raw, Span<T> body, Span<T> row)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (metadata.Length != 8 || signature.Length != 8 || raw.Length != 8 || body.Length != 8 || row.Length != 8)
            throw new ArgumentException("Invalid SSA row width");

        var locals = IntegerSignatures.Locals(op, image, metadata, signature, raw[5], raw[7]);
        var graph = IntegerGraph.Import(op, image, raw, signature[3], op.Literal(0), locals.Count);
        raw[..6].CopyTo(body);
        body[6] = graph.ConstantShape;
        body[7] = graph.Value;

        T zero = op.Literal(0), one = op.Literal(1), two = op.Literal(2), three = op.Literal(3);
        var method = IntegerSignatures.List(op, image, metadata, signature[0], locals: false);
        T unsupported = op.Literal(IntegerSignatures.Unsupported);
        T Require(T value, T expected, T status) => op.IfEqual(value, expected, status, unsupported);
        T status = Require(method.Count, zero, locals.Status);
        status = Require(op.And(signature[1], op.Literal(0x2450)), op.Literal(0x10), status);
        status = Require(op.And(signature[2], op.Literal(0x1037)), zero, status);
        status = op.IfEqual(body[3], zero, unsupported, status);
        status = Require(raw[6], zero, status);
        status = op.IfEqual(method.Status, zero, status, method.Status);
        status = op.IfEqual(status, zero, graph.Status, status);
        status = op.IfEqual(signature[3], zero, zero, status);
        status = op.IfEqual(body[0], zero, status, body[0]);

        T active = op.IfEqual(status, zero, signature[3], zero);
        T Emit(T value) => op.IfEqual(active, zero, zero, value);
        T Summary(T constant, T general) => Emit(op.IfEqual(graph.ConstantShape, one, constant, general));
        row[0] = status;
        row[1] = Summary(one, three);
        row[2] = Emit(one); // i32
        row[3] = Summary(graph.Value, graph.Instructions);
        row[4] = zero; // entry offset
        row[5] = Summary(two, graph.Reached);
        row[6] = Summary(zero, graph.Edges);
        row[7] = Emit(graph.LastOffset);
    }
}
