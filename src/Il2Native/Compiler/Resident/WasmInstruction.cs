using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// Execute straight-line successors by falling through. Nonlinear edges update
// the program counter and branch back to the enclosing dispatch loop.
internal readonly struct WasmInstruction<T, TOps>(TOps op, TOps src, T row, T ip, T pc,
    T method, T helpers, T managed, T faults, T resumes, bool wide) : IRowStep<T>
    where TOps : IQueueWords<T>
{
    private T C(uint n) => op.Literal(n);
    private T Field(uint n) => src.Load(op.Add(row, C(n)));
    private T Eq(T a, uint n) => op.IfEqual(a, C(n), C(1), C(0));
    private T Range(T a, uint start, uint length) => op.IfLess(op.Subtract(a, C(start)), C(length), C(1), C(0));

    public void Apply(T index, scoped Span<T> state)
    {
        var w = new WasmWriter<T, TOps>(op, state[0]);
        T zero = C(0), one = C(1), kind = Field(RegisterPlan.Kind);
        T left = Field(RegisterPlan.Left), right = Field(RegisterPlan.Right);
        T literal = Field(RegisterPlan.Immediate), storage = Field(RegisterPlan.Storage);
        T result = Field(RegisterPlan.Result);
        T call = Eq(kind, Call), ret = Eq(kind, Return);
        T load = op.Or(Eq(kind, LoadArgument), Eq(kind, LoadLocal));
        T store = op.Or(Eq(kind, StoreArgument), Eq(kind, StoreLocal));
        T floatStorage = IntegerSignatures.IsFloat(op, storage);
        T floatStore = op.And(op.Or(store, ret), floatStorage);
        T floatArgument = op.And(Eq(kind, LoadArgument), floatStorage);
        T singleStorage = Eq(storage, IntegerSignatures.R4);
        T branch = Range(kind, BranchEqual, 10), comparison = Range(kind, Equal, 5);
        T cond = Range(kind, IfFalse, 2), table = Eq(kind, Switch);
        T arithmetic = Range(kind, Add, 6), unary = Range(kind, Negate, 2);
        T checkedConversion = CheckedConversion(op, kind);
        T shift = Range(kind, ShiftLeft, 3), convert = op.Or(Eq(kind, ConvertInteger), checkedConversion);
        T flags = op.IfEqual(checkedConversion, one, Field(RegisterPlan.ConversionFlags), zero);
        T checkedBinary = op.Or(CheckedSum(op, kind), CheckedProduct(op, kind));
        T input = op.IfEqual(op.Or(checkedConversion, checkedBinary), one, zero, Field(RegisterPlan.Input));
        T floatInput = IsFloatStack(op, input);
        T floatMath = op.And(IsFloatStack(op, result), FloatArithmeticOp(op, kind));
        T singleMath = op.And(floatMath, Eq(result, SingleStack));
        T floatCompare = op.And(floatInput, op.Or(branch, comparison));
        T floatNegate = op.And(floatInput, Eq(kind, Negate));
        T integerUnary = op.And(unary, Eq(floatNegate, 0));
        T floatConversion = Range(kind, ConvertR4, 3);
        T input32 = wide ? Eq(input, 1) : op.Or(Eq(input, 1), Eq(input, 4));

        T narrowResult = wide ? Eq(result, 1) : op.Or(Eq(result, 1), Eq(result, 4));
        T shortShift = op.And(shift, narrowResult);
        T division = op.And(Division(op, kind), Eq(FloatDivision(op, kind, result), 0));
        T checkedSum = CheckedSum(op, kind);
        T checkedProduct = CheckedProduct(op, kind);
        T faultableBinary = op.Or(division, op.Or(checkedSum, checkedProduct));
        T integerFault = op.Or(faultableBinary, checkedConversion);
        T coercions = op.IfEqual(checkedBinary, one, Field(RegisterPlan.OverflowCoercions), zero);
        T predicate = op.IfEqual(checkedBinary, one, Field(RegisterPlan.OverflowPredicate), zero);
        T checkedNarrow = Eq(op.And(coercions, C(ArithmeticChecks.Narrow)), ArithmeticChecks.Narrow);
        T widenLeft = Eq(op.And(coercions, C(ArithmeticChecks.WidenLeft)), ArithmeticChecks.WidenLeft);
        T widenRight = Eq(op.And(coercions, C(ArithmeticChecks.WidenRight)), ArithmeticChecks.WidenRight);
        T binary = op.Or(op.Or(branch, comparison), op.Or(arithmetic, op.Or(shift, faultableBinary)));
        T nothing = Eq(storage, IntegerSignatures.Void);
        T hasLeft = op.Or(binary, op.Or(op.Or(cond, unary), op.Or(store, op.Or(op.Or(convert, floatConversion), Eq(kind, Dup)))));
        hasLeft = op.Or(hasLeft, op.And(ret, Eq(nothing, 0)));

        w.Index(one, 0x20, ip); w.Pc(one, pc); w.B(0x46);
        w.B(0x04); w.B(0x40);
        T first = Field(RegisterPlan.First);
        w.Pc(Eq(ret, 0), first);
        w.Index(Eq(ret, 0), 0x21, ip);
        T resumeLocal = op.Add(ip, one), markLocal = op.Add(resumeLocal, resumes);
        T hasResume = Eq(Eq(resumes, 0), 0);
        T routed = op.And(hasResume, Eq(Eq(literal, 0), 0));
        T saveResume = op.And(routed, Eq(kind, Leave));
        T useResume = op.And(routed, Eq(kind, EndFinally));
        T nextInner = Field(RegisterPlan.High);
        T saveInner = op.And(Eq(resumes, 2), op.And(Eq(kind, Leave), Eq(Eq(nextInner, 0), 0)));
        w.Pc(saveResume, op.Subtract(literal, one));
        w.Index(saveResume, 0x21, resumeLocal);
        w.Pc(saveInner, op.Subtract(nextInner, one));
        w.Index(saveInner, 0x21, op.Add(resumeLocal, one));
        w.Index(useResume, 0x20, op.Add(resumeLocal, nextInner));
        w.Index(useResume, 0x21, ip);

        T array = Range(kind, NewArray, 4);
        T action = op.IfEqual(op.And(managed, op.Or(op.Or(call, array), op.Or(ret, integerFault))),
            one, Field(RegisterPlan.RegionActions), zero);
        T release = Eq(op.And(action, C(RegisterPlan.RestoreOnFault)), RegisterPlan.RestoreOnFault);
        state[0] = w.Position;
        op.Fold(division, state, new BinaryGuards(this, left, right, release, markLocal));
        w.Position = state[0];
        T add = Range(predicate, ArithmeticChecks.SignedAdd, 2);
        T sumOpcode = op.IfEqual(add, one, C(0x7c), C(0x7d));
        state[0] = w.Position;
        op.Fold(checkedSum, state, new OverflowGuards(this, predicate, checkedNarrow, left, right,
            widenLeft, widenRight, release, markLocal, false));
        op.Fold(checkedProduct, state, new OverflowGuards(this, predicate, checkedNarrow, left, right,
            widenLeft, widenRight, release, markLocal, true));
        w.Position = state[0];
        T checkedFloat = Eq(op.And(flags, C(ArithmeticChecks.Floating)), ArithmeticChecks.Floating);
        T unsignedTarget = Eq(op.And(flags, C(ArithmeticChecks.UnsignedResult)), ArithmeticChecks.UnsignedResult);
        T extendInput = Eq(op.And(flags, C(ArithmeticChecks.ZeroExtend32)), ArithmeticChecks.ZeroExtend32);
        state[0] = w.Position;
        op.Fold(checkedConversion, state, new ConversionGuards(this, flags, checkedFloat, extendInput, left, release, markLocal));
        w.Position = state[0];

        w.Optional(Eq(kind, Null), 0x42, 0);
        T small = Eq(kind, Constant);
        T hi = op.IfEqual(small, one, op.Subtract(zero, op.ShiftRight(literal, 31)), Field(RegisterPlan.High));
        T r4 = Eq(kind, ConstantR4);
        w.Integer(op.Or(op.Or(small, Eq(kind, Constant64)), Eq(kind, ConstantR8)), literal, hi);
        w.Integer(r4, literal, zero);
        w.Optional(r4, 0xa7, 0xbe, 0xbb, 0xbd); // i32 bits -> f32 -> f64 bits
        // Negation is 0-x, complement is -1 xor x.
        w.When(integerUnary, 0x42);
        w.Byte(op.IfEqual(kind, C(Negate), zero, C(127)), integerUnary);
        // The private ABI carries float bits in i64 slots. Normalize a
        // typed argument at use; its address is not exposed by this subset.
        w.Index(op.And(load, Eq(floatArgument, 0)), 0x20, literal);
        T regularOperands = Eq(op.Or(floatStore, floatMath), 0);
        LoadInteger(ref w, op.And(hasLeft, regularOperands), left, widenLeft);
        w.When(op.Or(floatNegate, floatCompare), 0xbf);
        T narrowBinary = op.Or(shortShift, op.And(division, narrowResult));
        w.When(narrowBinary, 0xa7);
        LoadInteger(ref w, op.And(binary, regularOperands), right, widenRight);
        w.When(floatCompare, 0xbf);
        w.When(narrowBinary, 0xa7);

        T math = op.Add(C(0x7c), op.Subtract(kind, C(Add)));
        math = op.IfEqual(Range(kind, And, 3), one, op.Add(C(0x83), op.Subtract(kind, C(And))), math);
        w.Byte(math, op.And(arithmetic, Eq(floatMath, 0)));
        state[0] = w.Position;
        op.Fold(floatMath, state, new FloatArithmetic(op, kind, left, right, singleMath));
        w.Position = state[0];
        w.Byte(sumOpcode, checkedSum);
        w.When(checkedProduct, 0x7e);
        w.Byte(op.IfEqual(kind, C(Negate), C(0x7d), C(0x85)), integerUnary);
        w.Optional(floatNegate, 0x9a, 0xbd);
        EmitFloatConversion(ref w, floatConversion, kind, floatInput, input32);
        w.When(checkedFloat, 0xbf);
        w.Byte(op.Add(C(0xb0), unsignedTarget), checkedFloat); // i64.trunc_f64_s/u, range already proved
        w.Byte(op.Add(op.IfEqual(shortShift, one, C(0x74), C(0x86)), op.Subtract(kind, C(ShiftLeft))), shift);
        w.Byte(op.Add(op.IfEqual(narrowResult, one, C(0x6d), C(0x7f)), op.Subtract(kind, C(Divide))), division);
        w.When(narrowBinary, 0xac);

        T compare = C(0x51);
        foreach (var (id, opcode) in Comparisons)
            compare = op.IfEqual(kind, C(id), C(opcode), compare);
        w.Byte(compare, op.And(op.Or(branch, comparison), Eq(floatCompare, 0)));
        EmitFloatCompare(ref w, kind, floatCompare);
        w.When(comparison, 0xad);
        w.When(cond, 0x50);
        w.When(Eq(kind, IfTrue), 0x45);
        T conditional = op.Or(branch, cond);
        w.When(conditional, 0x04); w.When(conditional, 0x40);
        w.Pc(conditional, Field(RegisterPlan.Second));
        w.Index(conditional, 0x21, ip);
        w.When(conditional, 0x0b);

        state[0] = w.Position;
        op.Fold(op.IfEqual(table, one, literal, zero), state, new Case(op, src, row, ip, left));
        op.Fold(op.IfEqual(call, one, Field(RegisterPlan.Arity), zero), state, new Argument(op, left));
        w.Position = state[0];
        // Reclaim at the next operation that can observe storage pressure.
        // Scalar arrays have no finalizers. Calls need the high-water mark;
        // allocations may also reuse a gap below a surviving alias.
        T allocate = Eq(kind, NewArray);
        T boundary = op.Or(call, allocate);
        T place = op.And(boundary, Eq(op.And(action, C(RegisterPlan.RewindBefore)), RegisterPlan.RewindBefore));
        Restore(ref w, place, markLocal);
        T roots = op.IfEqual(place, one, Field(RegisterPlan.High), zero);
        T search = op.And(allocate, op.IfEqual(roots, zero, zero, one));
        w.Optional(search, 0x03, 0x40);
        Protection<T> pending = default;
        pending[0] = w.Position;
        pending[1] = roots;
        op.Fold(op.PopCount(roots), pending,
            new Protect(op, allocate, left, op.Add(helpers, one), markLocal));
        w.Position = pending[0];
        w.When(search, 0x0b);
        w.Index(call, 0x10, literal);
        w.When(op.And(call, nothing), 0x1a);

        T element = Range(kind, LoadElement, 2);
        w.Index(array, 0x20, left);
        w.Index(element, 0x20, op.Add(left, one));
        w.Index(Eq(kind, StoreElement), 0x20, right);
        T helper = op.Add(helpers, op.Subtract(kind, C(NewArray)));
        w.Index(array, 0x10, helper);

        // The originating operation records its location. Callers preserve
        // that site and release their own region before propagating the fault.
        T check = op.Or(array, op.And(call, faults));
        w.Optional(check, 0x23, WasmArrays.Fault, 0x04, 0x40);
        w.Pc(array, method);
        w.Optional(array, 0x24, WasmArrays.Method);
        w.Pc(array, pc);
        w.Optional(array, 0x24, WasmArrays.Offset);
        Restore(ref w, op.And(check, Eq(op.And(action, C(RegisterPlan.RestoreOnFault)), RegisterPlan.RestoreOnFault)), markLocal);
        w.Optional(check, 0x42, 0, 0x0f, 0x0b);

        // CLI small integers truncate at a storage boundary, then extend on
        // load. Native integers stay distinct in the IR; their physical
        // width is selected here, alongside the module's memory width.
        T zeroExtend = Eq(storage, IntegerSignatures.U8);
        if (wide) zeroExtend = op.Or(zeroExtend, Eq(storage, IntegerSignatures.NativeUInt));
        T unsigned = op.Or(extendInput, op.And(input32, op.And(Eq(kind, ConvertInteger), zeroExtend)));
        w.When(unsigned, 0xa7); w.When(unsigned, 0xad);
        T narrow = Range(storage, IntegerSignatures.Boolean, 6);
        T bits8 = op.Or(Eq(storage, IntegerSignatures.Boolean), Range(storage, IntegerSignatures.I1, 2));
        T distance = op.IfEqual(bits8, one, C(56), C(48));
        T signed = op.Or(Eq(storage, IntegerSignatures.I1), Eq(storage, IntegerSignatures.I2));
        w.When(narrow, 0x42); w.Byte(distance, narrow); w.When(narrow, 0x86);
        w.When(narrow, 0x42); w.Byte(distance, narrow);
        w.Byte(op.IfEqual(signed, one, C(0x87), C(0x88)), narrow);
        w.When(narrowResult, 0xa7); w.When(narrowResult, 0xac);
        T floatSlot = op.IfEqual(floatArgument, one, literal, left);
        EmitFloatStore(ref w, op.Or(floatStore, floatArgument), singleStorage, floatSlot);
        w.Index(store, 0x21, literal);
        w.Index(op.IfEqual(result, zero, zero, one), 0x21, Field(RegisterPlan.Destination));
        T empty = op.And(ret, nothing);
        w.When(empty, 0x42); w.When(empty, 0);
        Restore(ref w, Eq(op.And(action, C(RegisterPlan.RestoreOnReturn)), RegisterPlan.RestoreOnReturn), markLocal);
        // A returned owner outlives this invocation. Publish its extent
        // above the restored mark for callers with conservative frames.
        // A null or an alias below the mark needs no cursor adjustment.
        T carry = Eq(op.And(action, C(RegisterPlan.CarryReturn)), RegisterPlan.CarryReturn);
        var returned = new Protect(op, zero, zero, op.Add(helpers, one), markLocal);
        returned.Emit(ref w, left, carry);
        w.When(ret, 0x0f);
        // Leave and endfinally have explicit, verified continuation edges.
        T unwind = op.Or(Eq(kind, Leave), Eq(kind, EndFinally));
        T restart = op.Or(op.Or(Eq(kind, Jump), unwind), op.Or(conditional, table));
        w.When(restart, 0x0c); w.When(restart, 1);
        w.B(0x0b);
        state[0] = w.Position;
    }

    // The plan determines the exact registers to protect. Incoming borrows
    // are below the mark. For an allocation, restart after each collision:
    // the cursor strictly increases, so each interval can block at most once.
    [InlineArray(2)]
    private struct Protection<TWord> { private TWord first; }

    private readonly struct Protect(TOps op, T allocate, T length, T helper, T mark) : IRowStep<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T active = op.Literal(1);
            T below = op.Subtract(state[1], active);
            T slot = op.PopCount(op.Subtract(below, op.And(below, state[1])));
            state[1] = op.And(below, state[1]);
            var w = new WasmWriter<T, TOps>(op, state[0]);
            Emit(ref w, slot, active);
            state[0] = w.Position;
        }

        internal void Emit(ref WasmWriter<T, TOps> w, T slot, T active)
        {
            T search = op.And(allocate, active);
            w.Index(active, 0x20, slot);
            w.Index(active, 0x20, mark);
            w.Optional(active, 0x5a, 0x04, 0x40); // unsigned base >= invocation mark
            End(ref w, slot, active);
            w.Optional(active, 0x23, WasmArrays.Top, 0x56); // end > cursor
            w.Optional(search, 0x23, WasmArrays.Top);
            w.Index(search, 0x20, length);
            w.Optional(search, 0x42, 1, 0x7c, 0x42, 2, 0x86, 0x7c);
            w.Index(search, 0x20, slot);
            w.Optional(search, 0x56, 0x71); // requested end > base
            w.Optional(active, 0x04, 0x40);
            End(ref w, slot, active);
            w.Optional(active, 0x24, WasmArrays.Top);
            w.Optional(search, 0x0c, 2);
            w.Optional(active, 0x0b, 0x0b);
        }

        private void End(ref WasmWriter<T, TOps> w, T slot, T active)
        {
            w.Index(active, 0x20, slot);
            w.Index(active, 0x20, slot);
            w.Index(active, 0x10, helper);
            w.Optional(active, 0x42, 1, 0x7c, 0x42, 2, 0x86, 0x7c);
        }
    }

    private readonly struct FloatArithmetic(TOps op, T kind, T left, T right, T single) : IRowStep<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T one = op.Literal(1);
            var w = new WasmWriter<T, TOps>(op, state[0]);
            w.Index(one, 0x20, left); w.B(0xbf); w.When(single, 0xb6);
            w.Index(one, 0x20, right); w.B(0xbf); w.When(single, 0xb6);
            T first = op.IfEqual(single, one, op.Literal(0x92), op.Literal(0xa0));
            T offset = op.IfEqual(kind, op.Literal(Divide), op.Literal(3), op.Subtract(kind, op.Literal(Add)));
            w.Byte(op.Add(first, offset), one);
            w.When(single, 0xbb);
            w.B(0xbd);
            state[0] = w.Position;
        }
    }

    // Transient F values and typed local slots use i64 bit carriers.
    // Narrow and canonicalize at the local storage boundary, not on dup,
    // branch transfer, or unrelated integer operations.
    private void EmitFloatStore(ref WasmWriter<T, TOps> w, T enabled, T single, T slot)
    {
        w.Index(enabled, 0x20, slot);
        w.Integer(enabled, C(uint.MaxValue), C(0x7fffffff));
        w.When(enabled, 0x83); // discard sign
        w.Integer(enabled, C(0), C(0x7ff00000));
        w.Optional(enabled, 0x56, 0x04, 0x7e); // magnitude > infinity: NaN
        w.Integer(enabled, C(0), C(0x7ff80000)); // positive quiet NaN, in the widened carrier
        w.When(enabled, 0x05);
        w.Index(enabled, 0x20, slot);
        w.Optional(op.And(enabled, single), 0xbf, 0xb6, 0xbb, 0xbd); // f64 -> f32 -> carrier
        w.When(enabled, 0x0b);
    }

    private void EmitFloatConversion(ref WasmWriter<T, TOps> w, T enabled, T kind, T fromFloat, T input32)
    {
        T r4 = Eq(kind, ConvertR4);
        T unsigned = Eq(kind, ConvertRUn);
        T fromInteger = op.And(enabled, Eq(fromFloat, 0));
        T narrow = op.And(fromInteger, input32);
        T round = op.And(enabled, op.And(fromFloat, r4));
        w.When(narrow, 0xa7);
        T f32 = op.IfEqual(input32, C(1), C(0xb2), C(0xb4));
        T f64 = op.Add(op.IfEqual(input32, C(1), C(0xb7), C(0xb9)), unsigned);
        w.Byte(op.IfEqual(r4, C(1), f32, f64), fromInteger);
        w.Optional(round, 0xbf, 0xb6);
        w.When(op.And(enabled, r4), 0xbb);
        w.When(op.Or(fromInteger, round), 0xbd);
    }

    private void EmitFloatCompare(ref WasmWriter<T, TOps> w, T kind, T enabled)
    {
        T opcode = C(0x61), inverted = C(0);
        foreach (var (id, code, invert) in FloatComparisons)
        {
            T match = Eq(kind, id);
            opcode = op.IfEqual(match, C(1), C(code), opcode);
            inverted = op.IfEqual(match, C(1), C(invert), inverted);
        }
        w.Byte(opcode, enabled);
        w.When(op.And(enabled, inverted), 0x45);
    }

    private static readonly (uint Id, uint Opcode, uint Invert)[] FloatComparisons =
    [
        (BranchNe, 0x62, 0), (BranchGe, 0x66, 0), (BranchGt, 0x64, 0),
        (BranchLe, 0x65, 0), (BranchLt, 0x63, 0), (BranchGeUn, 0x63, 1),
        (BranchGtUn, 0x65, 1), (BranchLeUn, 0x64, 1), (BranchLtUn, 0x66, 1),
        (Greater, 0x64, 0), (GreaterUn, 0x65, 1), (Less, 0x63, 0), (LessUn, 0x66, 1)
    ];

    private readonly struct BinaryGuards(WasmInstruction<T, TOps> instruction, T left, T right, T release, T mark)
        : IRowStep<T>
    {
        public void Apply(T index, scoped Span<T> state) =>
            state[0] = instruction.EmitBinaryGuards(state[0], left, right, release, mark);
    }

    private T EmitBinaryGuards(T cursor, T left, T right, T release, T mark)
    {
        var w = new WasmWriter<T, TOps>(op, cursor);
        T kinds = Field(RegisterPlan.FaultKinds);
        T fault = op.And(kinds, C(3));
        T enabled = Eq(Eq(fault, 0), 0);
        w.Index(enabled, 0x20, right);
        w.When(enabled, 0x50);
        EncodeFault(ref w, enabled, TransportFault(fault), release, mark);

        fault = op.ShiftRight(kinds, 2);
        enabled = Eq(Eq(fault, 0), 0);
        w.Index(enabled, 0x20, left);
        w.Integer(enabled, Field(RegisterPlan.PairLeftLow), Field(RegisterPlan.PairLeftHigh));
        w.When(enabled, 0x51);
        w.Index(enabled, 0x20, right);
        T rhs = Field(RegisterPlan.PairRight);
        // A target peephole for the common -1 constant, not a trap rule.
        T shortConst = Eq(rhs, uint.MaxValue);
        w.Optional(op.And(enabled, shortConst), 0x42, 0x7f);
        w.Integer(op.And(enabled, Eq(shortConst, 0)), rhs, op.Subtract(C(0), op.ShiftRight(rhs, 31)));
        w.Optional(enabled, 0x51, 0x71);
        EncodeFault(ref w, enabled, TransportFault(fault), release, mark);
        return w.Position;
    }

    private T TransportFault(T fault) => op.IfEqual(fault, C(ArithmeticChecks.DivideByZero),
        C(WasmArrays.DivideByZero), C(WasmArrays.Overflow));

    private void LoadInteger(ref WasmWriter<T, TOps> w, T enabled, T slot, T widen)
    {
        w.Index(enabled, 0x20, slot);
        w.Optional(op.And(enabled, widen), 0xa7, 0xad);
    }

    private readonly struct OverflowGuards(WasmInstruction<T, TOps> instruction, T predicate, T narrow, T left, T right,
        T widenLeft, T widenRight, T release, T mark, bool product) : IRowStep<T>
    {
        public void Apply(T index, scoped Span<T> state) =>
            state[0] = instruction.EmitOverflowGuard(state[0], predicate, narrow, left, right,
                widenLeft, widenRight, release, mark, product);
    }

    private T EmitOverflowGuard(T cursor, T predicate, T narrow, T left, T right,
        T widenLeft, T widenRight, T release, T mark, bool product)
    {
        var w = new WasmWriter<T, TOps>(op, cursor);
        if (product)
            EmitProductGuard(ref w, predicate, narrow, left, right, widenLeft, widenRight, release, mark);
        else
            EmitSumGuard(ref w, predicate, narrow, left, right, widenLeft, widenRight, release, mark);
        return w.Position;
    }

    private void EmitSumGuard(ref WasmWriter<T, TOps> w, T predicate,
        T narrow, T left, T right, T widenLeft, T widenRight, T release, T mark)
    {
        T enabled = C(1), add = Range(predicate, ArithmeticChecks.SignedAdd, 2);
        T opcode = op.IfEqual(add, enabled, C(0x7c), C(0x7d));
        T unsigned = op.Or(Eq(predicate, ArithmeticChecks.UnsignedAdd), Eq(predicate, ArithmeticChecks.UnsignedSubtract));
        T signed = op.And(enabled, Eq(unsigned, 0));
        T unsignedAdd = op.And(unsigned, add), unsignedSub = op.And(unsigned, Eq(add, 0));
        T computed = op.Or(signed, unsignedAdd);
        T narrowResult = op.And(computed, narrow);

        // Signed: the result differs in sign from a, and the operands had
        // equal signs for addition (different signs for subtraction).
        w.Index(signed, 0x20, left);
        LoadInteger(ref w, computed, left, widenLeft); LoadInteger(ref w, computed, right, widenRight);
        w.Byte(opcode, computed);
        w.Optional(narrowResult, 0xa7, 0xac);
        w.When(signed, 0x85); // a xor r
        w.Index(signed, 0x20, left); w.Index(signed, 0x20, right);
        w.When(signed, 0x85); // a xor b
        w.Optional(op.And(signed, add), 0x42, 0x7f, 0x85);
        w.Optional(signed, 0x83, 0x42, 0, 0x53); // sign bit set

        // Unsigned: addition wrapped if r < a; subtraction underflows if
        // a < b. Sign-extended i32 values preserve their unsigned order.
        LoadInteger(ref w, unsignedAdd, left, widenLeft);
        LoadInteger(ref w, unsignedSub, left, widenLeft); LoadInteger(ref w, unsignedSub, right, widenRight);
        w.When(unsigned, 0x54);
        FaultIf(ref w, enabled, WasmArrays.Overflow, release, mark);
    }

    private void EmitProductGuard(ref WasmWriter<T, TOps> w, T predicate, T narrow,
        T left, T right, T widenLeft, T widenRight, T release, T mark)
    {
        T one = C(1), enabled = one, narrowProduct = narrow;
        T signed = Eq(predicate, ArithmeticChecks.SignedMultiply);

        // A zero multiplicand cannot overflow. For nonzero a, the wrapped
        // product divided by a must equal b if and only if it did not wrap.
        w.Index(enabled, 0x20, left);
        w.Optional(enabled, 0x50, 0x45, 0x04, 0x40);

        // The inverse check itself must not trap on signed min / -1.
        w.Index(signed, 0x20, left);
        w.Optional(signed, 0x42, 0x7f, 0x51);
        w.Index(signed, 0x20, right);
        w.Integer(signed, Field(RegisterPlan.OverflowMinLow), Field(RegisterPlan.OverflowMinHigh));
        w.Optional(signed, 0x51, 0x71);
        FaultIf(ref w, signed, WasmArrays.Overflow, release, mark);

        LoadInteger(ref w, enabled, left, widenLeft); w.When(narrowProduct, 0xa7);
        LoadInteger(ref w, enabled, right, widenRight); w.When(narrowProduct, 0xa7);
        w.Byte(op.IfEqual(narrow, one, C(0x6c), C(0x7e)), enabled);
        LoadInteger(ref w, enabled, left, widenLeft); w.When(narrowProduct, 0xa7);
        T division = op.IfEqual(narrow, one, C(0x6d), C(0x7f));
        w.Byte(op.Add(division, Eq(predicate, ArithmeticChecks.UnsignedMultiply)), enabled);
        LoadInteger(ref w, enabled, right, widenRight); w.When(narrowProduct, 0xa7);
        w.Byte(op.IfEqual(narrow, one, C(0x47), C(0x52)), enabled);
        FaultIf(ref w, enabled, WasmArrays.Overflow, release, mark);
        w.When(enabled, 0x0b);
    }

    private readonly struct ConversionGuards(WasmInstruction<T, TOps> instruction, T flags, T floating,
        T extend, T input, T release, T mark) : IRowStep<T>
    {
        public void Apply(T index, scoped Span<T> state) =>
            state[0] = instruction.EmitConversionGuards(state[0], flags, floating, extend, input, release, mark);
    }

    private T EmitConversionGuards(T cursor, T flags, T floating, T extend, T input, T release, T mark)
    {
        var w = new WasmWriter<T, TOps>(op, cursor);
        T integer = Eq(floating, 0), one = C(1);
        T signedLower = Eq(op.And(flags, C(ArithmeticChecks.SignedLower)), ArithmeticChecks.SignedLower);
        T unsignedUpper = Eq(op.And(flags, C(ArithmeticChecks.UnsignedUpper)), ArithmeticChecks.UnsignedUpper);
        T lo = Field(RegisterPlan.RangeMinLow), hi = Field(RegisterPlan.RangeMinHigh);
        T limitLo = Field(RegisterPlan.RangeLimitLow), limitHi = Field(RegisterPlan.RangeLimitHigh);

        w.Index(signedLower, 0x20, input);
        w.Integer(signedLower, lo, hi);
        w.When(signedLower, 0x53);
        FaultIf(ref w, signedLower, WasmArrays.Overflow, release, mark);

        w.Index(integer, 0x20, input);
        w.Optional(extend, 0xa7, 0xad);
        w.Integer(integer, limitLo, limitHi);
        w.Byte(op.IfEqual(unsignedUpper, one, C(0x56), C(0x55)), integer);
        FaultIf(ref w, integer, WasmArrays.Overflow, release, mark);

        w.Index(floating, 0x20, input);
        w.Optional(floating, 0xbf, 0x9d);
        w.Integer(floating, lo, hi);
        w.Optional(floating, 0xbf, 0x66, 0x45);
        FaultIf(ref w, floating, WasmArrays.Overflow, release, mark);
        w.Index(floating, 0x20, input);
        w.Optional(floating, 0xbf, 0x9d);
        w.Integer(floating, limitLo, limitHi);
        w.Optional(floating, 0xbf, 0x63, 0x45);
        FaultIf(ref w, floating, WasmArrays.Overflow, release, mark);
        return w.Position;
    }

    private void FaultIf(ref WasmWriter<T, TOps> w, T enabled, byte code, T release, T mark) =>
        EncodeFault(ref w, enabled, C(code), release, mark);

    private void EncodeFault(ref WasmWriter<T, TOps> w, T enabled, T code, T release, T mark)
    {
        w.Optional(enabled, 0x04, 0x40, 0x41);
        w.Byte(code, enabled);
        w.Optional(enabled, 0x24, WasmArrays.Fault);
        w.Pc(enabled, method); w.Optional(enabled, 0x24, WasmArrays.Method);
        w.Pc(enabled, pc); w.Optional(enabled, 0x24, WasmArrays.Offset);
        Restore(ref w, op.And(enabled, release), mark);
        w.Optional(enabled, 0x42, 0, 0x0f, 0x0b);
    }

    private static void Restore(ref WasmWriter<T, TOps> w, T enabled, T mark)
    {
        w.Index(enabled, 0x20, mark);
        w.Optional(enabled, 0x24, WasmArrays.Top);
    }

    private static readonly (uint, uint)[] Comparisons =
    [
        (BranchNe, 0x52), (BranchGe, 0x59), (BranchGt, 0x55), (BranchLe, 0x57), (BranchLt, 0x53),
        (BranchGeUn, 0x5a), (BranchGtUn, 0x56), (BranchLeUn, 0x58), (BranchLtUn, 0x54),
        (Greater, 0x55), (GreaterUn, 0x56), (Less, 0x53), (LessUn, 0x54)
    ];

    private readonly struct Argument(TOps op, T left) : IRowStep<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            var w = new WasmWriter<T, TOps>(op, state[0]);
            w.Index(op.Literal(1), 0x20, op.Add(left, i));
            state[0] = w.Position;
        }
    }

    private readonly struct Case(TOps op, TOps src, T row, T ip, T selector) : IRowStep<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            T one = op.Literal(1);
            T item = op.Add(row, op.Multiply(op.Add(i, one), op.Literal(RegisterPlan.Stride)));
            T edge = src.Load(op.Add(item, op.Literal(RegisterPlan.Immediate)));
            var w = new WasmWriter<T, TOps>(op, state[0]);
            w.Index(one, 0x20, selector); w.B(0xa7); w.Pc(one, i); w.B(0x46);
            w.B(0x04); w.B(0x40);
            w.Pc(one, op.Subtract(edge, one)); w.Index(one, 0x21, ip);
            w.B(0x0b);
            state[0] = w.Position;
        }
    }
}
