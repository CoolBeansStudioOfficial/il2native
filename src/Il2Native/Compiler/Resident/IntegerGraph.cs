using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// One block per instruction. The block id is the IL byte offset, so an operand
// byte is never a valid branch target. Successors are encoded as offset + 1.
// Each block has typed arguments 1..depth. Edges pass the unchanged prefix,
// then the result (local definition depth + 1) when the operation produces one.
// This is block-argument SSA: a back edge supplies arguments to the same block
// without rewriting its uses. A zero depth tag means unreachable, not empty.
// Frame arguments and locals are a separate block-argument prefix on every
// edge. A store substitutes its operand at the specified index for that edge.
internal static class IntegerGraph
{
    // High holds the upper word of an i64 constant or the resolved one-based
    // directory index of a live call after discovery.
    internal const int Kind = 0, Literal = 1, First = 2, Second = 3, In = 4,
        Left = 5, Right = 6, Out = 7, ResultType = 8, Queue = 9, Frame = 10, Arity = 11,
        Storage = 12, High = 13, Top = 14, Parent = 15, Stride = 16;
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
        T forwarded = op.IfEqual(argument, op.Literal(IntegerSignatures.GenericParameter0 << 16),
            op.Literal(1), op.Literal(0));
        T closed = op.IfEqual(forwarded, op.Literal(1), op.And(caller, op.Literal(CallSubstitutionMask)), argument);
        return (op.Or(arity, closed), closed, forwarded);
    }
    internal const uint Invalid = 12, Unsupported = 13, CapacityExceeded = 14;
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

    internal static T FaultableInteger<T, TOps>(TOps op, T kind, T result) where TOps : IWordOps<T> =>
        op.IfEqual(FloatDivision(op, kind, result), op.Literal(1), op.Literal(0), FaultableInteger(op, kind));

    // The untyped EH shape check deliberately remains conservative until
    // it can consume the typed exceptional-continuation proof.
    internal static T FaultableInteger<T, TOps>(TOps op, T kind) where TOps : IWordOps<T> =>
        op.Or(FaultableBinary(op, kind), CheckedConversion(op, kind));

    private const int Cursor = 0, Error = 1, Count = 2, Last = 3;
    [InlineArray(4)]
    private struct State<T> { private T first; }

    [InlineArray(7)]
    private struct RouteState<T> { private T first; }

    internal static (T Target, T Next) FinallyContinuation<T, TOps>(TOps src, T start, T head, T inner)
        where TOps : IIndexedWords<T>
    {
        T row = src.Multiply(src.Add(start, src.Subtract(head, src.Literal(1))), src.Literal(Stride));
        T target = src.IfEqual(inner, src.Literal(1), src.Literal(InnerFinallyTarget), src.Literal(Literal));
        T link = src.IfEqual(inner, src.Literal(1), src.Literal(InnerFinallyLink), src.Literal(High));
        return (src.Load(src.Add(row, target)), src.Load(src.Add(row, link)));
    }

    internal static (T Status, T Instructions, T Reached, T Edges, T LastOffset, T ConstantShape, T Value)
        Import<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> body, IntegerList<T> arguments, IntegerList<T> locals,
            ReadOnlySpan<T> metadata, ReadOnlySpan<T> signature, ReadOnlySpan<T> generics, T available, T templateArgument, bool linked = false)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), one = op.Literal(1);
        T size = body[3];
        T overflow = op.IfLess(available, size, one, zero);
        T protectedBody = body[6];
        T limit = op.IfEqual(overflow, zero, size, zero);
        State<T> decode = default;
        decode[Cursor] = decode[Count] = decode[Last] = zero;
        decode[Error] = op.IfEqual(overflow, zero, zero, op.Literal(CapacityExceeded));
        op.Fold(limit, decode, new Decode<T, TOps, TSource>(op, image, body[2], size, arguments, locals, protectedBody, templateArgument));
        // Unsupported protected bodies never acquire a normal-only graph.
        decode[Error] = op.IfEqual(protectedBody, zero, decode[Error],
            op.IfEqual(decode[Error], zero, zero, op.Literal(IntegerSignatures.Unsupported)));
        op.Store(op.Literal(Frame), op.Or(op.ShiftLeft(arguments.Count, 16), locals.Count), limit);
        T instructions = decode[Count];
        T valid = op.IfEqual(decode[Error], zero, limit, zero);
        op.Fold(valid, decode, new CheckTargets<T, TOps, TSource>(op, image, body[2], size, metadata, signature, generics, linked, templateArgument));
        op.Fold(op.IfEqual(decode[Error], zero, protectedBody, zero), decode,
            new FinallyEdges.Prepare<T, TOps, TSource>(op, image, body));

        // Each offset can enter the queue only once. A second incoming edge
        // must agree on the whole stack shape, even if its block ran already.
        T run = op.IfEqual(decode[Error], zero, valid, zero);
        op.Store(op.Literal(In), one, run);
        op.Store(op.Literal(Queue), zero, run);
        State<T> work = default;
        work[Cursor] = op.IfEqual(run, zero, zero, one);
        work[Error] = decode[Error];
        work[Count] = work[Last] = zero;
        op.Fold(run, work, new Visit<T, TOps, TSource>(op, image, body[4], arguments.Result, size), tailSlot: Cursor);

        // Preserve the compact constant summary as a projection of this graph.
        T shape = op.IfEqual(instructions, op.Literal(2), one, zero);
        shape = op.IfEqual(op.Load(zero), op.Literal(Constant), shape, zero);
        T last = op.Multiply(decode[Last], op.Literal(Stride));
        shape = op.IfEqual(op.Load(last), op.Literal(Return), shape, zero);
        shape = op.IfEqual(op.Or(work[Error], body[6]), zero, shape, zero);
        return (work[Error], instructions, work[Cursor], work[Count], decode[Last], shape,
            op.IfEqual(shape, one, op.Load(op.Literal(Literal)), zero));
    }


    private readonly ref struct Decode<T, TOps, TSource>(TOps op, TSource source, T start, T size, IntegerList<T> arguments, IntegerList<T> locals, T protectedBody, T templateArgument)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private T C(uint n) => op.Literal(n);
        private T Eq(T a, uint n) => op.IfEqual(a, C(n), C(1), C(0));
        private T Range(T a, uint lower, uint length) =>
            op.IfLess(op.Subtract(a, C(lower)), C(length), C(1), C(0));

        public void Apply(T pc, scoped Span<T> state)
        {
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T zero = C(0), one = C(1);
            T active = op.IfEqual(state[Cursor], pc, Eq(state[Error], 0), zero);
            T at = op.Add(start, pc), code = read.Byte(at);
            T small = Range(code, 0x15, 10);
            T shortLeave = Eq(code, 0xde), longLeave = Eq(code, 0xdd);
            T leave = op.Or(shortLeave, longLeave);
            T shortBranch = op.Or(Range(code, 0x2b, 13), shortLeave);
            T longBranch = op.Or(Range(code, 0x38, 13), longLeave);
            T branch = op.Or(shortBranch, longBranch);
            T shortSlot = op.Or(op.Or(Eq(code, 0x0e), Eq(code, 0x10)), op.Or(Eq(code, 0x11), Eq(code, 0x13)));
            T shortOperand = op.Or(shortSlot, op.Or(shortBranch, Eq(code, 0x1f)));
            T longOperand = op.Or(longBranch, op.Or(Eq(code, 0x20), Eq(code, 0x28)));
            longOperand = op.Or(longOperand, op.Or(Eq(code, 0x22), Eq(code, 0x8d)));
            T length = op.IfEqual(shortOperand, one, C(2), op.IfEqual(longOperand, one, C(5), one));
            length = op.IfEqual(op.Or(Eq(code, 0x21), Eq(code, 0x23)), one, C(9), length);
            T arg = read.Byte(at, 1);
            T extended = Eq(code, 0xfe);
            T wideSlot = op.And(extended, op.Or(op.Or(Eq(arg, 9), Eq(arg, 11)), op.Or(Eq(arg, 12), Eq(arg, 14))));
            length = op.IfEqual(wideSlot, one, C(3), length);
            T table = Eq(code, 0x45);
            T word = read.U32(at, 1);
            T tableStart = op.Add(pc, C(5));
            T fits = op.IfFits(tableStart, word, C(4), size, one, zero);
            T tableEnd = op.Add(tableStart, op.ShiftLeft(word, 2));
            T next = op.IfEqual(table, one, tableEnd, op.Add(pc, op.Add(length, extended)));
            T signed = op.IfLess(arg, C(128), arg, op.Or(arg, C(0xffffff00)));
            T operand = op.IfEqual(longOperand, one, word, signed);
            T target = op.Add(next, operand);
            T literal = op.IfEqual(small, one, op.Subtract(code, C(0x16)), operand);

            T kind = op.IfEqual(code, zero, C(Nop), zero);
            kind = op.IfEqual(Range(code, 0x15, 12), one, C(Constant), kind);
            kind = op.IfEqual(code, C(0x25), C(Dup), kind);
            kind = op.IfEqual(code, C(0x26), C(Pop), kind);
            kind = op.IfEqual(code, C(0x28), C(Call), kind);
            kind = op.IfEqual(code, C(0x2a), C(Return), kind);
            T branchBase = op.IfEqual(shortBranch, one, C(0x2b), C(0x38));
            T branchId = op.Subtract(code, branchBase);
            T branchKind = op.IfLess(branchId, C(3), op.Add(C(Jump), branchId),
                op.Add(C(BranchEqual - 3), branchId));
            kind = op.IfEqual(branch, one, branchKind, kind);
            kind = op.IfEqual(leave, one, C(Leave), kind);
            kind = op.IfEqual(table, one, C(Switch), kind);
            T compare = op.And(extended, Range(arg, 1, 5));
            kind = op.IfEqual(compare, one, op.Add(C(Equal - 1), arg), kind);
            kind = op.IfEqual(Range(code, 0x58, 3), one, op.Add(C(Add), op.Subtract(code, C(0x58))), kind);
            kind = op.IfEqual(code, C(0x6b), C(ConvertR4), kind);
            kind = op.IfEqual(code, C(0x6c), C(ConvertR8), kind);
            kind = op.IfEqual(code, C(0x76), C(ConvertRUn), kind);
            kind = op.IfEqual(code, C(0xc3), C(DeferredNumeric), kind); // ckfinite requires an arithmetic fault
            kind = op.IfEqual(Range(code, 0xd8, 2), one, op.Add(C(MultiplyOvf), op.Subtract(code, C(0xd8))), kind);
            kind = op.IfEqual(Range(code, 0xd6, 2), one, op.Add(C(AddOvf), op.Subtract(code, C(0xd6))), kind);
            kind = op.IfEqual(Range(code, 0xda, 2), one, op.Add(C(SubtractOvf), op.Subtract(code, C(0xda))), kind);
            kind = op.IfEqual(Range(code, 0x5b, 4), one, op.Add(C(Divide), op.Subtract(code, C(0x5b))), kind);
            kind = op.IfEqual(Range(code, 0x5f, 3), one, op.Add(C(And), op.Subtract(code, C(0x5f))), kind);
            kind = op.IfEqual(code, C(0x65), C(Negate), kind);
            kind = op.IfEqual(code, C(0x66), C(Not), kind);

            kind = op.IfEqual(code, C(0x21), C(Constant64), kind);
            kind = op.IfEqual(code, C(0x22), C(ConstantR4), kind);
            kind = op.IfEqual(code, C(0x23), C(ConstantR8), kind);
            kind = op.IfEqual(Range(code, 0x62, 3), one, op.Add(C(ShiftLeft), op.Subtract(code, C(0x62))), kind);
            // conv.i1/i2/i4/i8 and conv.u1/u2/u4/u8 select a storage type.
            T conversion = op.IfEqual(Range(code, 0x67, 4), one,
                op.Add(C(IntegerSignatures.I1), op.ShiftLeft(op.Subtract(code, C(0x67)), 1)), zero);
            conversion = op.IfEqual(code, C(0x6d), C(IntegerSignatures.U4), conversion);
            conversion = op.IfEqual(code, C(0x6e), C(IntegerSignatures.U8), conversion);
            conversion = op.IfEqual(code, C(0xd1), C(IntegerSignatures.U2), conversion);
            conversion = op.IfEqual(code, C(0xd2), C(IntegerSignatures.U1), conversion);
            conversion = op.IfEqual(code, C(0xd3), C(IntegerSignatures.NativeInt), conversion);
            conversion = op.IfEqual(code, C(0xe0), C(IntegerSignatures.NativeUInt), conversion);
            kind = op.IfEqual(conversion, zero, kind, C(ConvertInteger));
            T checkedUn = Range(code, 0x82, 10);
            T checkedSigned = op.Or(Range(code, 0xb3, 8), Range(code, 0xd4, 2));
            T checkedFixed = op.IfEqual(Range(code, 0x82, 4), one,
                op.Add(C(IntegerSignatures.I1), op.ShiftLeft(op.Subtract(code, C(0x82)), 1)),
                op.Add(C(IntegerSignatures.U1), op.ShiftLeft(op.Subtract(code, C(0x86)), 1)));
            T checkedType = op.IfEqual(Range(code, 0x8a, 2), one,
                op.Add(C(IntegerSignatures.NativeInt), op.Subtract(code, C(0x8a))), checkedFixed);
            T signedType = op.IfEqual(Range(code, 0xd4, 2), one,
                op.Add(C(IntegerSignatures.NativeInt), op.Subtract(code, C(0xd4))),
                op.Add(C(IntegerSignatures.I1), op.Subtract(code, C(0xb3))));
            conversion = op.IfEqual(checkedUn, one, checkedType, op.IfEqual(checkedSigned, one, signedType, conversion));
            kind = op.IfEqual(checkedUn, one, C(ConvertOvfUn), op.IfEqual(checkedSigned, one, C(ConvertOvf), kind));

            kind = op.IfEqual(code, C(0x8d), C(NewArray), kind);
            kind = op.IfEqual(code, C(0x8e), C(ArrayLength), kind);
            kind = op.IfEqual(code, C(0x94), C(LoadElement), kind);
            kind = op.IfEqual(code, C(0x9e), C(StoreElement), kind);
            kind = op.IfEqual(code, C(0x14), C(Null), kind);
            kind = op.IfEqual(code, C(0x7a), C(Throw), kind);
            kind = op.IfEqual(op.And(protectedBody, Eq(code, 0xdc)), one, C(EndFinally), kind);
            T loadArg = op.Or(Range(code, 2, 4), op.Or(Eq(code, 0x0e), op.And(extended, Eq(arg, 9))));
            T storeArg = op.Or(Eq(code, 0x10), op.And(extended, Eq(arg, 11)));
            T loadLocal = op.Or(Range(code, 6, 4), op.Or(Eq(code, 0x11), op.And(extended, Eq(arg, 12))));
            T storeLocal = op.Or(Range(code, 10, 4), op.Or(Eq(code, 0x13), op.And(extended, Eq(arg, 14))));
            kind = op.IfEqual(loadArg, one, C(LoadArgument), kind);
            kind = op.IfEqual(storeArg, one, C(StoreArgument), kind);
            kind = op.IfEqual(loadLocal, one, C(LoadLocal), kind);
            kind = op.IfEqual(storeLocal, one, C(StoreLocal), kind);
            T argSlot = op.Or(loadArg, storeArg);
            T slot = op.Or(argSlot, op.Or(loadLocal, storeLocal));
            T ordinal = op.And(op.Subtract(code, C(2)), C(3));
            ordinal = op.IfEqual(shortSlot, one, arg, op.IfEqual(wideSlot, one, read.U16(at, 2), ordinal));
            T slotCount = op.IfEqual(argSlot, one, arguments.Count, locals.Count);
            T list = op.IfEqual(argSlot, one, arguments.Start, locals.Start);
            T listEnd = op.IfEqual(argSlot, one, arguments.End, locals.End);
            T validSlot = op.And(active, op.IfLess(ordinal, slotCount, slot, zero));
            T type = IntegerSignatures.Slot(op, image, list, listEnd, slotCount,
                op.IfEqual(validSlot, one, ordinal, zero), templateArgument);
            T typedArgument = op.IfEqual(templateArgument, zero, type, templateArgument);
            type = op.IfEqual(argSlot, one, typedArgument, type);
            T storage = op.IfEqual(slot, one, type, conversion);
            storage = op.IfEqual(kind, C(Return), arguments.Result, storage);

            T jump = op.Or(Eq(kind, Jump), leave);
            T fall = op.Or(jump, op.Or(op.Or(Eq(kind, Return), Eq(kind, Throw)), Eq(kind, EndFinally)));
            T badTarget = op.IfLess(target, size, zero, branch);
            T badFall = op.IfLess(next, size, zero, Eq(fall, 0));
            T error = op.IfEqual(op.Or(badTarget, badFall), zero, zero, C(Invalid));
            error = op.IfEqual(kind, zero, C(Unsupported), error);
            error = op.IfLess(ordinal, slotCount, error, op.IfEqual(slot, one, C(Invalid), error));
            error = op.IfEqual(op.And(table, Eq(fits, 0)), one, C(Invalid), error);
            error = op.IfLess(size, next, C(Invalid), error);
            state[Error] = op.IfEqual(active, one, error, state[Error]);
            state[Cursor] = op.IfEqual(active, one, next, state[Cursor]);
            state[Last] = op.IfEqual(active, one, pc, state[Last]);
            state[Count] = op.Add(state[Count], active);

            T row = op.Multiply(pc, C(Stride));
            T first = op.IfEqual(fall, zero, op.Add(next, one), zero);
            T destination = op.Add(target, one);
            first = op.IfEqual(jump, one, destination, first);
            T second = op.IfEqual(op.And(branch, Eq(fall, 0)), one, destination, zero);
            op.Store(row, op.IfEqual(active, one, kind, zero), one);
            T immediate = op.IfEqual(op.Or(table, Eq(kind, Call)), one, word, op.IfEqual(kind, C(Constant), literal, zero));
            T wideImmediate = op.Or(Eq(kind, Constant64), Eq(kind, ConstantR8));
            T floatConstant = op.Or(Eq(kind, ConstantR4), Eq(kind, ConstantR8));
            immediate = op.IfEqual(op.Or(op.Or(wideImmediate, floatConstant), Eq(kind, NewArray)), one, word, immediate);
            immediate = op.IfEqual(slot, one, ordinal, immediate);
            op.Store(op.Add(row, C(Literal)), op.IfEqual(active, one, immediate, zero), one);
            op.Store(op.Add(row, C(First)), op.IfEqual(active, one, first, zero), one);
            op.Store(op.Add(row, C(Second)), op.IfEqual(active, one, second, zero), one);
            for (int field = In; field < Stride; field++)
            {
                T value = field switch
                {
                    Storage => storage,
                    High => op.IfEqual(wideImmediate, one, read.U32(at, 5), zero),
                    _ => zero
                };
                op.Store(op.Add(row, C((uint)field)), op.IfEqual(active, one, value, zero), one);
            }
        }
    }

    private readonly ref struct CheckTargets<T, TOps, TSource>(TOps op, TSource source, T start, T size,
        ReadOnlySpan<T> metadata, ReadOnlySpan<T> signature, ReadOnlySpan<T> generics, bool linked, T templateArgument)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> methods = metadata, info = signature, genericTables = generics;
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = op.Literal(0), stride = op.Literal(Stride);
            T row = op.Multiply(pc, stride);
            for (uint field = First; field <= Second; field++)
            {
                T edge = op.Load(op.Add(row, op.Literal(field)));
                T dest = op.Multiply(op.Subtract(edge, op.Literal(1)), stride);
                T bad = op.IfEqual(op.Load(dest), zero, op.Literal(Invalid), state[Error]);
                state[Error] = op.IfEqual(edge, zero, state[Error], bad);
            }
            // Decode operand envelopes once, but do not make a dead operand
            // a semantic failure. Right is scratch until the SSA row is visited.
            State<T> binding = default;
            binding[0] = binding[1] = binding[2] = binding[3] = zero;
            T one = op.Literal(1), kind = op.Load(row), operand = op.Load(op.Add(row, op.Literal(Literal)));
            T allocation = op.IfEqual(kind, op.Literal(NewArray), one, zero);
            op.Fold(allocation, binding, new ResolveArray<T, TOps, TSource>(op, image, methods, info, row));
            T call = op.IfEqual(kind, op.Literal(Call), one, zero);
            T spec = op.And(call, op.IfEqual(op.ShiftRight(operand, 24), op.Literal(0x2b), one, zero));
            op.Fold(op.Subtract(call, spec), binding, new Resolve<T, TOps, TSource>(op, image, methods, info, row, linked));
            op.Fold(spec, binding, new CheckMethodSpec<T, TOps, TSource>(op, image, methods, info, genericTables, operand, row, linked, templateArgument));
            op.Store(op.Add(row, op.Literal(Right)), binding[Error], op.Or(allocation, call));
            T count = op.IfEqual(kind, op.Literal(Switch), operand, zero);
            T end = op.Subtract(op.Load(op.Add(row, op.Literal(First))), op.Literal(1));
            op.Fold(count, state, new CaseTarget<T, TOps, TSource>(op, image, start, size, pc, end));
        }
    }

    private readonly ref struct CheckMethodSpec<T, TOps, TSource>(TOps op, TSource source,
        ReadOnlySpan<T> metadata, ReadOnlySpan<T> info, ReadOnlySpan<T> generics, T token, T row, bool linked, T templateArgument) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> methods = metadata, signature = info, tables = generics;
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = op.Literal(0);
            var spec = GenericMethodSpec.Read(op, image, methods, signature, tables, token, templateArgument);
            T one = op.Literal(1);
            T target = linked ? spec.Owner : spec.Definition;
            T accepted = op.IfEqual(target, zero, zero, op.IfEqual(spec.ScalarShape, zero, zero, one));
            T unary = op.IfEqual(spec.ScalarShape, op.Literal(GenericMethodSpec.SubstitutedUnary), one, zero);
            T status = op.IfEqual(spec.Valid, zero, op.Literal(Invalid),
                op.IfEqual(accepted, one, zero, op.Literal(Unsupported)));
            state[Error] = op.IfEqual(state[Error], zero, status, state[Error]);
            // Definition and substitution stay separate until the ordered
            // closure assigns the closed instance its own ordinal.
            op.Store(op.Add(row, op.Literal(Literal)), target, accepted);
            op.Store(op.Add(row, op.Literal(Arity)), op.Or(op.ShiftLeft(spec.PrimitiveArgument, 16), unary), accepted);
            T result = op.IfEqual(unary, one, spec.PrimitiveArgument, op.Literal(IntegerSignatures.I4));
            op.Store(op.Add(row, op.Literal(Storage)), result, accepted);
        }
    }

    private readonly ref struct ResolveArray<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> info, T row) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly ArrayElement<T, TOps, TSource> element = new(op, source, info, metadata);
        public void Apply(T i, scoped Span<T> state)
        {
            T field = op.Add(row, op.Literal(Literal));
            T valid = element.Int32(op.Load(field));
            state[Error] = op.IfEqual(valid, op.Literal(1), state[Error], op.Literal(Unsupported));
            op.Store(field, op.Literal(IntegerSignatures.I4), valid);
        }
    }

    private readonly ref struct Resolve<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> signature, T row, bool linked) : IRowStep<T>
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> methods = metadata, info = signature;

        private T C(uint n) => op.Literal(n);
        public void Apply(T index, scoped Span<T> state)
        {
            T zero = C(0), token = op.Load(op.Add(row, C(Literal)));
            T rid = op.And(token, C(0xffffff));
            T at = op.Add(methods[1], op.Multiply(op.Subtract(rid, C(1)), methods[3]));
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T blob = IntegerSignatures.Blob(op, image, info, at);
            T valid = op.IfEqual(op.ShiftRight(token, 24), C(6), C(1), zero);
            valid = op.IfLess(methods[2], rid, zero, op.IfEqual(rid, zero, zero, valid));
            T external = zero;
            if (linked)
            {
                external = op.IfEqual(op.ShiftRight(token, 24), C(10),
                    op.IfLess(op.Subtract(rid, C(1)), info[23], C(1), zero), zero);
                T stride = op.Add(info[24], op.Add(info[7], info[6]));
                T member = op.Add(info[22], op.Multiply(rid, stride));
                T sig = op.Subtract(member, info[6]);
                T indexBlob = op.IfEqual(info[6], C(2), read.U16(sig), read.U32(sig));
                blob = op.IfEqual(external, C(1), indexBlob, blob);
                valid = op.Or(valid, external);
            }
            var args = IntegerSignatures.List(op, image, methods, op.IfEqual(valid, zero, zero, blob), locals: false, managedCall: true);
            T error = IntegerSignatures.CheckMethod(op, read.U16(at, 6), read.U16(at, 4), args.Status);
            error = op.IfEqual(external, C(1), args.Status, error);
            error = op.IfEqual(error, C(IntegerSignatures.Unsupported), C(Unsupported), error);
            error = op.IfEqual(valid, zero, C(Unsupported), error);
            state[Error] = op.IfEqual(state[Error], zero, error, state[Error]);
            op.Store(op.Add(row, C(Arity)), args.Count, C(1));
            op.Store(op.Add(row, C(Storage)), args.Result, C(1));
            // Temporary signature cursor for validating consumed arguments.
            op.Store(op.Add(row, C(High)), args.End, C(1));
        }
    }

    // A switch has a default edge and N relative offsets from the end of
    // the whole table. Store normalized edges in the otherwise unused literal
    // fields at pc+1..pc+N. Those positions remain non-instruction bytes.
    private readonly ref struct CaseTarget<T, TOps, TSource>(TOps op, TSource source, T start, T size, T pc, T end)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T index, scoped Span<T> state)
        {
            T table = op.Add(op.Add(start, pc), op.Literal(5));
            T dest = op.Add(end, image.Gather32(table, index, op.Literal(4)));
            T stride = op.Literal(Stride), one = op.Literal(1);
            T kind = op.Load(op.Multiply(dest, stride));
            T status = op.IfEqual(kind, op.Literal(0), op.Literal(Invalid), state[Error]);
            state[Error] = op.IfLess(dest, size, status, op.Literal(Invalid));
            T slot = op.Multiply(op.Add(op.Add(pc, one), index), stride);
            op.Store(op.Add(slot, op.Literal(Literal)), op.Add(dest, one), one);
        }
    }

    // A persistent stack of type witnesses. Each producing instruction owns
    // one node (pc + 1); Parent shares the prefix left after consuming operands.
    // Block arguments retain their own identities even at joins and back edges.
    private static T Node<T, TOps>(TOps op, T id, uint field) where TOps : IIndexedWords<T>
    {
        T row = op.Multiply(op.Subtract(id, op.Literal(1)), op.Literal(Stride));
        return op.Load(op.Add(row, op.Literal(field)));
    }

    private readonly ref struct Consume<T, TOps, TSource>(TOps op, TSource source)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        public void Apply(T i, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T at = op.IfEqual(state[3], zero, op.Subtract(state[2], one), one);
            T array = op.Literal(IntegerSignatures.IntArray);
            T type = op.IfEqual(image.Read8(op.Subtract(at, one)), array, array, image.Read8(at));
            type = op.IfEqual(state[3], zero, type, state[3]);
            state[2] = op.IfEqual(type, array, op.Subtract(at, one), at);
            T actual = Node(op, state[0], ResultType);
            T expected = IntegerSignatures.Stack(op, type);
            state[1] = op.IfEqual(SameStorageStack(op, actual, expected), one, state[1], one);
            state[0] = Node(op, state[0], Parent);
        }
    }

    private static T SameStorageStack<T, TOps>(TOps op, T actual, T expected) where TOps : IWordOps<T> =>
        op.IfEqual(actual, expected, op.Literal(1), op.And(IsFloatStack(op, actual), IsFloatStack(op, expected)));

    private readonly ref struct Visit<T, TOps, TSource>(TOps op, TSource source, T maxStack, T result, T size)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private T C(uint n) => op.Literal(n);
        private T Eq(T value, uint n) => op.IfEqual(value, C(n), C(1), C(0));
        private T Field(T row, uint field) => op.Add(row, C(field));
        private T Cell(T pc, uint field) => Field(op.Multiply(pc, C(Stride)), field);

        public void Apply(T head, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T active = Eq(state[Error], 0);
            T pc = op.Load(Cell(head, Queue));
            T row = op.Multiply(pc, C(Stride));
            T kind = op.Load(row);
            state[Error] = op.IfEqual(active, one, op.Load(Field(row, Right)), state[Error]);
            active = Eq(state[Error], 0);
            T depth = op.Subtract(op.Load(Field(row, In)), one);
            T arithmetic = op.IfLess(op.Subtract(kind, C(Add)), C(6), one, zero);
            T shift = op.IfLess(op.Subtract(kind, C(ShiftLeft)), C(3), one, zero);
            T faultableBinary = FaultableBinary(op, kind);
            T convert = op.Or(Eq(kind, ConvertInteger), CheckedConversion(op, kind));
            arithmetic = op.Or(arithmetic, op.Or(shift, faultableBinary));
            T comparison = op.IfLess(op.Subtract(kind, C(Equal)), C(5), one, zero);
            T compareBranch = op.IfLess(op.Subtract(kind, C(BranchEqual)), C(10), one, zero);
            T binary = op.Or(op.Or(arithmetic, comparison), compareBranch);
            T unary = op.Or(Eq(kind, Negate), Eq(kind, Not));
            T floatConversion = op.IfLess(op.Subtract(kind, C(ConvertR4)), C(3), one, zero);
            unary = op.Or(unary, op.Or(convert, floatConversion));
            T returns = IntegerSignatures.Stack(op, result);
            T retCount = op.IfEqual(returns, zero, zero, one);
            T storage = IntegerSignatures.Stack(op, op.Load(Field(row, Storage)));
            T condition = op.Or(Eq(kind, Switch), op.Or(Eq(kind, IfFalse), Eq(kind, IfTrue)));
            T consumesOne = op.Or(op.Or(condition, unary), op.Or(op.And(Eq(kind, Return), retCount), Eq(kind, Pop)));
            consumesOne = op.Or(consumesOne, op.Or(Eq(kind, StoreArgument), Eq(kind, StoreLocal)));
            T pops = op.IfEqual(binary, one, C(2), consumesOne);
            pops = op.IfEqual(kind, C(Call), op.And(op.Load(Field(row, Arity)), C(CallArityMask)), pops);
            T allocate = Eq(kind, NewArray), length = Eq(kind, ArrayLength);
            T get = Eq(kind, LoadElement), put = Eq(kind, StoreElement);
            pops = op.IfEqual(op.Or(allocate, length), one, one, pops);
            pops = op.IfEqual(get, one, C(2), op.IfEqual(put, one, C(3), pops));
            T need = op.IfEqual(kind, C(Dup), one, pops);
            T top = op.Load(Field(row, Top));
            T right = Node(op, top, ResultType);
            T below = Node(op, top, Parent);
            T left = Node(op, below, ResultType);
            T floatInput = IsFloatStack(op, right), floatLeft = IsFloatStack(op, left);
            T bothFloat = op.And(floatInput, floatLeft);
            T floatMath = FloatArithmeticOp(op, kind);
            T singleMath = op.And(Eq(left, SingleStack), Eq(right, SingleStack));
            // ECMA-335 III.2/4/5: i32 and native int may mix for arithmetic,
            // bitwise operations and comparisons. Arithmetic keeps native width.
            T mixedNative = op.Or(op.And(Eq(left, 1), Eq(right, 4)), op.And(Eq(left, 4), Eq(right, 1)));
            T produced = op.Or(Eq(kind, Constant), comparison);
            produced = op.IfEqual(kind, C(Constant64), C(2), produced);
            T numericResult = op.IfEqual(op.And(mixedNative, Eq(shift, 0)), one, C(4), left);
            numericResult = op.IfEqual(bothFloat, one, op.IfEqual(singleMath, one, C(SingleStack), C(FloatStack)), numericResult);
            produced = op.IfEqual(arithmetic, one, numericResult, produced);
            produced = op.IfEqual(op.Or(unary, Eq(kind, Dup)), one, right, produced);
            T typed = op.Or(op.Or(Eq(kind, LoadArgument), Eq(kind, LoadLocal)),
                op.Or(convert, Eq(kind, Call)));
            produced = op.IfEqual(typed, one, storage, produced);
            T floatConstant = op.Or(Eq(kind, ConstantR4), Eq(kind, ConstantR8));
            T roundedSingle = op.Or(Eq(kind, ConstantR4), Eq(kind, ConvertR4));
            produced = op.IfEqual(op.Or(floatConversion, floatConstant), one,
                op.IfEqual(roundedSingle, one, C(SingleStack), C(FloatStack)), produced);
            // Stack kinds 3 and 4 are a managed int[] reference and a native integer.
            produced = op.IfEqual(op.Or(allocate, Eq(kind, Null)), one, C(3), produced);
            produced = op.IfEqual(length, one, C(4), op.IfEqual(get, one, one, produced));
            T produces = op.IfEqual(produced, zero, zero, one);
            T remaining = op.Subtract(depth, pops);
            T leave = Eq(kind, Leave);
            T after = op.IfEqual(leave, one, zero, op.Add(remaining, produces));
            T bad = op.IfLess(depth, need, one, zero);
            bad = op.IfLess(maxStack, after, one, bad);
            bad = op.IfEqual(kind, C(Return), op.IfEqual(depth, retCount, bad, one), bad);
            bad = op.IfEqual(kind, C(EndFinally), op.IfEqual(depth, zero, bad, one), bad);
            T same = op.IfEqual(left, right, one, zero);
            T compatible = op.IfEqual(shift, one, op.Or(Eq(right, 1), Eq(right, 4)),
                op.Or(bothFloat, op.Or(same, mixedNative)));
            bad = op.IfEqual(compatible, one, bad, op.Or(binary, bad));
            bad = op.IfEqual(right, one, bad, op.Or(Eq(kind, Switch), bad));
            T third = Node(op, Node(op, below, Parent), ResultType);
            bad = op.IfEqual(right, one, bad, op.Or(bad, put));
            T loadIndex = op.Or(Eq(right, 1), Eq(right, 4));
            bad = op.IfEqual(loadIndex, one, bad, op.Or(bad, op.Or(allocate, get)));
            bad = op.IfEqual(right, C(3), bad, op.Or(bad, length));
            bad = op.IfEqual(left, C(3), bad, op.Or(bad, get));
            T storeIndex = op.Or(Eq(left, 1), Eq(left, 4));
            bad = op.IfEqual(op.And(Eq(third, 3), storeIndex), one, bad, op.Or(bad, put));
            // Only equality and inequality may compare references. Native
            // integers remain a distinct numeric stack kind until lowering.
            T equality = op.Or(Eq(kind, Equal), op.Or(Eq(kind, BranchEqual), Eq(kind, BranchNe)));
            T numeric = op.Or(arithmetic, op.And(op.Or(comparison, compareBranch), Eq(equality, 0)));
            T floatNumeric = op.And(bothFloat, op.Or(floatMath, op.Or(comparison, compareBranch)));
            T numericLeft = op.Or(op.IfLess(left, C(3), one, zero), op.Or(Eq(left, 4), floatNumeric));
            bad = op.IfEqual(numericLeft, one, bad, op.Or(bad, numeric));
            bad = op.IfEqual(right, C(3), op.Or(bad, unary), bad);
            T allowedFloatUnary = op.Or(CheckedConversion(op, kind),
                op.Or(Eq(kind, Negate), op.Or(Eq(kind, ConvertR4), Eq(kind, ConvertR8))));
            bad = op.Or(bad, op.And(floatInput, op.And(unary, Eq(allowedFloatUnary, 0))));
            bad = op.Or(bad, op.And(floatInput, condition));
            T store = op.Or(Eq(kind, StoreLocal), Eq(kind, StoreArgument));
            T sameStorage = SameStorageStack(op, right, storage);
            bad = op.IfEqual(sameStorage, one, bad, op.Or(bad, op.Or(store, Eq(kind, Return))));
            State<T> consumed = default;
            T prefix = op.IfEqual(pops, zero, top, op.IfEqual(binary, one, Node(op, below, Parent), below));
            prefix = op.IfEqual(get, one, Node(op, below, Parent), prefix);
            prefix = op.IfEqual(put, one, Node(op, Node(op, below, Parent), Parent), prefix);
            consumed[0] = op.IfEqual(kind, C(Call), top, prefix);
            consumed[1] = consumed[2] = consumed[3] = zero;
            consumed[2] = op.Load(Field(row, High));
            consumed[3] = op.ShiftRight(op.And(op.Load(Field(row, Arity)), C(CallSubstitutionMask)), 16);
            T validate = op.And(Eq(kind, Call), Eq(bad, 0));
            op.Fold(op.IfEqual(validate, one, pops, zero), consumed,
                new Consume<T, TOps, TSource>(op, image));
            bad = op.Or(bad, consumed[1]);
            // Basic data flow is independent of the substitution. Numeric,
            // indirect and conditional uses require an operation proven for
            // that substitution instead of assuming the first caller's type.
            T symbolicRight = op.And(Eq(Eq(need, 0), 0), Eq(right, IntegerSignatures.GenericStackType));
            T symbolicLeft = op.And(op.Or(binary, op.Or(get, put)), Eq(left, IntegerSignatures.GenericStackType));
            T symbolicThird = op.And(put, Eq(third, IntegerSignatures.GenericStackType));
            T symbolicUse = op.Or(symbolicRight, op.Or(symbolicLeft, symbolicThird));
            T symbolicFlow = op.Or(op.Or(Eq(kind, Dup), Eq(kind, Pop)),
                op.Or(store, op.Or(Eq(kind, Return), Eq(kind, Call))));
            T unsupportedSymbolic = op.And(symbolicUse, Eq(symbolicFlow, 0));
            T deferred = op.And(active, op.Or(unsupportedSymbolic, op.Or(Eq(kind, DeferredNumeric), Eq(kind, Throw))));
            state[Error] = op.IfEqual(op.And(active, bad), one, C(Invalid), state[Error]);
            state[Error] = op.IfEqual(deferred, one, C(Unsupported), state[Error]);
            T live = op.And(active, op.And(Eq(bad, 0), Eq(deferred, 0)));
            T lhs = op.IfEqual(need, zero, zero, op.Subtract(depth, binary));
            // Calls consume the inclusive SSA operand range Left..Right in argument order.
            T range = op.IfEqual(pops, zero, zero, op.Or(Eq(kind, Call), op.Or(get, put)));
            lhs = op.IfEqual(range, one, op.Add(remaining, one), lhs);
            op.Store(Field(row, Left), lhs, live);
            op.Store(Field(row, Right), op.IfEqual(op.Or(binary, range), one, depth, zero), live);
            op.Store(Field(row, Out), op.Add(after, one), live);
            op.Store(Field(row, ResultType), produced, live);
            op.Store(Field(row, Parent), consumed[0], op.And(live, produces));
            T output = op.IfEqual(leave, one, zero, op.IfEqual(produces, one, op.Add(pc, one), consumed[0]));
            var edges = new Edges<T, TOps>(op, pc, op.Add(after, one), output, live);
            edges.Connect(op.Load(Field(row, First)), state);
            edges.Connect(op.Load(Field(row, Second)), state);
            T cases = op.IfEqual(op.And(live, Eq(kind, Switch)), one, op.Load(Field(row, Literal)), zero);
            op.Fold(cases, state, edges);
            // Only EndFinally has a continuation list; the normal SSA stack
            // is empty along every resumed edge, just as on its direct edge.
            T headRoute = op.IfEqual(op.And(live, Eq(kind, EndFinally)), one, op.Load(Field(row, Literal)), zero);
            RouteState<T> route = default;
            for (int field = 0; field < 4; field++) route[field] = state[field];
            route[4] = headRoute;
            route[6] = op.Load(Field(row, FinallyResumeSelector));
            route[5] = op.IfEqual(headRoute, zero, zero, size);
            op.Fold(route[5], route, new FinallyTransfers<T, TOps>(op, edges), 5);
            for (int field = 0; field < 4; field++) state[field] = route[field];
        }
    }

    private readonly struct FinallyTransfers<T, TOps>(TOps op, Edges<T, TOps> edges) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            var (target, next) = FinallyContinuation(op, op.Literal(0), state[4], state[6]);
            edges.Connect(target, state);
            state[4] = next;
            state[5] = op.IfEqual(next, op.Literal(0), op.Literal(0), state[5]);
        }
    }

    private readonly struct Match<T, TOps>(TOps op) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T left = Node(op, state[0], ResultType), right = Node(op, state[1], ResultType);
            T zero = op.Literal(0), invalid = op.Literal(Invalid);
            // A precision-changing F merge needs a data-flow join, not
            // whichever predecessor was visited first. Defer that case.
            T floatJoin = op.And(IsFloatStack(op, left), IsFloatStack(op, right));
            state[2] = op.IfEqual(left, right, state[2],
                op.IfEqual(floatJoin, zero, invalid,
                    op.IfEqual(state[2], zero, op.Literal(Unsupported), state[2])));
            state[0] = Node(op, state[0], Parent);
            state[1] = Node(op, state[1], Parent);
        }
    }

    private readonly struct Edges<T, TOps>(TOps op, T pc, T tag, T output, T live) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T Cell(T offset, uint field) =>
            op.Add(op.Multiply(offset, op.Literal(Stride)), op.Literal(field));

        public void Apply(T index, scoped Span<T> state) =>
            Connect(op.Load(Cell(op.Add(op.Add(pc, op.Literal(1)), index), Literal)), state);

        internal void Connect(T edge, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T follow = op.IfEqual(edge, zero, zero, live);
            T dest = op.Subtract(edge, one);
            T input = Cell(dest, In);
            T previous = op.Load(input);
            T fresh = op.IfEqual(previous, zero, follow, zero);
            T mismatch = op.IfEqual(previous, zero, zero,
                op.IfEqual(previous, tag, zero, op.Multiply(follow, op.Literal(Invalid))));
            State<T> check = default;
            check[0] = op.Load(Cell(dest, Top));
            check[1] = output;
            check[2] = mismatch;
            check[3] = zero;
            T joined = op.IfEqual(previous, tag, follow, zero);
            T compare = op.IfEqual(check[0], output, zero, joined);
            op.Fold(op.IfEqual(compare, one, op.Subtract(tag, one), zero), check, new Match<T, TOps>(op));
            op.Store(Cell(dest, Top), output, fresh);
            state[Error] = op.IfEqual(check[2], zero, state[Error], check[2]);
            op.Store(input, tag, fresh);
            op.Store(Cell(state[Cursor], Queue), dest, fresh);
            state[Cursor] = op.Add(state[Cursor], fresh);
            state[Count] = op.Add(state[Count], follow);
        }
    }
}
