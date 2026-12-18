namespace Il2Native.Compiler.Resident;

// Ordered low IR guards for a binary operation. The operands are the row's
// verified left and right values. First test Right == 0; then test
// Left == PairLeft && Right == PairRight. An absent fault omits its test.
// These are managed exception identities, not backend exception codes.
internal readonly record struct ConditionalFaults<T>(T ZeroFault, T PairFault,
    T PairLeftLow, T PairLeftHigh, T PairRight);

internal static class ArithmeticChecks
{
    internal const uint DivideByZero = 1, Overflow = 2;

    internal static T IsIntegralDivision<T, TOps>(TOps op, T kind, T width) where TOps : IWordOps<T> =>
        op.And(IntegerGraph.Division(op, kind),
            op.IfEqual(IntegerGraph.FloatDivision(op, kind, width), op.Literal(0), op.Literal(1), op.Literal(0)));

    internal static ConditionalFaults<T> Division<T, TOps>(TOps op, T kind, T width, bool native64)
        where TOps : IWordOps<T>
    {
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1);
        T integer = IsIntegralDivision(op, kind, width);
        T signed = op.And(integer,
            op.IfEqual(op.And(op.Subtract(kind, C(IntegerGraph.Divide)), one), zero, one, zero));
        T narrow = op.IfEqual(width, one, one, native64 ? zero : op.IfEqual(width, C(4), one, zero));
        // Both signed quotient and remainder throw on MinValue, -1.
        return new(
            op.IfEqual(integer, one, C(DivideByZero), zero),
            op.IfEqual(signed, one, C(Overflow), zero),
            op.IfEqual(narrow, one, C(0x80000000), zero),
            op.IfEqual(narrow, one, C(uint.MaxValue), C(0x80000000)), C(uint.MaxValue));
    }
}
