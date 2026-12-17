namespace Il2Native.Compiler.Resident;

/// <summary>Creates the minimal SSA row for the supported constant-return entry.</summary>
internal static class EntrySsa
{
    internal static RowShader Shader()
    {
        var words = new WgslWords();
        var result = new string[8];
        Define<string, WgslWords, WgslWords>(words, words, words.Input(8), words.Input(4), words.Input(8), result);
        return words.Finish(result);
    }

    internal static void Decode(ReadOnlySpan<byte> image, ReadOnlySpan<uint> metadata,
        ReadOnlySpan<uint> signature, ReadOnlySpan<uint> body, Span<uint> row) =>
        Define<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(image), metadata, signature, body, row);

    private static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> signature, ReadOnlySpan<T> body, Span<T> row)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (metadata.Length != 8 || signature.Length != 4 || body.Length != 8 || row.Length != 8)
            throw new ArgumentException("Invalid SSA row width");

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
        status = op.IfEqual(body[6], zero, zero, status);

        T available = op.Subtract(size, index);
        T length = BlobLength(op, first, b, c, d, available);
        status = op.IfEqual(length, zero, badBlob, status);
        status = op.IfLess(index, size, status, badBlob);
        status = op.IfEqual(index, zero, badBlob, status);
        T imageSize = image.Length;
        status = op.IfLess(op.Subtract(imageSize, heap), size, badBlob, status);
        status = op.IfLess(imageSize, heap, badBlob, status);
        status = op.IfEqual(signature[3], zero, zero, status);
        status = op.IfEqual(body[0], zero, status, body[0]);

        T candidate = op.IfEqual(signature[3], zero, zero, body[6]);
        T active = op.IfEqual(status, zero, candidate, zero);
        T Emit(T value) => op.IfEqual(active, zero, zero, value);
        row[0] = status;
        row[1] = Emit(one); // constant opcode
        row[2] = row[1];    // i32
        row[3] = Emit(body[7]);
        row[4] = zero;      // origin
        row[5] = Emit(two); // return opcode
        row[6] = zero;      // operand
        row[7] = Emit(op.Subtract(body[3], one));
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
