namespace Il2Native.Compiler.Resident;

// Ordered low IR guards for a binary operation. The operands are the row's
// verified left and right values. First test Right == 0; then test
// Left == PairLeft && Right == PairRight. An absent fault omits its test.
// These are managed exception identities, not backend exception codes.
internal readonly record struct ConditionalFaults<T>(T ZeroFault, T PairFault,
    T PairLeftLow, T PairLeftHigh, T PairRight);

// Integer predicates are lower-inclusive and upper-inclusive. Floating
// predicates check the truncated input against [lower, upper) and reject NaN.
internal readonly record struct ConversionCheck<T>(T Valid, T Flags, T MinLow, T MinHigh, T LimitLow, T LimitHigh);

internal readonly record struct BinaryOverflowCheck<T>(T Valid, T Predicate, T Coercions, T MinLow, T MinHigh);

internal static class ArithmeticChecks
{
    internal const uint DivideByZero = 1, Overflow = 2;
    internal const uint Floating = 1, SignedLower = 2, UnsignedUpper = 4, ZeroExtend32 = 8, UnsignedResult = 16;

    internal const uint SignedAdd = 1, UnsignedAdd = 2, SignedSubtract = 3, UnsignedSubtract = 4,
        SignedMultiply = 5, UnsignedMultiply = 6;
    internal const uint Narrow = 1, WidenLeft = 2, WidenRight = 4;

    internal static BinaryOverflowCheck<T> OverflowCheck<T, TOps>(TOps op, T kind, T width, T lhs, T rhs, bool native64)
        where TOps : IWordOps<T>
    {
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1);
        T Eq(T x, uint y) => op.IfEqual(x, C(y), one, zero);
        T Integral(T x) => op.Or(op.Or(Eq(x, 1), Eq(x, 2)), Eq(x, 4));
        T predicate = op.Add(op.Subtract(kind, C(IntegerGraph.AddOvf)), one);
        T known = op.IfLess(op.Subtract(predicate, one), C(6), one, zero);
        T narrow = op.Or(Eq(width, 1), native64 ? zero : Eq(width, 4));
        // For checked unsigned mixed native/i32 arithmetic, the i32
        // operand is zero-extended. The typed result still sets the width.
        T widen = native64 ? op.And(Eq(width, 4), Eq(op.And(predicate, one), 0)) : zero;
        T coercions = op.Or(op.Multiply(narrow, C(Narrow)),
            op.Or(op.Multiply(op.And(widen, Eq(lhs, 1)), C(WidenLeft)),
                op.Multiply(op.And(widen, Eq(rhs, 1)), C(WidenRight))));
        T valid = op.And(known, op.And(Integral(width), op.And(Integral(lhs), Integral(rhs))));
        return new(valid, predicate, coercions,
            op.IfEqual(narrow, one, C(0x80000000), zero),
            op.IfEqual(narrow, one, C(uint.MaxValue), C(0x80000000)));
    }

    private static readonly (uint Type, long Min, ulong Max)[] ConversionBounds =
    [
        (IntegerSignatures.I1, sbyte.MinValue, (ulong)sbyte.MaxValue), (IntegerSignatures.U1, 0, byte.MaxValue),
        (IntegerSignatures.I2, short.MinValue, (ulong)short.MaxValue), (IntegerSignatures.U2, 0, ushort.MaxValue),
        (IntegerSignatures.I4, int.MinValue, int.MaxValue), (IntegerSignatures.U4, 0, uint.MaxValue),
        (IntegerSignatures.I8, long.MinValue, long.MaxValue), (IntegerSignatures.U8, 0, ulong.MaxValue)
    ];

    internal static ConversionCheck<T> Conversion<T, TOps>(TOps op, T kind, T input, T storage, bool native64)
        where TOps : IWordOps<T>
    {
        T C(uint n) => op.Literal(n);
        T zero = C(0), one = C(1);
        T target = op.IfEqual(storage, C(IntegerSignatures.NativeInt),
            C(native64 ? IntegerSignatures.I8 : IntegerSignatures.I4), storage);
        target = op.IfEqual(storage, C(IntegerSignatures.NativeUInt),
            C(native64 ? IntegerSignatures.U8 : IntegerSignatures.U4), target);
        T floating = IntegerGraph.IsFloatStack(op, input);
        T unsignedSource = op.IfEqual(kind, C(IntegerGraph.ConvertOvfUn), one, zero);
        T input32 = op.IfEqual(input, one, one, native64 ? zero : op.IfEqual(input, C(4), one, zero));
        T unsignedResult = op.And(target, one);
        T integerFlags = op.Or(op.IfEqual(unsignedSource, one, zero, C(SignedLower)),
            op.Or(op.Multiply(op.Or(unsignedResult, unsignedSource), C(UnsignedUpper)),
                op.Multiply(op.And(input32, unsignedSource), C(ZeroExtend32))));
        T floatFlags = op.Or(C(Floating), op.Multiply(unsignedResult, C(UnsignedResult)));
        T flags = op.IfEqual(floating, one, floatFlags, integerFlags);

        T present = zero, loMin = zero, hiMin = zero, loLimit = zero, hiLimit = zero;
        foreach (var (type, min, max) in ConversionBounds)
        {
            T match = op.IfEqual(target, C(type), one, zero);
            present = op.Or(present, match);
            // The exclusive power of two is exact even when max rounds up.
            ulong minBits = BitConverter.DoubleToUInt64Bits(min);
            ulong endBits = BitConverter.DoubleToUInt64Bits(max == ulong.MaxValue ? 18446744073709551616.0 : (double)(max + 1));
            loMin = op.IfEqual(match, one, op.IfEqual(floating, one, C((uint)minBits), C(unchecked((uint)min))), loMin);
            hiMin = op.IfEqual(match, one, op.IfEqual(floating, one, C((uint)(minBits >> 32)), C(unchecked((uint)(min >> 32)))), hiMin);
            loLimit = op.IfEqual(match, one, op.IfEqual(floating, one, C((uint)endBits), C((uint)max)), loLimit);
            hiLimit = op.IfEqual(match, one, op.IfEqual(floating, one, C((uint)(endBits >> 32)), C((uint)(max >> 32))), hiLimit);
        }
        T integer = op.IfEqual(input, one, one, op.IfEqual(input, C(2), one, op.IfEqual(input, C(4), one, zero)));
        return new(op.And(present, op.Or(floating, integer)), flags, loMin, hiMin, loLimit, hiLimit);
    }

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
