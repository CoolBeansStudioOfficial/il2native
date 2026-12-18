namespace Il2Native.Compiler.Resident;

// Publish checked ranges from the immutable input arena, not metadata tables.
// Hosts only decode the selected UTF-8 names; they never locate a member.
internal static class DiagnosticNames
{
    internal const int NameWidth = 6; // assembly index, token, assembly range, method range
    internal const int Width = 11; // followed by the optional declaration miss

    internal static void Define<T, TOps, TSource>(TOps op, TSource image, T imageStart, T token,
        ReadOnlySpan<T> methods, ReadOnlySpan<T> info, Span<T> output)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T C(uint value) => op.Literal(value);
        T zero = C(0), one = C(1);
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T rid = op.Subtract(op.And(token, C(0xffffff)), one);
        T active = op.IfEqual(token, zero, zero, one);
        T validMethod = op.IfLess(rid, methods[2], active, zero);
        T method = op.Add(op.Add(methods[1], op.Multiply(rid, methods[3])), C(8));
        T assembly = op.Add(op.Add(info[29], C(16)), info[6]);
        T validAssembly = op.IfEqual(info[29], zero, zero, active);
        T width = info[7];
        T WidthIndex(T small, T large) => op.IfEqual(width, C(2), small, large);
        Name<T, TOps, TSource>(op, image, imageStart, info[12], info[13],
            WidthIndex(read.U16(assembly), read.U32(assembly)), validAssembly, output[..2]);
        Name<T, TOps, TSource>(op, image, imageStart, info[12], info[13],
            WidthIndex(read.U16(method), read.U32(method)), validMethod, output[2..]);
    }

    private static void Name<T, TOps, TSource>(TOps op, TSource image, T imageStart, T heap, T bytes,
        T index, T active, Span<T> output)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0);
        T start = op.Add(heap, index);
        T remaining = op.IfEqual(index, zero, zero,
            op.IfLess(index, bytes, op.Subtract(bytes, index), zero));
        remaining = op.IfEqual(active, zero, zero, remaining);
        T length = image.IndexOfZero(start, remaining);
        length = op.IfLess(length, remaining, length, zero);
        output[0] = op.IfEqual(length, zero, zero, op.Add(imageStart, start));
        output[1] = length;
    }
}
