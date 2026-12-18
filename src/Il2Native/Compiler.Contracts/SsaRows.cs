using static Il2Native.Compiler.Resident.ResidentOps;

namespace Il2Native.Compiler.Resident;

/// <summary>Typed SSA row and bound call contracts shared by import, closure and analysis.</summary>
internal static class SsaRows
{
    // High holds the upper word of an i64 constant or the resolved one-based
    // directory index of a live call after discovery.
    internal const int Kind = 0, Literal = 1, First = 2, Second = 3, In = 4,
        Left = 5, Right = 6, Out = 7, ResultType = 8, Queue = 9, Frame = 10, Arity = 11,
        Storage = 12, High = 13, Top = 14, Parent = 15, Stride = 16;
    // A Leave has no call arity and never defines an SSA stack value. A
    // second resume edge may use those otherwise empty words.
    internal const int InnerFinallyTarget = Arity, InnerFinallyLink = Parent;
    internal const int FinallyResumeSelector = High; // endfinally only
    internal const uint ProtectedCall = 0x80000000, CallArityMask = 0xffff, CallSubstitutionMask = 0x00ff0000;
    internal const uint CallShapeMask = CallArityMask | CallSubstitutionMask;

    // A forwarded generic parameter is bound against the caller, not against
    // a provisional callee row. Scan uses this key and freeze checks it.
    internal static (T Shape, T Substitution, T Forwarded) BindCallShape<T, TOps>(TOps op, T site, T caller)
        where TOps : IWordOps<T>
    {
        T arity = op.And(site, op.Literal(CallArityMask));
        T argument = op.And(site, op.Literal(CallSubstitutionMask));
        T forwarded = op.IfEqual(argument, op.Literal(SsaStorage.GenericParameter0 << 16),
            op.Literal(1), op.Literal(0));
        T closed = op.IfEqual(forwarded, op.Literal(1), op.And(caller, op.Literal(CallSubstitutionMask)), argument);
        return (op.Or(arity, closed), closed, forwarded);
    }
    internal static T FaultableInteger<T, TOps>(TOps op, T kind, T result) where TOps : IWordOps<T> =>
        op.IfEqual(FloatDivision(op, kind, result), op.Literal(1), op.Literal(0), FaultableInteger(op, kind));

    // The untyped EH shape check deliberately remains conservative until
    // it can consume the typed exceptional-continuation proof.
    internal static T FaultableInteger<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.Or(FaultableBinary(op, kind), CheckedConversion(op, kind));

    internal static (T Target, T Next) FinallyContinuation<T, TOps>(TOps src, T start, T head, T inner)
        where TOps : IIndexedWords<T>
    {
        T row = src.Multiply(src.Add(start, src.Subtract(head, src.Literal(1))), src.Literal(Stride));
        T target = src.IfEqual(inner, src.Literal(1), src.Literal(InnerFinallyTarget), src.Literal(Literal));
        T link = src.IfEqual(inner, src.Literal(1), src.Literal(InnerFinallyLink), src.Literal(High));
        return (src.Load(src.Add(row, target)), src.Load(src.Add(row, link)));
    }

    internal const uint Unsupported = 13, CapacityExceeded = 14;
}
