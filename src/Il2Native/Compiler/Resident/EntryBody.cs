namespace Il2Native.Compiler.Resident;

/// <summary>Locate a reached method body. Instruction decoding belongs to SSA import.</summary>
internal static class EntryBody
{
    internal static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> header,
        ReadOnlySpan<T> metadata, Span<T> row)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (header.Length != 8 || metadata.Length != 8 || row.Length != 8)
            throw new ArgumentException("Invalid method body row width");
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T C(uint value) => op.Literal(value);
        T zero = C(0), one = C(1);
        T Eq(T value, uint n) => op.IfEqual(value, C(n), one, zero);

        T requested = op.IfEqual(metadata[6], zero, zero, one);
        T active = op.IfEqual(op.Or(header[0], metadata[0]), zero, requested, zero);
        T rva = op.IfEqual(active, one, metadata[7], zero);
        var section = PeSections.Locate(op, image, header[1], header[2], rva);
        T start = section.File, flags = read.U16(start);
        T format = op.And(flags, C(3));
        T TinyOrFat(T tiny, T fat) => op.IfEqual(format, C(2), tiny, fat);
        T dwords = op.ShiftRight(flags, 12);
        T fatOk = op.And(Eq(format, 3), Eq(op.And(rva, C(3)), 0));
        fatOk = op.IfLess(dwords, C(3), zero, fatOk);
        T valid = TinyOrFat(one, fatOk);
        T headerSize = TinyOrFat(one, op.ShiftLeft(dwords, 2));
        T codeSize = TinyOrFat(op.ShiftRight(op.And(flags, C(255)), 2), read.U32(start, 4));
        T maxStack = TinyOrFat(C(8), read.U16(start, 2));
        T locals = TinyOrFat(zero, read.U32(start, 8));
        T noSections = TinyOrFat(one, Eq(op.And(flags, C(8)), 0));
        valid = op.IfEqual(codeSize, zero, zero, valid);
        valid = op.IfFits(headerSize, codeSize, one, section.Remaining, valid, zero);
        T sections = op.And(active, op.And(valid, Eq(noSections, 0)));
        valid = op.And(valid, MethodSections.Validate(op, image, start, section.Remaining,
            op.Add(headerSize, codeSize), codeSize, sections));

        T code = op.Add(start, headerSize);
        T publish = op.And(valid, active);
        T Emit(T word) => op.IfEqual(publish, one, word, zero);
        T status = op.IfEqual(requested, publish, zero, C(7));
        row[0] = op.IfEqual(metadata[0], zero, status, metadata[0]);
        row[1] = Emit(start);
        row[2] = Emit(code);
        row[3] = Emit(codeSize);
        row[4] = Emit(maxStack);
        row[5] = Emit(locals);
        row[6] = Emit(Eq(noSections, 0));
        row[7] = Emit(TinyOrFat(zero, Eq(op.And(flags, C(0x10)), 0x10))); // InitLocals
    }
}
