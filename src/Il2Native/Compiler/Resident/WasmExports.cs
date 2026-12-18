using static Il2Native.Compiler.Resident.ExportRoots;
using static Il2Native.Compiler.Resident.IntegerSignatures;

namespace Il2Native.Compiler.Resident;

internal enum ExportSection { Types, Names, Bodies }

// Keep the public numeric ABI separate from the internal all-i64 convention.
// The directory prefix is optional Main followed by the named roots in attribute order.
internal readonly ref struct WasmExports<T, TOps, TSource>(TOps op, TOps roots, TSource source, T first,
    T managed, ExportSection section, bool wide = false) : IRowStep<T>
    where TOps : IQueueWords<T> where TSource : IByteSlice<T>, allows ref struct
{
    private readonly TSource image = source;
    private T C(uint value) => op.Literal(value);
    private T Field(T row, uint offset) => roots.Load(op.Add(row, C(offset)));

    private static T Narrow(TOps words, T type, bool wide)
    {
        T one = words.Literal(1), zero = words.Literal(0);
        T kind = Stack(words, type);
        T native32 = wide ? zero : words.IfEqual(kind, words.Literal(4), one, zero);
        return words.IfEqual(kind, one, one, native32);
    }

    public void Apply(T index, scoped Span<T> state)
    {
        T row = op.Add(C(Header), op.Multiply(index, C(Stride)));
        T args = Field(row, Arity), start = Field(row, Parameters), result = Field(row, Result);
        T empty = op.IfEqual(result, C(IntegerSignatures.Void), C(1), C(0));
        var w = new WasmWriter<T, TOps>(op, state[0]);
        T mark = C(0);
        switch (section)
        {
            case ExportSection.Types:
                w.B(0x60);
                w.U(args);
                break;
            case ExportSection.Names:
                args = Field(row, Length);
                start = Field(row, Name);
                w.U(args);
                break;
            case ExportSection.Bodies:
                mark = w.Begin();
                w.B(0);
                for (byte g = WasmArrays.Fault; g <= WasmArrays.Offset; g++)
                    w.Optional(managed, 0x41, 0, 0x24, g);
                break;
        }
        state[0] = w.Position;
        op.Fold(args, state, new Item(op, image, start, section, wide));
        w.Position = state[0];
        switch (section)
        {
            case ExportSection.Types:
                T present = op.Subtract(C(1), empty);
                w.Byte(present, C(1));
                w.Byte(op.IfEqual(Narrow(op, result, wide), C(1), C(0x7f), C(0x7e)), present);
                break;
            case ExportSection.Names:
                w.B(0);
                w.U(op.Add(first, index));
                break;
            case ExportSection.Bodies:
                w.B(0x10);
                w.U(op.Add(index, roots.Load(C(2))));
                w.When(empty, 0x1a);
                w.When(Narrow(op, result, wide), 0xa7);
                w.B(0x0b);
                w.End(mark);
                break;
        }
        state[0] = w.Position;
    }

    private readonly ref struct Item(TOps words, TSource source, T start, ExportSection section, bool wide) : IRowStep<T>
    {
        private readonly TSource image = source;
        public void Apply(T index, scoped Span<T> state)
        {
            var ops = words;
            T C(uint v) => ops.Literal(v);
            var w = new WasmWriter<T, TOps>(words, state[0]);
            T value = image.Read8(words.Add(start, index));
            if (section == ExportSection.Names) w.Byte(value, C(1));
            else if (section == ExportSection.Types)
                w.Byte(words.IfEqual(Narrow(words, value, wide), C(1), C(0x7f), C(0x7e)), C(1));
            else
            {
                w.Index(C(1), 0x20, index);
                w.When(Narrow(words, value, wide), 0xac);
            }
            state[0] = w.Position;
        }
    }
}
