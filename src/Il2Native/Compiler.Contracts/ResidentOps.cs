namespace Il2Native.Compiler.Resident;

// Shared IR operation vocabulary. Import and lowering decide what each operation means;
// back ends map lowered operations to instructions without seeing the IL decoder.
internal static class ResidentOps
{
    internal const uint Constant = 1, Return = 2, Nop = 3, Dup = 4, Pop = 5,
        Jump = 6, IfFalse = 7, IfTrue = 8, Add = 9, Subtract = 10, Multiply = 11,
        And = 12, Or = 13, Xor = 14, Negate = 15, Not = 16,
        BranchEqual = 17, BranchGe = 18, BranchGt = 19, BranchLe = 20, BranchLt = 21,
        BranchNe = 22, BranchGeUn = 23, BranchGtUn = 24, BranchLeUn = 25, BranchLtUn = 26,
        Equal = 27, Greater = 28, GreaterUn = 29, Less = 30, LessUn = 31, Switch = 32,
        LoadLocal = 33, StoreLocal = 34, LoadArgument = 35, StoreArgument = 36, Call = 37,
        Constant64 = 38, ShiftLeft = 39, ShiftRight = 40, ShiftRightUn = 41, ConvertInteger = 42,
        NewArray = 43, ArrayLength = 44, LoadElement = 45, StoreElement = 46, Null = 47, Leave = 48, DeferredNumeric = 49, Throw = 50, EndFinally = 51,
        Divide = 52, DivideUn = 53, Remainder = 54, RemainderUn = 55,
        AddOvf = 56, AddOvfUn = 57, SubtractOvf = 58, SubtractOvfUn = 59,
        MultiplyOvf = 60, MultiplyOvfUn = 61, ConvertOvf = 62, ConvertOvfUn = 63,
        ConstantR4 = 64, ConstantR8 = 65, ConvertR4 = 66, ConvertR8 = 67, ConvertRUn = 68;
    // Both represent CLI F. Retain the precision that CLR arithmetic uses
    // instead of treating every intermediate as a double.
    internal const uint FloatStack = 6, SingleStack = 7;

    internal static T IsFloatStack<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(kind, op.Literal(FloatStack)), op.Literal(2), op.Literal(1), op.Literal(0));

    internal static T FloatOps<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(kind, op.Literal(ConstantR4)), op.Literal(5), op.Literal(1), op.Literal(0));
    internal static T Division<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(kind, op.Literal(Divide)), op.Literal(4), op.Literal(1), op.Literal(0));

    internal static T CheckedSum<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(kind, op.Literal(AddOvf)), op.Literal(4), op.Literal(1), op.Literal(0));

    internal static T CheckedProduct<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(kind, op.Literal(MultiplyOvf)), op.Literal(2), op.Literal(1), op.Literal(0));

    internal static T CheckedConversion<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.IfLess(op.Subtract(kind, op.Literal(ConvertOvf)), op.Literal(2), op.Literal(1), op.Literal(0));

    internal static T FaultableBinary<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.Or(Division(op, kind), op.Or(CheckedSum(op, kind), CheckedProduct(op, kind)));

    internal static T FloatArithmeticOp<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.Or(op.IfLess(op.Subtract(kind, op.Literal(Add)), op.Literal(3), op.Literal(1), op.Literal(0)),
            op.IfEqual(kind, op.Literal(Divide), op.Literal(1), op.Literal(0)));

    internal static T FloatDivision<T, TOps>(TOps op, T kind, T result) where TOps : IWordOps<T> =>
        op.IfEqual(kind, op.Literal(Divide), IsFloatStack(op, result), op.Literal(0));
}
