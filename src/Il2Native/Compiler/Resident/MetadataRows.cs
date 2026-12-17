using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

/// <summary>Resolve the CLI tables, entry signature and declaring-type layout in one pass.</summary>
internal static class MetadataRows
{
    internal static RowShader Shader()
    {
        var words = new WgslWords();
        var row = new string[8];
        var signature = new string[4];
        var layout = new string[8];
        Define<string, WgslWords, WgslWords>(words, words, words.Input(8), row, signature, layout);
        return words.FinishRows(row, signature, layout);
    }

    internal static void Decode(ReadOnlySpan<byte> image, ReadOnlySpan<uint> header, Span<uint> row,
        Span<uint> signature, Span<uint> layout) =>
        Define<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(image), header, row, signature, layout);

    private const int Cursor = 0, Valid = 1, Tables = 2, Blobs = 4, Strings = 6;
    [InlineArray(8)]
    private struct Streams<T> { private T first; }

    private readonly ref struct StreamStep<T, TOps, TSource>(TOps op, TSource source, T root, T size)
        : IRowStep<T> where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;

        public void Apply(T index, scoped Span<T> state)
        {
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T zero = op.Literal(0), one = op.Literal(1);
            T at = state[Cursor], end = op.Add(root, size);
            T offset = read.U32(at), bytes = read.U32(at, 4);
            T name = read.At(at, 8);
            T left = op.Subtract(end, name);
            T length = image.IndexOfZero(name, op.IfLess(left, op.Literal(32), left, op.Literal(32)));
            T padded = op.And(read.At(length, 4), op.Literal(0xfffffffc));
            T ok = op.And(state[Valid], read.Fits(at, op.Literal(8), end));
            ok = op.IfLess(length, op.Literal(32), ok, zero);
            ok = op.And(ok, read.Fits(name, padded, end));
            ok = op.And(ok, read.Fits(offset, bytes, size));
            state[Cursor] = op.Add(name, padded);
            state[Valid] = ok;

            // A present stream has a nonzero absolute address, even when empty.
            T address = op.Add(root, offset);
            Match(state, Tables, name, length, "#~"u8, address, bytes);
            Match(state, Blobs, name, length, "#Blob"u8, address, bytes);
            Match(state, Strings, name, length, "#Strings"u8, address, bytes);
        }

        private void Match(scoped Span<T> state, int slot, T name, T length,
            ReadOnlySpan<byte> expected, T address, T bytes)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T match = op.IfEqual(length, op.Literal((uint)expected.Length), one, zero);
            for (int i = 0; i < expected.Length; i++)
            {
                T value = image.Read8(op.Add(name, op.Literal((uint)i)));
                match = op.IfEqual(value, op.Literal(expected[i]), match, zero);
            }
            T unique = op.IfEqual(state[slot], zero, state[Valid], zero);
            state[Valid] = op.IfEqual(match, one, unique, state[Valid]);
            state[slot] = op.IfEqual(match, one, address, state[slot]);
            state[slot + 1] = op.IfEqual(match, one, bytes, state[slot + 1]);
        }
    }

    // Counts are packed in table order. Split the mask into two u32 words
    // so rank uses the same primitives on every device.
    private readonly ref struct Counts<T, TOps, TSource>(TOps op, TSource source, T start, T low, T high)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        internal T this[int table]
        {
            get
            {
                T mask = table < 32 ? low : high;
                uint bit = 1u << (table & 31);
                T rank = op.PopCount(op.And(mask, op.Literal(bit - 1)));
                if (table >= 32) rank = op.Add(rank, op.PopCount(low));
                T count = image.Gather32(start, rank, op.Literal(4));
                return op.IfEqual(op.And(mask, op.Literal(bit)), op.Literal(0), op.Literal(0), count);
            }
        }
    }

    private static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> header,
        Span<T> row, Span<T> signature, Span<T> layout)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (header.Length != 8 || row.Length != 8 || signature.Length != 4 || layout.Length != 8)
            throw new ArgumentException("Invalid metadata row width");
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1), two = C(2), four = C(4);
        T root = header[4], size = header[5];
        T valid = read.Fits(root, size, image.Length);
        valid = op.IfLess(size, C(20), zero, valid);
        valid = op.IfEqual(read.U32(root), C(0x424a5342), valid, zero);
        T version = read.U32(root, 12);
        valid = op.IfEqual(version, zero, zero, valid);
        valid = op.IfEqual(op.And(version, C(3)), zero, valid, zero);
        valid = op.And(valid, read.Fits(C(20), version, size));
        T directory = op.Add(read.At(root, 16), version);
        T count = read.U16(directory, 2);
        T cursor = read.At(directory, 4);
        // Every stream header needs eight fixed bytes and a padded name.
        valid = op.IfFits(cursor, count, C(12), op.Add(root, size), valid, zero);
        valid = op.IfEqual(header[0], zero, valid, zero);
        Streams<T> streams = default;
        streams[Cursor] = cursor;
        streams[Valid] = valid;
        for (int i = 2; i < 8; i++) streams[i] = zero;
        op.Fold(op.IfEqual(valid, one, count, zero), streams,
            new StreamStep<T, TOps, TSource>(op, image, root, size));

        T tables = streams[Tables], blob = streams[Blobs];
        T directoryOk = op.IfEqual(tables, zero, zero, streams[Valid]);
        directoryOk = op.IfEqual(blob, zero, zero, directoryOk);
        T tableSize = streams[Tables + 1], end = op.Add(tables, tableSize);
        T heaps = read.Byte(tables, 6);
        T low = read.U32(tables, 8), high = read.U32(tables, 12);
        T countStart = read.At(tables, 24);
        T countWords = op.Add(op.PopCount(low), op.PopCount(high));
        T extra = op.IfEqual(op.And(heaps, C(0x40)), zero, zero, four);
        T position = op.Add(op.Add(countStart, op.ShiftLeft(countWords, 2)), extra);
        T tablesOk = op.IfLess(tableSize, C(24), zero, one);
        tablesOk = op.IfLess(high, C(1 << 13), tablesOk, zero);
        tablesOk = op.IfLess(end, position, zero, tablesOk);
        var counts = new Counts<T, TOps, TSource>(op, image, countStart, low, high);

        T HeapWidth(uint flag) => op.IfEqual(op.And(heaps, C(flag)), zero, two, four);
        T Width(T rows, uint threshold = 65536) => op.IfLess(rows, C(threshold), two, four);
        T Max(T a, T b) => op.IfLess(a, b, b, a);
        T strings = HeapWidth(1), guids = HeapWidth(2), blobs = HeapWidth(4);
        T modules = counts[0], refs = counts[1], types = counts[2], fields = counts[4];
        T pointers = counts[5], methods = counts[6];
        T fieldWidth = Width(fields), methodWidth = Width(methods);
        T scope = Width(Max(Max(modules, counts[26]), Max(counts[35], refs)), 16384);
        T typeRef = Width(Max(types, Max(refs, counts[27])), 16384);
        T names = op.Add(strings, strings);
        T typeStride = op.Add(op.Add(four, names), op.Add(typeRef, op.Add(fieldWidth, methodWidth)));
        T methodStride = op.Add(op.Add(C(8), strings), op.Add(blobs, Width(counts[8])));

        void Advance(T rows, T stride)
        {
            tablesOk = op.IfFits(position, rows, stride, end, tablesOk, zero);
            position = op.Add(position, op.Multiply(rows, stride));
        }
        Advance(modules, op.Add(op.Add(two, strings), op.Multiply(C(3), guids)));
        Advance(refs, op.Add(scope, names));
        T typeOffset = position;
        Advance(types, typeStride);
        Advance(counts[3], fieldWidth);
        Advance(fields, op.Add(op.Add(two, strings), blobs));
        Advance(pointers, methodWidth);
        T methodOffset = position;
        Advance(methods, methodStride);

        T token = header[6], rid = op.And(token, C(0xffffff));
        T entry = op.Add(methodOffset, op.Multiply(op.Subtract(rid, one), methodStride));
        T rva = read.U32(entry);
        T entryOk = op.IfEqual(op.And(token, C(0xff000000)), C(0x06000000), one, zero);
        entryOk = op.IfEqual(rid, zero, zero, entryOk);
        entryOk = op.IfLess(methods, rid, zero, entryOk);
        entryOk = op.IfEqual(rva, zero, zero, entryOk);
        entryOk = op.IfEqual(token, zero, one, entryOk);
        entryOk = op.IfEqual(op.And(header[7], C(0x10)), zero, entryOk, zero);

        T status = op.IfEqual(entryOk, one, zero, C(6));
        status = op.IfEqual(tablesOk, one, status, C(5));
        status = op.IfEqual(directoryOk, one, status, four);
        status = op.IfEqual(header[0], zero, status, header[0]);
        T Emit(T value) => op.IfEqual(status, zero, value, zero);
        T hasEntry = Emit(token);
        T Entry(T value) => op.IfEqual(hasEntry, zero, zero, value);
        row[0] = status;
        row[1] = Emit(op.IfEqual(methods, zero, zero, methodOffset));
        row[2] = Emit(methods);
        row[3] = Emit(methodStride);
        row[4] = Emit(blob);
        row[5] = Emit(streams[Blobs + 1]);
        row[6] = Entry(entry);
        row[7] = Entry(rva);

        T sig = op.Add(read.At(entry, 8), strings);
        signature[0] = Entry(op.IfEqual(blobs, two, read.U16(sig), read.U32(sig)));
        signature[1] = Entry(read.U16(entry, 6));
        signature[2] = Entry(read.U16(entry, 4));
        signature[3] = hasEntry;
        layout[0] = Entry(typeOffset);
        // MethodPtr changes MethodList semantics. Reject that indirection during scan.
        layout[1] = Entry(op.IfEqual(pointers, zero, types, zero));
        layout[2] = Entry(typeStride);
        layout[3] = Entry(methodWidth);
        layout[4] = Entry(streams[Strings]);
        layout[5] = Entry(streams[Strings + 1]);
        layout[6] = Entry(strings);
        layout[7] = Entry(rid);
    }
}
