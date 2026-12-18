using static Il2Native.Compiler.Resident.ResidentOps;

namespace Il2Native.Compiler.Resident;

/// <summary>Managed storage types in typed SSA; not the back-end storage actions.</summary>
internal static class SsaStorage
{
    internal const uint UnsupportedSignature = 9;
    internal const uint Void = 1, Boolean = 2, Char = 3, I1 = 4, U1 = 5, I2 = 6, U2 = 7,
        I4 = 8, U4 = 9, I8 = 10, U8 = 11, R4 = 12, R8 = 13, NativeInt = 0x18, NativeUInt = 0x19, IntArray = 0x1d;

    internal const uint GenericParameter0 = 0xfe, GenericStackType = 5; // symbolic until instance projection

    internal static T Stack<T, TOps>(TOps op, T type) where TOps : IWordOps<T> =>
        op.IfEqual(type, op.Literal(GenericParameter0), op.Literal(GenericStackType),
            op.IfEqual(IsFloat(op, type), op.Literal(1),
                op.IfEqual(type, op.Literal(R4), op.Literal(ResidentOps.SingleStack), op.Literal(ResidentOps.FloatStack)),
                ConcreteStack(op, type)));

    internal static T IsFloat<T, TOps>(TOps op, T type) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(type, op.Literal(R4)), op.Literal(2), op.Literal(1), op.Literal(0));

    private static T ConcreteStack<T, TOps>(TOps op, T type) where TOps : IWordOps<T> =>
        op.IfLess(type, op.Literal(SsaStorage.Boolean), op.Literal(0),
            op.IfLess(type, op.Literal(I8), op.Literal(1),
                op.IfEqual(type, op.Literal(IntArray), op.Literal(3),
                    op.IfLess(op.Subtract(type, op.Literal(NativeInt)), op.Literal(2), op.Literal(4), op.Literal(2)))));
}
