using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Reads are total, including in unselected branches. Consumers must validate
// the complete range before publishing values, since a zero can also be data.
internal readonly ref struct ImageReader<T, TOps, TSource>(TOps op, TSource source)
    where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
{
    private readonly TSource image = source;
    internal T At(T start, uint delta) => op.Add(start, op.Literal(delta));
    internal T Byte(T start, uint delta = 0) => image.Read8(delta == 0 ? start : At(start, delta));
    internal T U16(T start, uint delta = 0) =>
        op.Or(Byte(start, delta), op.ShiftLeft(Byte(start, delta + 1), 8));
    internal T U32(T start, uint delta = 0) => image.Gather32(start, op.Literal(delta), op.Literal(1));
    internal T Fits(T start, T size, T limit) =>
        op.IfFits(start, size, op.Literal(1), limit, op.Literal(1), op.Literal(0));
}

// Resolve a section once, independent of the requested extent. This lets a
// variable-size body check its header and payload without repeating the scan.
internal static class PeSections
{
    [InlineArray(3)]
    private struct State<T> { private T first; }
    private const int Hits = 0, Offset = 1, Available = 2;

    internal static (T File, T Remaining) Locate<T, TOps, TSource>(
        TOps op, TSource source, T table, T count, T rva)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), one = op.Literal(1);
        T length = source.Length;
        T rows = op.IfFits(table, count, op.Literal(40), length, count, zero);
        rows = op.IfEqual(rva, zero, zero, rows);
        State<T> state = default;
        state[Hits] = state[Offset] = state[Available] = zero;
        op.Fold(rows, state, new Section<T, TOps, TSource>(op, source, table, rva, length));
        // RVA zero was excluded. The unsigned distance to 2^32 is representable.
        T distance = op.Subtract(zero, rva);
        T extent = op.IfLess(distance, state[Available], distance, state[Available]);
        return (state[Offset], op.IfEqual(state[Hits], one, extent, zero));
    }

    private readonly ref struct Section<T, TOps, TSource>(TOps op, TSource source, T table, T rva, T length)
        : IRowStep<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T index, scoped Span<T> state)
        {
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T zero = op.Literal(0), one = op.Literal(1);
            T at = op.Add(table, op.Multiply(index, op.Literal(40)));
            T virtualSize = read.U32(at, 8), address = read.U32(at, 12);
            T rawSize = read.U32(at, 16), raw = read.U32(at, 20);
            T extent = op.IfLess(virtualSize, rawSize, rawSize, virtualSize);
            T delta = op.Subtract(rva, address);
            T hit = op.IfLess(rva, address, zero, op.IfLess(delta, extent, one, zero));

            // Count all matches, including virtual tails. An ambiguous RVA
            // cannot be rescued by choosing whichever mapping happens to fit.
            T offset = op.Add(raw, delta);
            T inFile = op.Subtract(length, offset), inSection = op.Subtract(rawSize, delta);
            T available = op.IfLess(inFile, inSection, inFile, inSection);
            available = op.IfFits(raw, delta, one, length, available, zero);
            available = op.IfLess(delta, rawSize, available, zero);
            state[Hits] = op.Add(state[Hits], hit);
            state[Offset] = op.IfEqual(hit, one, offset, state[Offset]);
            state[Available] = op.IfEqual(hit, one, available, state[Available]);
        }
    }
}
