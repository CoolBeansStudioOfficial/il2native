namespace Il2Native.Compiler.Resident;

// Read-only export facts. No CLI signature blob or assembly access.
internal readonly struct ExportDirectory<T, TOps>(TOps rows) where TOps : IIndexedWords<T>
{
    internal const int Header = 3, Stride = 6;
    internal const int Token = 0, Arity = 1, Parameters = 2, Result = 3, Name = 4, Length = 5;
    internal const uint Void = 0, Int32 = 1, Int64 = 2, NativeInt = 3;

    internal T Count => rows.Load(rows.Literal(1));
    internal T HasMain => rows.Load(rows.Literal(2));
    internal T Field(T index, uint field) => rows.Load(rows.Add(rows.Literal(Header + field),
        rows.Multiply(index, rows.Literal(Stride))));
    internal T ParameterType(T start, T index)
    {
        T offset = rows.Add(start, index);
        T word = rows.Load(rows.ShiftRight(offset, 4));
        return rows.And(ShiftPair(rows, word, offset, right: true), rows.Literal(3));
    }

    // Two bits per normalized type; offsets are in pairs, not bytes.
    internal static T ShiftPair(TOps op, T value, T offset, bool right)
    {
        for (int bit = 1; bit <= 8; bit *= 2)
        {
            T clear = op.IfEqual(op.And(offset, op.Literal((uint)bit)), op.Literal(0), op.Literal(1), op.Literal(0));
            value = op.IfEqual(clear, op.Literal(1), value,
                right ? op.ShiftRight(value, 2 * bit) : op.ShiftLeft(value, 2 * bit));
        }
        return value;
    }

    internal T Byte(T start, T index)
    {
        T offset = rows.Add(start, index);
        T word = rows.Load(rows.ShiftRight(offset, 2));
        T lane = rows.And(offset, rows.Literal(3));
        T value = rows.IfEqual(lane, rows.Literal(0), word,
            rows.IfEqual(lane, rows.Literal(1), rows.ShiftRight(word, 8),
                rows.IfEqual(lane, rows.Literal(2), rows.ShiftRight(word, 16), rows.ShiftRight(word, 24))));
        return rows.And(value, rows.Literal(255));
    }
}
