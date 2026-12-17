namespace Il2Native.Compiler.Resident;

/// <summary>Import a parameterless i32 entry and summarize its SSA graph.</summary>
internal static class EntrySsa
{
    internal static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> signature, ReadOnlySpan<T> raw, Span<T> body, Span<T> row)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (metadata.Length != 8 || signature.Length != 4 || raw.Length != 8 || body.Length != 8 || row.Length != 8)
            throw new ArgumentException("Invalid SSA row width");

        var graph = IntegerGraph.Import(op, image, raw);
        raw[..6].CopyTo(body);
        body[6] = graph.ConstantShape;
        body[7] = graph.Value;

        T zero = op.Literal(0), one = op.Literal(1), two = op.Literal(2), three = op.Literal(3);
        T badBlob = op.Literal(8), unsupported = op.Literal(9);
        T heap = metadata[4], size = metadata[5], index = signature[0];
        T start = op.Add(heap, index);
        // Read at most four bytes. Speculative reads are lane-bounded and cannot
        // validate a prefix or payload extending past the declared heap.
        T first = image.Read8(start);
        T b = image.Read8(op.Add(start, one));
        T c = image.Read8(op.Add(start, two));
        T d = image.Read8(op.Add(start, three));

        // A canonical three-byte signature necessarily has a one-byte prefix.
        // Static, nonvirtual IL, no implicit monitor, locals or unmanaged entry.
        T Require(T value, T expected, T status) => op.IfEqual(value, expected, status, unsupported);
        T status = Require(first, three, zero);
        status = Require(op.Or(b, c), zero, status);
        status = Require(d, op.Literal(8), status);
        status = Require(op.And(signature[1], op.Literal(0x2450)), op.Literal(0x10), status);
        status = Require(op.And(signature[2], op.Literal(0x1037)), zero, status);
        status = Require(body[5], zero, status);
        status = op.IfEqual(body[3], zero, unsupported, status);
        status = Require(raw[6], zero, status);

        T available = op.Subtract(size, index);
        T length = BlobLength(op, first, b, c, d, available);
        status = op.IfEqual(length, zero, badBlob, status);
        status = op.IfLess(index, size, status, badBlob);
        status = op.IfEqual(index, zero, badBlob, status);
        T imageSize = image.Length;
        status = op.IfLess(op.Subtract(imageSize, heap), size, badBlob, status);
        status = op.IfLess(imageSize, heap, badBlob, status);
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

    // ECMA-335 compressed unsigned length. Zero denotes an invalid or empty blob.
    private static T BlobLength<T, TOps>(TOps op, T a, T b, T c, T d, T available)
        where TOps : IWordOps<T>
    {
        T zero = op.Literal(0), minTwo = op.Literal(0x80), minFour = op.Literal(0x4000);
        T pair = op.Or(op.ShiftLeft(op.And(a, op.Literal(0x3f)), 8), b);
        T quad = op.Or(op.Or(op.ShiftLeft(op.And(a, op.Literal(0x1f)), 24), op.ShiftLeft(b, 16)),
            op.Or(op.ShiftLeft(c, 8), d));
        T Fits(T length, uint prefix) =>
            op.IfLess(available, op.Add(length, op.Literal(prefix)), zero, length);
        T shortForm = Fits(a, 1);
        T mediumForm = op.IfLess(pair, minTwo, zero, Fits(pair, 2));
        T longForm = op.IfLess(quad, minFour, zero, Fits(quad, 4));
        return op.IfLess(a, minTwo, shortForm,
            op.IfLess(a, op.Literal(0xc0), mediumForm, op.IfLess(a, op.Literal(0xe0), longForm, zero)));
    }
}
