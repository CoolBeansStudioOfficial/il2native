using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// CLI storage types remain distinct across frame and call boundaries. The
// evaluation stack widens small integers to i32 and ignores signedness.
internal readonly record struct IntegerList<T>(T Status, T Count, T Start, T End, T Result);

internal static class IntegerSignatures
{
    internal const uint Malformed = 8, Unsupported = 9;
    internal const uint Void = 1, Boolean = 2, Char = 3, I1 = 4, U1 = 5, I2 = 6, U2 = 7,
        I4 = 8, U4 = 9, I8 = 10, U8 = 11, R4 = 12, R8 = 13, NativeInt = 0x18, NativeUInt = 0x19, IntArray = 0x1d;

    internal const uint GenericParameter0 = 0xfe, GenericStackType = 5; // symbolic until instance projection

    internal static T Stack<T, TOps>(TOps op, T type) where TOps : IWordOps<T> =>
        op.IfEqual(type, op.Literal(GenericParameter0), op.Literal(GenericStackType),
            op.IfEqual(IsFloat(op, type), op.Literal(1),
                op.IfEqual(type, op.Literal(R4), op.Literal(IntegerGraph.SingleStack), op.Literal(IntegerGraph.FloatStack)),
                ConcreteStack(op, type)));

    internal static T IsFloat<T, TOps>(TOps op, T type) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(type, op.Literal(R4)), op.Literal(2), op.Literal(1), op.Literal(0));

    private static T ConcreteStack<T, TOps>(TOps op, T type) where TOps : IWordOps<T> =>
        op.IfLess(type, op.Literal(Boolean), op.Literal(0),
            op.IfLess(type, op.Literal(I8), op.Literal(1),
                op.IfEqual(type, op.Literal(IntArray), op.Literal(3),
                    op.IfLess(op.Subtract(type, op.Literal(NativeInt)), op.Literal(2), op.Literal(4), op.Literal(2)))));

    private static T IsNative<T, TOps>(TOps op, T type) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(type, op.Literal(NativeInt)), op.Literal(2), op.Literal(1), op.Literal(0));

    internal static T Blob<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> info, T at)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T sig = op.Add(op.Add(at, op.Literal(8)), info[7]);
        return op.IfEqual(info[6], op.Literal(2), read.U16(sig), read.U32(sig));
    }

    [InlineArray(2)]
    private struct Check<T> { private T first; }

    private readonly ref struct Element<T, TOps, TSource>(TOps op, TSource source, T templateArgument, bool allowFloat = false)
        : IRowStep<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T i, scoped Span<T> state)
        {
            T type = image.Read8(state[1]), one = op.Literal(1), zero = op.Literal(0);
            T next = image.Read8(op.Add(state[1], one));
            T array = op.IfEqual(type, op.Literal(IntArray), one, zero);
            T variable = op.IfEqual(type, op.Literal(0x1e), one, zero);
            T symbolic = op.IfEqual(templateArgument, zero, zero, op.IfEqual(next, zero, variable, zero));
            T valid = op.IfLess(op.Subtract(type, op.Literal(Boolean)), op.Literal(U8 - Boolean + 1),
                one, op.Or(symbolic, op.Or(IsNative(op, type), op.IfEqual(next, op.Literal(I4), array, zero))));
            if (allowFloat) valid = op.Or(valid, IsFloat(op, type));
            state[0] = op.IfEqual(valid, one, state[0], op.Literal(Unsupported));
            state[1] = op.Add(state[1], op.Add(one, op.Or(array, variable)));
        }
    }

    internal static T Slot<T, TOps, TSource>(TOps op, TSource image, T start, T end, T count, T ordinal, T templateArgument)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        // Keep the fixed-width scalar signature lookup constant-time.
        T fixedWidth = op.IfEqual(op.Add(start, count), end, op.Literal(1), op.Literal(0));
        Check<T> cursor = default;
        cursor[0] = op.Literal(0);
        cursor[1] = op.IfEqual(fixedWidth, op.Literal(1), op.Add(start, ordinal), start);
        op.Fold(op.IfEqual(fixedWidth, op.Literal(1), op.Literal(0), ordinal), cursor,
            new Element<T, TOps, TSource>(op, image, templateArgument));
        T type = image.Read8(cursor[1]);
        return op.IfEqual(type, op.Literal(0x1e), templateArgument, type);
    }

    internal static T CheckMethod<T, TOps>(TOps op, T attrs, T impl, T status) where TOps : IWordOps<T>
    {
        T unsupported = op.Literal(Unsupported);
        status = op.IfEqual(op.And(attrs, op.Literal(0x2450)), op.Literal(0x10), status, unsupported);
        return op.IfEqual(op.And(impl, op.Literal(0x1037)), op.Literal(0), status, unsupported);
    }

    internal static IntegerList<T> Locals<T, TOps, TSource>(TOps op, TSource image,
        ReadOnlySpan<T> metadata, ReadOnlySpan<T> signature, T token, T init, T templateArgument)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), one = op.Literal(1);
        T rid = op.And(token, op.Literal(0xffffff));
        T width = signature[6];
        T at = op.Add(signature[4], op.Multiply(op.Subtract(rid, one), width));
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T index = op.IfEqual(width, op.Literal(2), read.U16(at), read.U32(at));
        T enabled = op.IfEqual(op.And(token, op.Literal(0xff000000)), op.Literal(0x11000000), one, zero);
        enabled = op.IfLess(signature[5], rid, zero, enabled);
        enabled = op.IfEqual(rid, zero, zero, enabled);
        var list = List(op, image, metadata, op.IfEqual(enabled, one, index, zero), locals: true, templateArgument);
        T status = op.IfEqual(init, one, list.Status, op.Literal(Unsupported));
        status = op.IfEqual(enabled, one, status, op.Literal(Malformed));
        status = op.IfEqual(token, zero, zero, status);
        return new(status, op.IfEqual(status, zero, list.Count, zero), list.Start, list.End, zero);
    }

    internal static IntegerList<T> List<T, TOps, TSource>(TOps op, TSource image,
        ReadOnlySpan<T> metadata, T index, bool locals, bool managedCall = false)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct =>
        List(op, image, metadata, index, locals, op.Literal(0), managedCall);

    private static IntegerList<T> List<T, TOps, TSource>(TOps op, TSource image,
        ReadOnlySpan<T> metadata, T index, bool locals, T templateArgument, bool managedCall = false)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1);
        T heap = metadata[4], size = metadata[5], start = op.Add(heap, index);
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T first = read.Byte(start);
        T length = Compressed(op, first, read.Byte(start, 1), read.Byte(start, 2),
            read.Byte(start, 3), op.Subtract(size, index));
        T prefix = op.IfLess(first, C(128), one, op.IfLess(first, C(192), C(2), C(4)));
        T payload = op.Add(start, prefix);
        T countAt = read.At(payload, 1);
        T lead = read.Byte(countAt);
        T count = Compressed(op, lead, read.Byte(countAt, 1), read.Byte(countAt, 2),
            read.Byte(countAt, 3), C(uint.MaxValue));
        T countWidth = op.IfLess(lead, C(128), one, op.IfLess(lead, C(192), C(2), C(4)));
        T fixedBytes = op.Add(C(locals ? 1u : 2u), countWidth);
        T invalid = C(Malformed), unsupported = C(Unsupported);
        T status = op.IfEqual(read.Byte(payload), C(locals ? 7u : 0u), zero, unsupported);
        status = op.IfLess(length, op.Add(fixedBytes, count), unsupported, status);
        status = op.IfLess(C(65535), count, unsupported, status);
        T result = locals ? zero : image.Read8(op.Add(countAt, countWidth));
        if (!locals)
        {
            T array = op.IfEqual(result, C(IntArray), one, zero);
            T element = image.Read8(op.Add(payload, fixedBytes));
            T vector = op.IfEqual(element, C(I4), array, zero);
            status = op.IfLess(op.Subtract(result, one), C(U8), status,
                op.IfEqual(op.Or(op.Or(vector, IsNative(op, result)), managedCall ? IsFloat(op, result) : zero),
                    one, status, unsupported));
            fixedBytes = op.Add(fixedBytes, array);
        }
        status = op.IfEqual(lead, zero, status, op.IfEqual(count, zero, unsupported, status));
        status = op.IfEqual(length, zero, invalid, status);
        status = op.IfLess(index, size, status, invalid);
        status = op.IfEqual(index, zero, invalid, status);
        status = op.IfFits(heap, size, one, image.Length, status, invalid);
        Check<T> check = default;
        check[0] = status;
        check[1] = op.Add(payload, fixedBytes);
        op.Fold(op.IfEqual(status, zero, count, zero), check, new Element<T, TOps, TSource>(op, image, templateArgument, locals || managedCall));
        T end = op.Add(payload, length);
        status = op.IfEqual(check[0], zero, op.IfEqual(check[1], end, zero, unsupported), check[0]);
        return new(status, op.IfEqual(status, zero, count, zero), op.Add(payload, fixedBytes), end, result);
    }

    // ECMA-335 compressed unsigned integer. The caller distinguishes zero from an invalid prefix.
    internal static T Compressed<T, TOps>(TOps op, T a, T b, T c, T d, T available)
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
