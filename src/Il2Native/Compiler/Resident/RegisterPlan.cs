using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Each method carries its verified region obligation. Block arguments
// at equal stack depth share a register, so every edge transfers its prefix
// without copies. Calls receive a contiguous range and a frozen method index.
internal static class RegisterPlan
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
    internal const uint InvalidOperation = 23;
    internal const uint HasArrays = 1, HasFaults = 2;
    internal const uint OwnershipMask = 3, FinallyResume = 4, InnerFinallyResume = 8;
    internal static int Width(int capacity) => checked(capacity * (Stride + Method) + 1);

    [InlineArray(5)]
    private struct State<T> { private T first; }

    internal static void Define<T, TOps>(TOps dst, ResidentFreeze.View<T, TOps> program, TOps live,
        ResidentSolution.View<T, TOps> solution, Span<T> status, bool native64 = false)
        where TOps : IIndexedWords<T>
    {
        T zero = dst.Literal(0), one = dst.Literal(1);
        T end = program.End;
        T count = solution.Count;
        State<T> state = default;
        state[0] = solution.Prior;
        state[1] = state[2] = state[3] = state[4] = zero;
        dst.Fold(count, state, new LowerMethod<T, TOps>(dst, program.Graph, live, solution, end, native64));
        T published = dst.IfEqual(state[0], zero, count, zero);
        T planEnd = dst.Literal((uint)(dst.Capacity - 1));
        dst.Fold(dst.IfEqual(state[2], one, published, zero), state,
            new FinishMethod<T, TOps>(dst, planEnd));
        dst.Store(planEnd, published, one);
        status[0] = state[0];
        status[1] = dst.Or(state[2], state[4]);
    }

    private readonly struct FinishMethod<T, TOps>(TOps op, T end) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            T slot = op.Subtract(end, op.Multiply(op.Add(index, C(1)), C(Method)));
            T mode = op.And(op.Load(op.Add(slot, C(4))), C(OwnershipMask));
            op.Fold(op.Load(op.Add(slot, C(1))), state,
                new FinishBoundary<T, TOps>(op, end, op.Load(slot), mode));
        }
    }

    private readonly struct FinishBoundary<T, TOps>(TOps op, T end, T start, T mode) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = C(0), one = C(1), row = op.Multiply(op.Add(start, pc), C(Stride));
            T kind = op.Load(row);
            T call = op.IfEqual(kind, C(IntegerGraph.Call), one, zero);
            T boundary = op.Or(call, op.IfEqual(kind, C(IntegerGraph.NewArray), one, zero));
            T rewind = op.IfEqual(mode, one, boundary, zero);
            // Call ordinals were checked while building the plan. Do not
            // interpret an unrelated immediate as a method reference.
            T id = op.IfEqual(call, one, op.Load(op.Add(row, C(Immediate))), zero);
            T callee = op.Subtract(end, op.Multiply(op.Add(id, one), C(Method)));
            T calleeMode = op.And(op.Load(op.Add(callee, C(4))), C(OwnershipMask));
            T transfer = op.IfEqual(calleeMode, C(FrameOwnership.Preserve), zero, call);
            T action = op.Add(row, C(RegionActions)), mask = op.Add(row, C(High));
            T retained = op.IfEqual(transfer, one, op.Load(action), op.Load(mask));
            op.Store(mask, op.IfEqual(rewind, one, retained, zero), boundary);
            T array = op.IfLess(op.Subtract(kind, C(IntegerGraph.NewArray)), C(4), one, zero);
            T result = op.Load(op.Add(row, C(Result)));
            T faultable = op.Or(op.Or(call, array), IntegerGraph.FaultableInteger(op, kind, result));
            T ret = op.IfEqual(kind, C(IntegerGraph.Return), one, zero);
            T owns = op.IfEqual(mode, zero, zero, one);
            T fault = op.IfEqual(op.And(owns, faultable), one, C(RestoreOnFault), zero);
            T exit = op.IfEqual(op.And(owns, ret), one, C(RestoreOnReturn), zero);
            T returnedArray = op.IfEqual(op.Load(op.Add(row, C(StorageMode))),
                C(LowStorage.Reference), one, zero);
            T carry = op.IfEqual(op.And(op.And(owns, ret), returnedArray), one, C(CarryReturn), zero);
            op.Store(action, op.Or(op.Or(rewind, fault), op.Or(exit, carry)), op.Or(faultable, ret));
        }
    }

    private readonly struct LowerMethod<T, TOps>(TOps op, TOps src, TOps live, ResidentSolution.View<T, TOps> solution, T end, bool native64) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            T entry = op.Subtract(end, op.Multiply(op.Add(index, C(1)), C(MethodQueue.Fields)));
            T args = op.And(src.Load(op.Add(entry, C(1))), C(IntegerGraph.CallArityMask));
            T start = src.Load(op.Add(entry, C(2))), length = src.Load(op.Add(entry, C(3)));
            T graph = op.Multiply(start, C(IntegerGraph.Stride));
            T locals = op.And(src.Load(op.Add(graph, C(IntegerGraph.Frame))), C(65535));
            T frame = op.Add(args, locals);
            var proof = solution.Ownership(index);
            state[0] = op.IfEqual(state[0], C(0), proof.Error, state[0]);
            state[2] = op.Or(state[2], op.Multiply(proof.Managed, C(HasArrays)));
            state[4] = op.Or(state[4], op.Multiply(proof.Managed, C(HasFaults)));
            state[1] = state[3] = C(0);
            op.Fold(op.IfEqual(state[0], C(0), length, C(0)), state, new Lower<T, TOps>(op, src, live, start, length, args, frame, native64));
            T slot = op.Subtract(C((uint)(op.Capacity - 1)), op.Multiply(op.Add(index, C(1)), C(Method)));
            op.Store(slot, start, C(1));
            op.Store(op.Add(slot, C(1)), length, C(1));
            op.Store(op.Add(slot, C(2)), args, C(1));
            op.Store(op.Add(slot, C(3)), op.Add(frame, state[1]), C(1));
            op.Store(op.Add(slot, C(4)), op.Or(proof.Mode, state[3]), C(1));
        }
    }

    private readonly struct Lower<T, TOps>(TOps op, TOps src, TOps live, T start, T length, T args, T frame, bool native64)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        private T Field(T row, uint field) => src.Load(op.Add(row, C(field)));
        private T Register(T id) => op.Add(frame, op.Subtract(id, C(1)));
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = C(0), one = C(1), pos = op.Add(start, pc);
            T row = op.Multiply(pos, C(IntegerGraph.Stride));
            T dst = op.Multiply(pos, C(Stride));
            T depth = Field(row, IntegerGraph.In);
            T kind = op.IfEqual(depth, zero, zero, Field(row, IntegerGraph.Kind));
            T top = Field(row, IntegerGraph.Top);
            T node = op.Multiply(op.Add(start, op.Subtract(top, one)), C(IntegerGraph.Stride));
            T input = op.IfEqual(top, zero, zero, Field(node, IntegerGraph.ResultType));
            T literal = Field(row, IntegerGraph.Literal);
            T resumeSlot = Field(row, IntegerGraph.FinallyResumeSelector);
            T resumeFlag = op.IfEqual(resumeSlot, zero, C(FinallyResume), C(InnerFinallyResume));
            T resume = op.IfEqual(kind, C(IntegerGraph.EndFinally),
                op.IfEqual(literal, zero, zero, resumeFlag), zero);
            T call = op.IfEqual(kind, C(IntegerGraph.Call), one, zero);
            state[3] = op.Or(state[3], resume);
            T id = op.Subtract(Field(row, IntegerGraph.High), one);
            T end = op.IfEqual(kind, C(IntegerGraph.EndFinally), one, zero);
            T leave = op.IfEqual(kind, C(IntegerGraph.Leave), one, zero);
            T result = Field(row, IntegerGraph.ResultType);
            T integerFault = IntegerGraph.FaultableInteger(op, kind, result);
            state[4] = op.Or(state[4], op.Multiply(integerFault, C(HasFaults)));
            T supportedExtra = op.Or(IntegerGraph.FloatOps(op, kind), IntegerGraph.FloatDivision(op, kind, result));
            T known = op.IfLess(op.Subtract(kind, one), C(IntegerGraph.Leave), one,
                op.Or(op.Or(end, integerFault), supportedExtra));
            T outEmpty = op.IfEqual(Field(row, IntegerGraph.Out), one, one, zero);
            T edgePresent = op.IfEqual(Field(row, IntegerGraph.First), zero, zero, one);
            T badEdge = op.IfEqual(op.And(outEmpty, edgePresent), one, zero, op.Or(leave, end));
            T badHandlerStack = op.IfEqual(depth, one, zero, end);
            T selectorInvalid = op.IfLess(resumeSlot, C(2), zero, end);
            T innerTarget = Field(row, IntegerGraph.InnerFinallyTarget);
            T destinationInvalid = op.IfLess(length, literal, leave, zero);
            destinationInvalid = op.IfLess(length, innerTarget, leave, destinationInvalid);
            T badResume = op.Or(selectorInvalid, destinationInvalid);
            T invalid = op.IfEqual(depth, zero, zero,
                op.IfEqual(known, one, op.Or(op.Or(badEdge, badHandlerStack), badResume), one));
            T error = op.IfEqual(invalid, one, C(InvalidOperation), zero);
            state[0] = op.IfEqual(state[0], zero, error, state[0]);
            T local = op.IfLess(op.Subtract(kind, C(IntegerGraph.LoadLocal)), C(2), one, zero);
            literal = op.IfEqual(local, one, op.Add(literal, args), literal);
            literal = op.IfEqual(call, one, id, literal);
            T after = Field(row, IntegerGraph.Out);
            T size = op.IfEqual(after, zero, zero, op.Subtract(after, one));
            state[1] = op.IfLess(state[1], size, size, state[1]);
            op.Store(dst, kind, one);
            op.Store(op.Add(dst, C(Immediate)), literal, one);
            // Calls and allocations have no high immediate after resolution.
            T boundary = op.IfEqual(kind, C(IntegerGraph.NewArray), one, call);
            T roots = FrameOwnership.Roots(src, op.Multiply(start, C(IntegerGraph.Stride)),
                op.IfEqual(boundary, one, op.Subtract(depth, one), zero), top, frame, live.Load(pos));
            T high = op.IfEqual(leave, one, innerTarget, Field(row, IntegerGraph.High));
            T checkedBinary = op.Or(IntegerGraph.CheckedSum(op, kind), IntegerGraph.CheckedProduct(op, kind));
            T leftNodeId = Field(node, IntegerGraph.Parent);
            T leftNode = op.Multiply(op.Add(start, op.Subtract(leftNodeId, one)), C(IntegerGraph.Stride));

            op.Store(op.Add(dst, C(High)), op.IfEqual(boundary, one, roots, high), one);
            T storage = Field(row, IntegerGraph.Storage);
            op.Store(op.Add(dst, C(StorageMode)), NormalizeStorage(op, storage, native64), one);
            op.Store(op.Add(dst, C(Left)), Register(Field(row, IntegerGraph.Left)), one);
            op.Store(op.Add(dst, C(Right)), Register(Field(row, IntegerGraph.Right)), one);
            op.Store(op.Add(dst, C(Destination)), Register(size), one);
            op.Store(op.Add(dst, C(First)), op.Subtract(Field(row, IntegerGraph.First), one), one);
            // Stack arguments above the unchanged prefix become the callee's
            // responsibility. A surviving frame alias or stack duplicate
            // independently keeps the original allocation protected.
            T firstArg = Register(Field(row, IntegerGraph.Left));
            T prefix = op.Subtract(ReferenceLiveness.Bit(op, firstArg), one);
            T arity = op.And(Field(row, IntegerGraph.Arity), C(IntegerGraph.CallArityMask));
            T retained = op.IfEqual(arity, zero, roots, op.And(roots, prefix));
            op.Store(op.Add(dst, C(Second)), op.IfEqual(call, one, retained,
                op.Subtract(Field(row, IntegerGraph.Second), one)), one);
            op.Store(op.Add(dst, C(Result)), result, one);
            op.Store(op.Add(dst, C(Input)), input, one);
            op.Store(op.Add(dst, C(Arity)), arity, one);
            op.Fold(ArithmeticChecks.IsIntegralDivision(op, kind, result), state,
                new LowerDivision<T, TOps>(op, dst, kind, result,
                    Field(row, IntegerGraph.Left), Field(row, IntegerGraph.Right), length, native64));
            op.Fold(IntegerGraph.CheckedConversion(op, kind), state,
                new LowerConversion<T, TOps>(op, dst, kind, input, storage,
                    Field(row, IntegerGraph.Left), length, native64));
            op.Fold(checkedBinary, state,
                new LowerOverflow<T, TOps>(op, dst, kind, result, Field(leftNode, IntegerGraph.ResultType), input,
                    Field(row, IntegerGraph.Left), Field(row, IntegerGraph.Right), length, native64));
        }
    }

    internal static T NormalizeStorage<T, TOps>(TOps op, T storage, bool native64) where TOps : IWordOps<T>
    {
        T C(uint value) => op.Literal(value);
        T Pick(uint cli, uint low, T other) => op.IfEqual(storage, C(cli), C(low), other);
        T mode = C(LowStorage.Identity);
        if (native64) mode = Pick(IntegerSignatures.NativeUInt, LowStorage.UnsignedWide, mode);
        mode = Pick(IntegerSignatures.U8, LowStorage.UnsignedWide, mode);
        mode = Pick(IntegerSignatures.Void, LowStorage.NoValue, mode);
        mode = Pick(IntegerSignatures.IntArray, LowStorage.Reference, mode);
        mode = Pick(IntegerSignatures.R4, LowStorage.RoundToSingle, mode);
        mode = Pick(IntegerSignatures.R8, LowStorage.Double, mode);
        mode = Pick(IntegerSignatures.Boolean, LowStorage.Truncate8Zero, mode);
        mode = Pick(IntegerSignatures.U1, LowStorage.Truncate8Zero, mode);
        mode = Pick(IntegerSignatures.I1, LowStorage.Truncate8Signed, mode);
        mode = Pick(IntegerSignatures.Char, LowStorage.Truncate16Zero, mode);
        mode = Pick(IntegerSignatures.U2, LowStorage.Truncate16Zero, mode);
        return Pick(IntegerSignatures.I2, LowStorage.Truncate16Signed, mode);
    }

    private readonly struct LowerOverflow<T, TOps>(TOps op, T row, T kind, T width, T lhsType, T rhsType,
        T lhs, T rhs, T length, bool native64) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);

        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            var check = ArithmeticChecks.OverflowCheck(op, kind, width, lhsType, rhsType, native64);
            T operands = op.And(op.IfLess(op.Subtract(lhs, one), length, one, zero),
                op.IfLess(op.Subtract(rhs, one), length, one, zero));
            T error = op.IfEqual(op.And(check.Valid, operands), one, zero, C(InvalidOperation));
            state[0] = op.IfEqual(state[0], zero, error, state[0]);
            op.Store(op.Add(row, C(OverflowPredicate)), check.Predicate, one);
            op.Store(op.Add(row, C(OverflowCoercions)), check.Coercions, one);
            op.Store(op.Add(row, C(OverflowMinLow)), check.MinLow, one);
            op.Store(op.Add(row, C(OverflowMinHigh)), check.MinHigh, one);
        }
    }

    private readonly struct LowerConversion<T, TOps>(TOps op, T row, T kind, T input, T storage, T lhs, T length, bool native64)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);

        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            var check = ArithmeticChecks.Conversion(op, kind, input, storage, native64);
            T operand = op.IfLess(op.Subtract(lhs, one), length, one, zero);
            T error = op.IfEqual(op.And(check.Valid, operand), one, zero, C(InvalidOperation));
            state[0] = op.IfEqual(state[0], zero, error, state[0]);
            op.Store(op.Add(row, C(ConversionFlags)), check.Flags, one);
            op.Store(op.Add(row, C(RangeMinLow)), check.MinLow, one);
            op.Store(op.Add(row, C(RangeMinHigh)), check.MinHigh, one);
            op.Store(op.Add(row, C(RangeLimitLow)), check.LimitLow, one);
            op.Store(op.Add(row, C(RangeLimitHigh)), check.LimitHigh, one);
        }
    }

    private readonly struct LowerDivision<T, TOps>(TOps op, T row, T kind, T width, T lhs, T rhs, T length, bool native64)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);

        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T operands = op.And(op.IfLess(op.Subtract(lhs, one), length, one, zero),
                op.IfLess(op.Subtract(rhs, one), length, one, zero));
            T integerWidth = op.IfEqual(width, one, one, op.IfEqual(width, C(2), one,
                op.IfEqual(width, C(4), one, zero)));
            T valid = op.And(operands, integerWidth);
            state[0] = op.IfEqual(op.Or(valid, op.IfEqual(state[0], zero, zero, one)), one,
                state[0], C(InvalidOperation));
            var guards = ArithmeticChecks.Division(op, kind, width, native64);
            op.Store(op.Add(row, C(FaultKinds)), op.Or(guards.ZeroFault, op.ShiftLeft(guards.PairFault, 2)), one);
            op.Store(op.Add(row, C(PairLeftLow)), guards.PairLeftLow, one);
            op.Store(op.Add(row, C(PairLeftHigh)), guards.PairLeftHigh, one);
            op.Store(op.Add(row, C(PairRight)), guards.PairRight, one);
        }
    }
}
