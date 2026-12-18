namespace Il2Native.Compiler.Resident;

// Resolve only the System.Int32 TypeRef in the supported System.Runtime
// contract. A same-named user type must never select the primitive layout.
internal readonly ref struct ArrayElement<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> layout,
    ReadOnlySpan<T> metadata) where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
{
    private readonly TSource image = source;
    private readonly ReadOnlySpan<T> info = layout, methods = metadata;
    private T C(uint n) => op.Literal(n);

    internal T Index(T at, T width)
    {
        var read = new ImageReader<T, TOps, TSource>(op, image);
        return op.IfEqual(width, C(2), read.U16(at), read.U32(at));
    }

    private T Match(T start, T length, T index, ReadOnlySpan<byte> expected)
    {
        T valid = op.IfFits(index, C((uint)expected.Length), C(1), length, C(1), C(0));
        T at = op.Add(start, index);
        for (int i = 0; i < expected.Length; i++)
            valid = op.IfEqual(image.Read8(op.Add(at, C((uint)i))), C(expected[i]), valid, C(0));
        return valid;
    }

    internal T Name(T at, ReadOnlySpan<byte> text) => Match(info[12], info[13], Index(at, info[7]), text);

    internal T Int32(T token) => RuntimeType(token, "Int32\0"u8, "System\0"u8, "System.Runtime\0"u8);

    internal T RuntimeType(T token, ReadOnlySpan<byte> type, ReadOnlySpan<byte> ns, ReadOnlySpan<byte> assemblyName)
    {
        T zero = C(0), one = C(1), rid = op.Subtract(token, C(0x01000001));
        T strings = info[7], width = info[18];
        T row = op.Add(info[16], op.Multiply(rid, op.Add(width, op.Add(strings, strings))));
        T scope = Index(row, width), name = op.Add(row, width);
        T valid = op.IfLess(rid, info[17], one, zero);
        valid = op.IfEqual(op.And(scope, C(3)), C(2), valid, zero);
        T assembly = op.Subtract(op.ShiftRight(scope, 2), one);
        valid = op.IfLess(assembly, info[20], valid, zero);
        valid = op.And(valid, Name(name, type));
        valid = op.And(valid, Name(op.Add(name, strings), ns));
        T key = op.Add(op.Add(info[19], op.Multiply(assembly, info[21])), C(12));
        valid = op.And(valid, Name(op.Add(key, info[6]), assemblyName));
        ReadOnlySpan<byte> runtimeKey = [8, 0xb0, 0x3f, 0x5f, 0x7f, 0x11, 0xd5, 0x0a, 0x3a];
        return op.And(valid, Match(methods[4], methods[5], Index(key, info[6]), runtimeKey));
    }
}
