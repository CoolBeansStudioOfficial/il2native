using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// A method's aligned extra sections belong to its PE section, not to the
// following body or image. Check their envelopes before using clause facts.
internal static class MethodSections
{
    [InlineArray(3)]
    private struct Scan<T> { private T first; }

    internal static T Validate<T, TOps, TSource>(TOps op, TSource image, T start, T length,
        T bodyBytes, T codeSize, T needed)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), one = op.Literal(1), four = op.Literal(4);
        T limit = op.ShiftRight(length, 2);
        T padding = op.And(op.Subtract(zero, bodyBytes), op.Literal(3));
        Scan<T> scan = default;
        scan[0] = op.Add(bodyBytes, padding);
        scan[1] = op.IfFits(bodyBytes, op.Add(padding, four), one, length, one, zero);
        scan[2] = op.IfEqual(scan[1], one, limit, zero);
        op.Fold(op.IfEqual(needed, one, limit, zero), scan, new Section<T, TOps, TSource>(op, image, start, length, codeSize), 2);
        T complete = op.IfEqual(scan[2], zero, scan[1], zero);
        return op.IfEqual(needed, one, complete, one);
    }

    private readonly ref struct Section<T, TOps, TSource>(TOps op, TSource source, T start, T limit, T codeSize)
        : IRowStep<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private T C(uint n) => op.Literal(n);
        public void Apply(T i, scoped Span<T> state)
        {
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T zero = C(0), one = C(1), four = C(4);
            T offset = state[0], at = op.Add(start, offset), kind = read.Byte(at);
            T fat = op.IfEqual(op.And(kind, C(0x40)), zero, zero, one);
            T size = op.IfEqual(fat, one, op.ShiftRight(read.U32(at), 8), read.Byte(at, 1));
            T valid = op.IfFits(offset, four, one, limit, state[1], zero);
            valid = op.IfFits(offset, size, one, limit, valid, zero);
            valid = op.IfLess(size, four, zero, valid);
            T eh = op.IfEqual(op.And(kind, C(0x3f)), one, one, zero);
            T first = op.Add(offset, four), end = op.Add(offset, size);
            T stride = op.IfEqual(fat, one, C(24), C(12));
            T bound = op.IfEqual(op.And(valid, eh), one, op.ShiftRight(size, 2), zero);
            Scan<T> clauses = default;
            clauses[0] = first;
            clauses[1] = valid;
            clauses[2] = op.IfLess(first, end, bound, zero);
            op.Fold(bound, clauses, new Clause<T, TOps, TSource>(op, image, start, end, stride, fat, codeSize), 2);
            valid = op.IfEqual(eh, one, op.IfEqual(clauses[0], end, clauses[1], zero), valid);

            T padding = op.And(op.Subtract(zero, end), C(3));
            state[0] = op.Add(end, padding);
            T more = op.IfEqual(op.And(kind, C(0x80)), zero, zero, one);
            T next = op.IfFits(end, op.Add(padding, four), one, limit, valid, zero);
            state[1] = op.IfEqual(more, one, next, valid);
            state[2] = op.IfEqual(op.And(more, state[1]), one, state[2], zero);
        }
    }

    internal static (T Flags, T TryStart, T TrySize, T Handler, T HandlerSize, T TokenOrFilter) ReadClause<T, TOps, TSource>(
        TOps op, TSource image, T at, T fat)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T one = op.Literal(1);
        T Format(T small, T wide) => op.IfEqual(fat, one, wide, small);
        return (Format(read.U16(at), read.U32(at)),
            Format(read.U16(at, 2), read.U32(at, 4)), Format(read.Byte(at, 4), read.U32(at, 8)),
            Format(read.U16(at, 5), read.U32(at, 12)), Format(read.Byte(at, 7), read.U32(at, 16)),
            Format(read.U32(at, 8), read.U32(at, 20)));
    }

    private readonly ref struct Clause<T, TOps, TSource>(TOps op, TSource source, T start,
        T limit, T stride, T fat, T codeSize)
        : IRowStep<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T i, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), offset = state[0], at = op.Add(start, offset);
            var (flags, tryStart, trySize, handler, handlerSize, tokenOrFilter) = ReadClause(op, image, at, fat);
            T valid = op.IfFits(offset, stride, one, limit, state[1], zero);
            valid = op.IfFits(tryStart, trySize, one, codeSize, valid, zero);
            valid = op.IfFits(handler, handlerSize, one, codeSize, valid, zero);
            valid = op.IfEqual(trySize, zero, zero, op.IfEqual(handlerSize, zero, zero, valid));
            // A clause's own try, filter and handler are disjoint. Nesting
            // between distinct clauses is a separate control-flow question.
            T tryEnd = op.Add(tryStart, trySize), handlerEnd = op.Add(handler, handlerSize);
            var words = op;
            T AtMost(T left, T right) => words.IfLess(right, left, zero, one);
            T separate = op.Or(AtMost(tryEnd, handler), AtMost(handlerEnd, tryStart));
            valid = op.And(valid, separate);
            T filter = op.IfEqual(op.And(flags, op.Literal(7)), one, one, zero);
            T ordered = op.IfLess(tokenOrFilter, handler, one, zero);
            T separateFilter = op.Or(AtMost(tryEnd, tokenOrFilter), AtMost(handler, tryStart));
            valid = op.IfEqual(filter, one, op.And(valid, op.And(ordered, separateFilter)), valid);
            state[0] = op.Add(offset, stride);
            state[1] = valid;
            state[2] = op.IfLess(state[0], limit, op.IfEqual(valid, one, state[2], zero), zero);
        }
    }
}
