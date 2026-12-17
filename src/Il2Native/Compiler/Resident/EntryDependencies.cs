using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

/// <summary>Finds the module and declaring-type initializer dependencies of one method.</summary>
internal static class EntryDependencies
{
    internal static RowShader Shader()
    {
        var words = new WgslWords();
        var result = new string[4];
        Define<string, WgslWords, WgslWords>(words, words, words.Input(8), words.Input(8), words.Input(8), result);
        return words.Finish(result);
    }

    internal static void Scan(ReadOnlySpan<byte> image, ReadOnlySpan<uint> metadata,
        ReadOnlySpan<uint> layout, ReadOnlySpan<uint> ssa, Span<uint> output) =>
        Define<uint, ScalarWords, ScalarSlice>(default, new ScalarSlice(image), metadata, layout, ssa, output);

    private const int Previous = 0, ModuleEnd = 1, OwnerRid = 2, OwnerStart = 3, OwnerEnd = 4, TablesValid = 5;
    private const int Initializer = 0, NamesValid = 1;

    [InlineArray(6)]
    private struct TypeState<T> { private T first; }

    [InlineArray(2)]
    private struct MethodState<T> { private T first; }

    private static void Define<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> layout, ReadOnlySpan<T> ssa, Span<T> output)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        if (metadata.Length != 8 || layout.Length != 8 || ssa.Length != 8 || output.Length != 4)
            throw new ArgumentException("Invalid dependency row width");

        T zero = op.Literal(0), one = op.Literal(1), limit = op.Literal(0x1000000);
        T typeCount = layout[1], methodCount = metadata[2], entry = layout[7], length = image.Length;
        T Width(T width, T ok) => op.IfEqual(width, op.Literal(2), ok, op.IfEqual(width, op.Literal(4), ok, zero));
        T active = op.IfEqual(ssa[0], zero, op.IfEqual(ssa[1], zero, zero, one), zero);
        T valid = Width(layout[3], Width(layout[6], active));
        valid = op.IfLess(typeCount, limit, valid, zero);
        valid = op.IfLess(methodCount, limit, valid, zero);
        valid = op.IfEqual(typeCount, zero, zero, valid);
        valid = op.IfEqual(entry, zero, zero, valid);
        valid = op.IfLess(methodCount, entry, zero, valid);
        valid = op.IfLess(layout[2], layout[3], zero, valid);
        valid = op.IfLess(metadata[3], op.Add(op.Literal(8), layout[6]), zero, valid);
        valid = op.IfFits(layout[0], typeCount, layout[2], length, valid, zero);
        valid = op.IfFits(metadata[1], methodCount, metadata[3], length, valid, zero);
        valid = op.IfFits(layout[4], layout[5], one, length, valid, zero);

        // MethodList starts are nondecreasing. Empty types share the next start,
        // so the last start at or before the entry determines its owner.
        T end = op.Add(methodCount, one);
        TypeState<T> types = default;
        types[Previous] = zero; types[ModuleEnd] = end; types[OwnerRid] = zero;
        types[OwnerStart] = zero; types[OwnerEnd] = end; types[TablesValid] = valid;
        T column = op.Add(layout[0], op.Subtract(layout[2], layout[3]));
        op.Fold(op.IfEqual(valid, one, typeCount, zero), types,
            new TypeStep<T, TOps, TSource>(op, image, column, layout[2], layout[3], entry, end));

        T owner = types[OwnerRid];
        T tablesOk = types[TablesValid];
        T moduleCount = op.IfEqual(tablesOk, one, op.Subtract(types[ModuleEnd], one), zero);
        T ownerCount = op.IfEqual(tablesOk, one,
            op.IfEqual(owner, one, zero, op.Subtract(types[OwnerEnd], types[OwnerStart])), zero);
        T names = op.Add(metadata[1], op.Literal(8));
        MethodState<T> module = default, declaring = default;
        module[Initializer] = declaring[Initializer] = zero;
        module[NamesValid] = declaring[NamesValid] = tablesOk;
        op.Fold(moduleCount, module, new MethodStep<T, TOps, TSource>(op, image, names,
            metadata[3], layout[4], layout[5], layout[6], one));
        op.Fold(ownerCount, declaring, new MethodStep<T, TOps, TSource>(op, image, names,
            metadata[3], layout[4], layout[5], layout[6], types[OwnerStart]));

        T ok = op.And(module[NamesValid], declaring[NamesValid]);
        output[0] = op.IfEqual(active, zero, zero, op.IfEqual(ok, one, zero, op.Literal(10)));
        output[1] = op.IfEqual(ok, one, module[Initializer], zero);
        output[2] = op.IfEqual(ok, one, declaring[Initializer], zero);
        output[3] = op.IfEqual(ok, one, op.Or(op.Literal(0x02000000), owner), zero);
    }

    private static T ReadIndex<T, TOps, TSource>(TOps op, TSource image, T at, T width)
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T small = op.Or(image.Read8(at), op.ShiftLeft(image.Read8(op.Add(at, op.Literal(1))), 8));
        return op.IfEqual(width, op.Literal(2), small, image.Gather32(at, op.Literal(0), op.Literal(1)));
    }

    private readonly ref struct TypeStep<T, TOps, TSource>(TOps op, TSource source,
        T column, T stride, T width, T entry, T end) : IRowStep<T>
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;

        public void Apply(T index, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T start = ReadIndex(op, image, op.Add(column, op.Multiply(index, stride)), width);
            T ok = op.IfLess(start, state[Previous], zero, state[TablesValid]);
            ok = op.IfLess(end, start, zero, ok);
            state[TablesValid] = op.IfEqual(index, zero, op.IfEqual(start, one, ok, zero), ok);
            state[Previous] = start;
            state[ModuleEnd] = op.IfEqual(index, one, start, state[ModuleEnd]);
            state[OwnerRid] = op.IfLess(entry, start, state[OwnerRid], op.Add(index, one));
            state[OwnerStart] = op.IfLess(entry, start, state[OwnerStart], start);
            state[OwnerEnd] = op.IfLess(entry, start, op.IfLess(start, state[OwnerEnd], start, state[OwnerEnd]), end);
        }
    }

    private readonly ref struct MethodStep<T, TOps, TSource>(TOps op, TSource source,
        T column, T stride, T strings, T size, T width, T first) : IRowStep<T>
        where TOps : IWordOps<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;

        public void Apply(T index, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T rid = op.Add(first, index);
            T cell = op.Add(column, op.Multiply(op.Subtract(rid, one), stride));
            T name = ReadIndex(op, image, cell, width);
            T at = op.Add(strings, name);
            T remaining = op.IfLess(name, size, op.Subtract(size, name), zero);
            T length = image.IndexOfZero(at, remaining);
            T ok = op.IfEqual(name, zero, zero, state[NamesValid]);
            ok = op.IfEqual(length, zero, zero, ok);
            ok = op.IfEqual(length, op.Literal(uint.MaxValue), zero, ok);
            // Exact ".cctor" in the UTF-8 string heap.
            T match = op.IfEqual(length, op.Literal(6), one, zero);
            T prefix = image.Gather32(at, zero, one);
            match = op.IfEqual(prefix, op.Literal(0x7463632e), match, zero);
            match = op.IfEqual(image.Read8(op.Add(at, op.Literal(4))), op.Literal('o'), match, zero);
            match = op.IfEqual(image.Read8(op.Add(at, op.Literal(5))), op.Literal('r'), match, zero);
            state[NamesValid] = op.IfEqual(match, one, op.IfEqual(state[Initializer], zero, ok, zero), ok);
            state[Initializer] = op.IfEqual(match, one, op.Or(op.Literal(0x06000000), rid), state[Initializer]);
        }
    }
}
