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

internal static class LowNumeric
{
    internal const uint DivideByZero = 1, Overflow = 2;
    internal const uint Floating = 1, SignedLower = 2, UnsignedUpper = 4, ZeroExtend32 = 8, UnsignedResult = 16;

    internal const uint SignedAdd = 1, UnsignedAdd = 2, SignedSubtract = 3, UnsignedSubtract = 4,
        SignedMultiply = 5, UnsignedMultiply = 6;
    internal const uint Narrow = 1, WidenLeft = 2, WidenRight = 4;
}
