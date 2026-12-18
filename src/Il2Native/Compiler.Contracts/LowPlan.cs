namespace Il2Native.Compiler.Resident;

// Packed low IR row layout. Deliberate field overlays are local to operation families.
internal static class LowPlan
{
    internal const int Kind = 0, Immediate = 1, High = 2, StorageMode = 3, Left = 4, Right = 5,
        Destination = 6, First = 7, Second = 8, Result = 9, Input = 10, Arity = 11, Stride = 12;
    // Integral binary-division rows have no immediate, storage or call arity.
    internal const int FaultKinds = Arity, PairLeftLow = Immediate, PairLeftHigh = High, PairRight = StorageMode;
    // A checked conversion has one operand, no immediate and no call arity.
    internal const int RangeMinLow = Immediate, RangeMinHigh = High, RangeLimitLow = Right, RangeLimitHigh = Arity;
    internal const int ConversionFlags = Input;
    internal const int OverflowPredicate = Arity, OverflowCoercions = Input,
        OverflowMinLow = Immediate, OverflowMinHigh = High;
    // Calls, array operations and returns have no second successor.
    // Scratch caller roots become verified actions after callee modes are known.
    internal const int RegionActions = Second;
    internal const uint RewindBefore = 1, RestoreOnFault = 2, RestoreOnReturn = 4, CarryReturn = 8;
    internal const int Method = 5; // first instruction, span, parameters, total registers, frame owner
    internal const uint HasArrays = 1, HasFaults = 2;
    internal const uint OwnershipMask = 3, FinallyResume = 4, InnerFinallyResume = 8;

    // These operations carry an ownership action instead of a second edge.
    internal static T FaultBoundary<T, TOps>(TOps op, T kind, T result) where TOps : IWordOps<T>
    {
        T zero = op.Literal(0), one = op.Literal(1);
        T call = op.IfEqual(kind, op.Literal(ResidentOps.Call), one, zero);
        T array = op.IfLess(op.Subtract(kind, op.Literal(ResidentOps.NewArray)), op.Literal(4), one, zero);
        return op.Or(op.Or(call, array), SsaRows.FaultableInteger(op, kind, result));
    }
}

// The emission input: verified function rows, the verification result,
// and the unchanged declared exports carried forward to this boundary.
internal readonly struct LowModule<T, TOps>(TOps functions, ExportDirectory<T, TOps> exports,
    ReadOnlySpan<T> verification) where TOps : IIndexedWords<T>
{
    internal TOps Functions => functions;
    internal ExportDirectory<T, TOps> Exports => exports;
    internal T Status { get; } = verification[0];
    internal T Flags { get; } = verification[1];
}
