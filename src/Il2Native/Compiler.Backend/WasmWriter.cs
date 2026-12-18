namespace Il2Native.Compiler.Resident;

// A byte cursor in executor storage. Length fixups occupy five bytes, the
// permitted padded u32 encoding. No host-side relocation or concatenation.
internal struct WasmWriter<T, TOps>(TOps op, T start) where TOps : IQueueWords<T>
{
    internal T Position = start;
    private T C(uint value) => op.Literal(value);
    internal void B(uint value) => Byte(C(value), C(1));
    internal void Bytes(params ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) B(b);
    }
    internal void Optional(T enabled, params ReadOnlySpan<byte> bytes)
    {
        foreach (byte b in bytes) When(enabled, b);
    }
    internal void When(T enabled, uint value) => Byte(C(value), enabled);
    internal void Byte(T value, T enabled)
    {
        op.StoreByte(Position, value, enabled);
        Position = op.Add(Position, enabled);
    }

    internal void U(T value) => Number(C(1), value);
    internal void Number(T enabled, T value)
    {
        for (int shift = 0; shift < 28; shift += 7)
        {
            T bits = op.ShiftRight(value, shift);
            T more = op.IfLess(bits, C(128), C(0), enabled);
            Byte(op.Or(op.And(bits, C(127)), op.ShiftLeft(more, 7)), enabled);
            enabled = more;
        }
        Byte(op.ShiftRight(value, 28), enabled);
    }

    internal void Index(T enabled, uint opcode, T value)
    {
        When(enabled, opcode);
        Number(enabled, value);
    }

    internal T Begin()
    {
        T mark = Position;
        Position = op.Add(Position, C(5));
        return mark;
    }

    internal void End(T mark) => PatchLength(mark, Position, C(1));

    internal void PatchLength(T mark, T end, T enabled)
    {
        T length = op.Subtract(end, op.Add(mark, C(5)));
        Fixed32(mark, length, enabled);
    }

    private void Fixed32(T at, T value, T enabled)
    {
        for (int i = 0; i < 5; i++)
        {
            T bits = op.ShiftRight(value, i * 7);
            if (i < 4) bits = op.Or(bits, C(128));
            op.StoreByte(op.Add(at, C((uint)i)), bits, enabled);
        }
    }

    // Program counters are nonnegative signed i32 constants.
    internal void Pc(T enabled, T value)
    {
        When(enabled, 0x41);
        Fixed32(Position, value, enabled);
        Position = op.Add(Position, op.Multiply(enabled, C(5)));
    }

    internal void Integer(T enabled, T lo, T hi)
    {
        When(enabled, 0x42);
        for (int i = 0; i < 9; i++)
        {
            int shift = i * 7;
            T bits = shift >= 32 ? op.ShiftRight(hi, shift - 32) : op.ShiftRight(lo, shift);
            // Only three bits cross the word boundary into this byte.
            // Mask before shuffling so constant WGSL operands cannot overflow.
            if (i == 4) bits = op.Or(bits, op.ShiftLeft(op.And(hi, C(7)), 4));
            Byte(op.Or(bits, C(128)), enabled);
        }
        Byte(op.IfLess(hi, C(0x80000000), C(0), C(127)), enabled);
    }
}
