namespace Il2Native.Compiler.Resident;

/// <summary>Bounds-checked PE/CLI header decoder for one raw assembly image.</summary>
internal static class PeHeaders
{
    internal static RowShader Shader()
    {
        var words = new WgslWords();
        var row = new string[8];
        Define<string, WgslWords, WgslWords>(words, words, row);
        return words.Finish(row);
    }

    internal static void Decode(ReadOnlySpan<byte> image, Span<uint> row) =>
        Define<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(image), row);

    private static void Define<T, TOps, TSource>(TOps op, TSource image, Span<T> row)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (row.Length != 8) throw new ArgumentException("Invalid header row width");
        var read = new ImageReader<T, TOps, TSource>(op, image);
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1), length = image.Length;
        T Eq(T a, T b) => op.IfEqual(a, b, one, zero);
        T AtLeast(T a, T b) => op.IfLess(a, b, zero, one);

        T pe = read.U32(zero, 0x3c);
        T sections = read.U16(pe, 6), optionalSize = read.U16(pe, 20);
        T optional = read.At(pe, 24), magic = read.U16(optional);
        T directories = op.IfEqual(magic, C(0x10b), C(96), C(112));
        T directoryBase = op.Add(optional, directories);
        T valid = Eq(read.U16(zero), C(0x5a4d));
        valid = op.And(valid, AtLeast(pe, C(64)));
        valid = op.And(valid, read.Fits(pe, C(24), length));
        valid = op.And(valid, Eq(read.U32(pe), C(0x4550)));
        valid = op.And(valid, read.Fits(optional, optionalSize, length));
        valid = op.And(valid, op.Or(Eq(magic, C(0x10b)), Eq(magic, C(0x20b))));
        valid = op.And(valid, AtLeast(optionalSize, read.At(directories, 15 * 8)));
        valid = op.And(valid, AtLeast(read.U32(op.Subtract(directoryBase, C(4))), C(15)));

        T table = op.Add(optional, optionalSize);
        T cliRva = read.U32(directoryBase, 14 * 8), cliSize = read.U32(directoryBase, 14 * 8 + 4);
        T count = op.IfEqual(valid, one, sections, zero);
        var cli = PeSections.Locate(op, image, table, count, cliRva);
        T actualSize = read.U32(cli.File);
        T cliOk = AtLeast(cli.Remaining, cliSize);
        cliOk = op.And(cliOk, AtLeast(cliSize, actualSize));
        cliOk = op.And(cliOk, AtLeast(actualSize, C(72)));

        T rootRva = read.U32(cli.File, 8), size = read.U32(cli.File, 12);
        var root = PeSections.Locate(op, image, table, op.IfEqual(cliOk, one, count, zero), rootRva);
        T rootOk = op.And(AtLeast(root.Remaining, size), AtLeast(size, C(20)));
        rootOk = op.And(rootOk, Eq(read.U32(root.File), C(0x424a5342)));

        T status = op.IfEqual(rootOk, one, zero, C(3));
        status = op.IfEqual(cliOk, one, status, C(2));
        status = op.IfEqual(valid, one, status, one);
        T Emit(T value) => op.IfEqual(status, zero, value, zero);
        row[0] = status;
        row[1] = Emit(table);
        row[2] = Emit(sections);
        row[3] = Emit(cli.File);
        row[4] = Emit(root.File);
        row[5] = Emit(size);
        row[6] = Emit(read.U32(cli.File, 20));
        row[7] = Emit(read.U32(cli.File, 16));
    }
}
