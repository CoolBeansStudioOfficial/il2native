namespace Il2Native.Compiler.Resident;

// Select an initializer MethodDef for the ordinary body decoder. The token
// serves as a nonzero method identity. Only the RVA is needed to decode IL.
internal static class DependencyMethod
{
    internal static RowShader Shader(int slot)
    {
        var words = new WgslWords();
        var result = new string[8];
        Define<string, WgslWords, WgslWords>(words, words, words.Input(8), words.Input(4)[slot], result);
        return words.Finish(result);
    }

    internal static void Decode(ReadOnlySpan<byte> image, ReadOnlySpan<uint> header,
        ReadOnlySpan<uint> metadata, uint token, Span<uint> row)
    {
        Span<uint> method = stackalloc uint[8];
        Define<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(image), metadata, token, method);
        EntryBody.Decode(image, header, method, row);
    }

    private static void Define<T, TOps, TSource>(TOps op, TSource source,
        ReadOnlySpan<T> metadata, T token, Span<T> result)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), invalid = op.Literal(7);
        T rid = op.And(token, op.Literal(0xffffff));
        T rva = source.Gather32(metadata[1], op.Subtract(rid, op.Literal(1)), metadata[3]);
        T status = op.IfEqual(rva, zero, invalid, zero);
        status = op.IfLess(metadata[3], op.Literal(4), invalid, status);
        status = op.IfLess(metadata[2], rid, invalid, status);
        status = op.IfEqual(rid, zero, invalid, status);
        status = op.IfEqual(op.And(token, op.Literal(0xff000000)), op.Literal(0x06000000), status, invalid);
        status = op.IfEqual(metadata[0], zero, status, metadata[0]);
        result[0] = op.IfEqual(token, zero, zero, status);
        for (int i = 1; i < 6; i++) result[i] = zero;
        result[6] = token;
        result[7] = op.IfEqual(token, zero, zero, rva);
    }
}
