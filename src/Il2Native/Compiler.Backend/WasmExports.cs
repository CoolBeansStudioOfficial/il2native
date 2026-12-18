namespace Il2Native.Compiler.Resident;

internal enum ExportSection { Types, Names, Bodies }

// Keep the public numeric ABI separate from the internal all-i64 convention.
// The directory prefix is optional Main followed by the named roots in attribute order.
internal readonly struct WasmExports<T, TOps>(TOps op, ExportDirectory<T, TOps> roots, T first,
    T faults, ExportSection section, bool wide = false) : IRowStep<T>
    where TOps : IQueueWords<T>
{
    private T C(uint value) => op.Literal(value);

    private static T Narrow(TOps words, T type, bool wide)
    {
        T one = words.Literal(1), zero = words.Literal(0);
        T native32 = wide ? zero : words.IfEqual(type, words.Literal(ExportDirectory<T, TOps>.NativeInt), one, zero);
        return words.IfEqual(type, words.Literal(ExportDirectory<T, TOps>.Int32), one, native32);
    }

    public void Apply(T index, scoped Span<T> state)
    {
        T args = roots.Field(index, ExportDirectory<T, TOps>.Arity);
        T start = roots.Field(index, ExportDirectory<T, TOps>.Parameters);
        T result = roots.Field(index, ExportDirectory<T, TOps>.Result);
        T empty = op.IfEqual(result, C(ExportDirectory<T, TOps>.Void), C(1), C(0));
        var w = new WasmWriter<T, TOps>(op, state[0]);
        T mark = C(0);
        switch (section)
        {
            case ExportSection.Types:
                w.B(0x60);
                w.U(args);
                break;
            case ExportSection.Names:
                args = roots.Field(index, ExportDirectory<T, TOps>.Length);
                start = roots.Field(index, ExportDirectory<T, TOps>.Name);
                w.U(args);
                break;
            case ExportSection.Bodies:
                mark = w.Begin();
                w.B(0);
                for (byte g = WasmArrays.Fault; g <= WasmArrays.Offset; g++)
                    w.Optional(faults, 0x41, 0, 0x24, g);
                break;
        }
        state[0] = w.Position;
        op.Fold(args, state, new Item(op, roots, start, section, wide));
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
                w.U(op.Add(index, roots.HasMain));
                w.When(empty, 0x1a);
                w.When(Narrow(op, result, wide), 0xa7);
                w.B(0x0b);
                w.End(mark);
                break;
        }
        state[0] = w.Position;
    }

    private readonly struct Item(TOps words, ExportDirectory<T, TOps> directory, T start, ExportSection section, bool wide) : IRowStep<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            var ops = words;
            T C(uint v) => ops.Literal(v);
            var w = new WasmWriter<T, TOps>(words, state[0]);
            T value = section == ExportSection.Names ? directory.Byte(start, index) : directory.ParameterType(start, index);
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
