using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// A packed program ends in (offset, size, method base) triples. The host
// assigns disjoint RID ranges from byte lengths only. All metadata reads
// stay relative to their PE, even for speculative loads in inactive lanes.
internal readonly ref struct ImageWindow<T, TOps, TSource>(TOps op, TSource source, T start, T size, bool window = true)
    : IByteSlice<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
{
    private readonly TSource image = source;
    public T Length => window ? size : image.Length;
    public T Read8(T offset) => !window ? image.Read8(offset) : op.IfLess(offset, size, image.Read8(op.Add(start, offset)), op.Literal(0));
    public T IndexOfZero(T at, T length)
    {
        if (!window) return image.IndexOfZero(at, length);
        T safe = op.IfFits(at, length, op.Literal(1), size, op.Literal(1), op.Literal(0));
        return image.IndexOfZero(op.Add(start, at), op.Multiply(safe, length));
    }
    public T Gather32(T at, T index, T stride)
    {
        if (!window) return image.Gather32(at, index, stride);
        T zero = op.Literal(0), end = op.Subtract(size, op.Literal(4));
        T value = image.Gather32(op.Add(start, at), index, stride);
        return op.IfLess(size, op.Literal(4), zero, op.IfFits(at, index, stride, end, value, zero));
    }
}

internal static class ImageCatalog
{
    internal const int Version = 3, ModuleName = Version + MetadataRows.VersionWords, Header = ModuleName + 1, Methods = Header + 8, Info = Methods + 8, Nesting = Info + 30,
        Generics = Nesting + 3, Width = Generics + MetadataRows.GenericWords;
    [InlineArray(Width)]
    internal struct Record<T> { private T first; }
    [InlineArray(1)]
    private struct Position<T> { private T first; }

    internal static ImageWindow<T, TOps, TSource> Window<T, TOps, TSource>(TOps op, TSource bytes, int count, T part)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (count == 0) return new(op, bytes, part, part, false);
        T directory = op.Subtract(bytes.Length, op.Literal((uint)count * 12));
        T row = op.Add(directory, op.Multiply(part, op.Literal(12)));
        return new(op, bytes, bytes.Gather32(row, op.Literal(0), op.Literal(4)),
            bytes.Gather32(row, op.Literal(1), op.Literal(4)));
    }

    internal static void Decode<T, TOps, TSource>(TOps op, TSource bytes, int count, T part, Span<T> record)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T directory = op.Subtract(bytes.Length, op.Literal((uint)count * 12));
        for (uint i = 0; i < Version; i++)
            record[(int)i] = bytes.Gather32(op.Add(directory, op.Literal(i * 4)), part, op.Literal(12));
        var image = new ImageWindow<T, TOps, TSource>(op, bytes, record[0], record[1]);
        PeHeaders.Define(op, image, record[Header..Methods]);
        MetadataRows.Define(op, image, record[Header..Methods], record[Methods..Info],
            record[Info..(Info + 8)], record[(Info + 8)..Nesting], record[Nesting..Generics], record[Generics..], record[Version..ModuleName], record[ModuleName..Header]);
    }

    internal static void Read<T, TOps>(TOps catalog, T row, Span<T> result) where TOps : IIndexedWords<T>
    {
        for (uint i = 0; i < result.Length; i++)
            result[(int)i] = catalog.Load(catalog.Add(row, catalog.Literal(i)));
    }

    internal static void Locate<T, TOps>(TOps catalog, T token, Span<T> record) where TOps : IIndexedWords<T>
    {
        var (part, _) = Origin(catalog, token);
        Read(catalog, catalog.Multiply(part, catalog.Literal(Width)), record);
    }

    internal static (T Part, T Token) Origin<T, TOps>(TOps catalog, T token) where TOps : IIndexedWords<T>
    {
        Position<T> pos = default;
        pos[0] = catalog.Literal(0);
        catalog.Fold(catalog.Literal((uint)(catalog.Capacity / Width)), pos,
            new Search<T, TOps>(catalog, catalog.And(token, catalog.Literal(0xffffff))));
        T row = catalog.Multiply(pos[0], catalog.Literal(Width));
        T basis = catalog.Load(catalog.Add(row, catalog.Literal(2)));
        return (pos[0], catalog.Subtract(token, basis));
    }

    private readonly struct Search<T, TOps>(TOps op, T rid) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            T row = op.Multiply(i, op.Literal(Width));
            T offset = op.Load(op.Add(row, op.Literal(2)));
            state[0] = op.IfLess(offset, rid, i, state[0]);
        }
    }
}
