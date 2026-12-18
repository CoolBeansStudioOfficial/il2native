namespace Il2Native.Compiler.Resident;

// Scalar arrays in a bounded invocation region. Base points at a u32 length,
// followed by unboxed i32 elements. Use widened arithmetic until the checked
// address reaches a memory instruction. Address zero represents null.
internal static class WasmArrays
{
    internal const byte Top = 0, Fault = 1, Method = 2, Offset = 3;
    internal const uint Helpers = 4;
    internal const byte Overflow = 1, Exhausted = 2, Null = 3, Bounds = 4, DivideByZero = 5;

    internal static bool Fits(WasmTarget target)
    {
        if (target.StackBase < 4 || target.StackBytes < 4 || (target.StackBase & 3) != 0) return false;
        ulong limit = (ulong)target.StackBase + (uint)target.StackBytes;
        return (limit - 1) / 65536 < (ulong)target.InitialPages && limit <= long.MaxValue;
    }

    internal static void Types<T, TOps>(ref WasmWriter<T, TOps> w, T enabled) where TOps : IQueueWords<T>
    {
        w.Optional(enabled, 0x60, 1, 0x7e, 1, 0x7e); // allocate
        w.Optional(enabled, 0x60, 1, 0x7e, 1, 0x7e); // length
        w.Optional(enabled, 0x60, 2, 0x7e, 0x7e, 1, 0x7e); // read
        w.Optional(enabled, 0x60, 3, 0x7e, 0x7e, 0x7e, 0); // write
    }

    internal static void Globals<T, TOps>(ref WasmWriter<T, TOps> w, T enabled, TOps op, WasmTarget target)
        where TOps : IQueueWords<T>
    {
        // Four mutable globals. The first is the region cursor, the others
        // preserve the original fault and location across propagation.
        w.Optional(enabled, 6, 30, 4, 0x7e, 1);
        w.Integer(enabled, op.Literal((uint)target.StackBase), op.Literal((uint)(target.StackBase >> 32)));
        w.When(enabled, 0x0b);
        for (int i = 0; i < 3; i++) w.Optional(enabled, 0x7f, 1, 0x41, 0, 0x0b);
    }

    internal static void Exports<T, TOps>(ref WasmWriter<T, TOps> w, T enabled) where TOps : IQueueWords<T>
    {
        w.Optional(enabled, "\u0005fault\u0003\u0001"u8);
        w.Optional(enabled, "\u000bfaultMethod\u0003\u0002"u8);
        w.Optional(enabled, "\u000bfaultOffset\u0003\u0003"u8);
    }

    internal readonly struct Bodies<T, TOps>(TOps op, WasmTarget target) : IRowStep<T>
        where TOps : IQueueWords<T>
    {
        private void Address(ref WasmWriter<T, TOps> w)
        {
            if (target.Width == AddressWidth.Bits32) w.B(0xa7);
        }

        private static void FailIf(ref WasmWriter<T, TOps> w, byte fault, bool returnsValue = true)
        {
            w.Bytes(0x04, 0x40, 0x41, fault, 0x24, Fault);
            if (returnsValue) w.Bytes(0x42, 0);
            w.Bytes(0x0f, 0x0b);
        }

        public void Apply(T index, scoped Span<T> state)
        {
            var w = new WasmWriter<T, TOps>(op, state[0]);
            T mark = w.Begin();
            w.Bytes(1, 2, 0x7e); // length parameter, base and cursor locals
            w.Bytes(0x20, 0);
            if (target.Width == AddressWidth.Bits32) w.Bytes(0x42, 0, 0x53);
            else
            {
                // .NET checks the native length before using a 32-bit array
                // length. An unsigned comparison also rejects negatives.
                w.Integer(op.Literal(1), op.Literal(int.MaxValue), op.Literal(0));
                w.B(0x56);
            }
            FailIf(ref w, Overflow);
            // Compute byte demand only after the length has passed the range
            // check; a large positive native value must not wrap to fit.
            w.Bytes(0x20, 0, 0x42, 1, 0x7c, 0x42, 2, 0x86);
            ulong limit = unchecked((ulong)target.StackBase + (uint)target.StackBytes);
            w.Integer(op.Literal(1), op.Literal((uint)limit), op.Literal((uint)(limit >> 32)));
            w.Bytes(0x23, Top, 0x7d, 0x56);
            FailIf(ref w, Exhausted);
            w.Bytes(0x23, Top, 0x22, 1);
            Address(ref w);
            w.Bytes(0x20, 0, 0xa7, 0x36, 2, 0);
            w.Bytes(0x20, 1, 0x42, 4, 0x7c, 0x21, 2);
            // Zero exactly the payload, even for previously occupied storage.
            w.Bytes(0x02, 0x40, 0x03, 0x40, 0x20, 0, 0x50, 0x0d, 1);
            w.Bytes(0x20, 2);
            Address(ref w);
            w.Bytes(0x41, 0, 0x36, 2, 0);
            w.Bytes(0x20, 2, 0x42, 4, 0x7c, 0x21, 2);
            w.Bytes(0x20, 0, 0x42, 1, 0x7d, 0x21, 0, 0x0c, 0, 0x0b, 0x0b);
            w.Bytes(0x20, 2, 0x24, Top, 0x20, 1, 0x0b);
            w.End(mark);

            // length, load and store. Test null before reading any header.
            for (int operation = 0; operation < 3; operation++)
            {
                bool store = operation == 2;
                mark = w.Begin();
                w.Bytes(0, 0x20, 0, 0x50);
                FailIf(ref w, Null, !store);
                if (operation != 0) w.Bytes(0x20, 1);
                w.Bytes(0x20, 0);
                Address(ref w);
                w.Bytes(0x35, 2, 0); // i64.load32_u
                if (operation != 0)
                {
                    w.B(0x5a); // unsigned index >= length includes negative indices
                    FailIf(ref w, Bounds, !store);
                    w.Bytes(0x20, 0, 0x20, 1, 0x42, 2, 0x86, 0x7c);
                    Address(ref w);
                    if (store) w.Bytes(0x20, 2, 0xa7, 0x36, 2, 4);
                    else w.Bytes(0x34, 2, 4); // i64.load32_s
                }
                w.B(0x0b);
                w.End(mark);
            }
            state[0] = w.Position;
        }
    }
}
