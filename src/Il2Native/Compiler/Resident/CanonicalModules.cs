using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Sort scope keys by exact module version, assembly identity and module name.
// Ranks are ordering keys, not method ids. Duplicate keys get the same rank
// so the frozen declaration table can detect identity collisions, never break
// them with a bundle slot or a worker number.
internal static class CanonicalModules
{
    internal const int Width = 2; // method RID base, canonical rank

    [InlineArray(1)]
    private struct State<T> { private T first; }

    [InlineArray(MetadataRows.VersionWords)]
    private struct Version<T> { private T first; }

    internal static void Define<T, TOps, TSource>(TOps op, TOps catalog, TSource image,
        int count, T slot, Span<T> output)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0);
        T at = op.Multiply(slot, op.Literal(ImageCatalog.Width));
        Version<T> version = default;
        for (int word = 0; word < MetadataRows.VersionWords; word++)
            version[word] = catalog.Load(op.Add(at, op.Literal((uint)(ImageCatalog.Version + word))));
        State<T> rank = default;
        rank[0] = zero;
        op.Fold(op.Literal((uint)count), rank, new Rank<T, TOps, TSource>(op, catalog, image, version, at, slot));
        output[0] = catalog.Load(op.Add(at, op.Literal(2)));
        output[1] = rank[0];
    }

    private readonly ref struct Rank<T, TOps, TSource>(TOps op, TOps catalog, TSource image,
        ReadOnlySpan<T> basis, T baseRow, T slot) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = image;
        private readonly ReadOnlySpan<T> key = basis;

        public void Apply(T index, scoped Span<T> rank)
        {
            T zero = op.Literal(0), one = op.Literal(1), greater = op.Literal(2);
            T at = op.Multiply(index, op.Literal(ImageCatalog.Width));
            T order = zero;
            for (int word = 0; word < MetadataRows.VersionWords; word++)
            {
                T other = catalog.Load(op.Add(at, op.Literal((uint)(ImageCatalog.Version + word))));
                T cmp = op.IfEqual(other, key[word], zero, op.IfLess(other, key[word], one, greater));
                order = op.IfEqual(order, zero, cmp, order);
            }
            State<T> tie = default;
            tie[0] = order;
            T different = op.IfEqual(index, slot, zero, one);
            op.Fold(op.IfEqual(order, zero, different, zero), tie,
                new Tie<T, TOps, TSource>(op, catalog, bytes, baseRow, at));
            rank[0] = op.Add(rank[0], op.IfEqual(tie[0], one, one, zero));
        }
    }

    private readonly ref struct Tie<T, TOps, TSource>(TOps op, TOps catalog, TSource image,
        T baseRow, T at) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = image;
        private T C(uint n) => op.Literal(n);

        public void Apply(T unused, scoped Span<T> state)
        {
            var left = new Reader<T, TOps, TSource>(op, catalog, bytes, at);
            var right = new Reader<T, TOps, TSource>(op, catalog, bytes, baseRow);
            // This catalog only binds unsigned, neutral assembly references.
            // Version and names are exact, including equal module GUIDs.
            var a = left.Name();
            var b = right.Name();
            Compare(a, b, state);
            for (uint field = 4; field <= 10; field += 2)
            {
                T x = left.Version(field), y = right.Version(field);
                T order = op.IfEqual(x, y, C(0), op.IfLess(x, y, C(1), C(2)));
                state[0] = op.IfEqual(state[0], C(0), order, state[0]);
            }
            Compare(left.ModuleName(), right.ModuleName(), state);
        }

        private void Compare((T Start, T Size) a, (T Start, T Size) b, scoped Span<T> state)
        {
            T min = op.IfLess(a.Size, b.Size, a.Size, b.Size);
            op.Fold(op.IfEqual(state[0], C(0), min, C(0)), state,
                new NameOrder<T, TOps, TSource>(op, bytes, a.Start, b.Start));
            T size = op.IfEqual(a.Size, b.Size, C(0), op.IfLess(a.Size, b.Size, C(1), C(2)));
            state[0] = op.IfEqual(state[0], C(0), size, state[0]);
        }
    }

    private readonly ref struct Reader<T, TOps, TSource>(TOps op, TOps catalog, TSource source, T row)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        private T C(uint n) => op.Literal(n);
        private T Field(uint n) => catalog.Load(op.Add(row, C(n)));
        private T Width() => Field(ImageCatalog.Info + 7);
        private T Identity() => Field(ImageCatalog.Info + 29);

        internal T Version(uint field)
        {
            var image = new ImageWindow<T, TOps, TSource>(op, bytes, Field(0), Field(1));
            var read = new ImageReader<T, TOps, ImageWindow<T, TOps, TSource>>(op, image);
            return op.IfEqual(Identity(), C(0), C(0), read.U16(Identity(), field));
        }

        internal (T Start, T Size) Name()
        {
            T offset = op.Add(op.Add(Identity(), C(16)), Field(ImageCatalog.Info + 6));
            return String(op.IfEqual(Identity(), C(0), C(0), offset));
        }

        internal (T Start, T Size) ModuleName() => String(Field(ImageCatalog.ModuleName));

        private (T Start, T Size) String(T at)
        {
            var image = new ImageWindow<T, TOps, TSource>(op, bytes, Field(0), Field(1));
            var read = new ImageReader<T, TOps, ImageWindow<T, TOps, TSource>>(op, image);
            T index = op.IfEqual(Width(), C(2), read.U16(at), read.U32(at));
            T heap = Field(ImageCatalog.Info + 12), count = Field(ImageCatalog.Info + 13);
            T available = op.IfEqual(at, C(0), C(0), op.IfLess(index, count, op.Subtract(count, index), C(0)));
            T start = op.Add(heap, index);
            T length = image.IndexOfZero(start, available);
            return (op.Add(Field(0), start), op.IfLess(length, available, length, C(0)));
        }
    }

    private readonly ref struct NameOrder<T, TOps, TSource>(TOps op, TSource source, T a, T b)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource bytes = source;
        public void Apply(T i, scoped Span<T> state)
        {
            T x = bytes.Read8(op.Add(a, i)), y = bytes.Read8(op.Add(b, i)), zero = op.Literal(0);
            T order = op.IfEqual(x, y, zero, op.IfLess(x, y, op.Literal(1), op.Literal(2)));
            state[0] = op.IfEqual(state[0], zero, order, state[0]);
        }
    }
}
