using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// One block per instruction. The block id is the IL byte offset, so an operand
// byte is never a valid branch target. Successors are encoded as offset + 1.
// Each block has i32 arguments 1..depth. Edges pass the unchanged prefix,
// then the result (local definition depth + 1) when the operation produces one.
// This is block-argument SSA: a back edge supplies arguments to the same block
// without rewriting its uses. A zero depth tag means unreachable, not empty.
internal static class IntegerGraph
{
    internal const int Kind = 0, Literal = 1, First = 2, Second = 3, In = 4,
        Left = 5, Right = 6, Out = 7, ResultType = 8, Queue = 9, Stride = 10;
    internal const uint Constant = 1, Return = 2, Nop = 3, Dup = 4, Pop = 5,
        Jump = 6, IfFalse = 7, IfTrue = 8, Add = 9, Subtract = 10, Multiply = 11,
        And = 12, Or = 13, Xor = 14, Negate = 15, Not = 16;
    internal const uint Invalid = 12, Unsupported = 13, CapacityExceeded = 14;
    private const int Cursor = 0, Error = 1, Count = 2, Last = 3;
    [InlineArray(4)]
    private struct State<T> { private T first; }

    internal static (T Status, T Instructions, T Reached, T Edges, T LastOffset, T ConstantShape, T Value)
        Import<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> body)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), one = op.Literal(1);
        T size = body[3];
        T overflow = op.IfLess(op.Literal((uint)(op.Capacity / Stride)), size, one, zero);
        T limit = op.IfEqual(overflow, zero, size, zero);
        State<T> decode = default;
        decode[Cursor] = decode[Count] = decode[Last] = zero;
        decode[Error] = op.IfEqual(overflow, zero, zero, op.Literal(CapacityExceeded));
        op.Fold(limit, decode, new Decode<T, TOps, TSource>(op, image, body[2], size));
        T instructions = decode[Count];
        T valid = op.IfEqual(decode[Error], zero, limit, zero);
        op.Fold(valid, decode, new CheckTargets<T, TOps>(op));

        // Each offset can enter the queue only once. A second incoming edge
        // must agree on the whole stack shape, even if its block ran already.
        T run = op.IfEqual(decode[Error], zero, valid, zero);
        op.Store(op.Literal(In), one, run);
        op.Store(op.Literal(Queue), zero, run);
        State<T> work = default;
        work[Cursor] = op.IfEqual(run, zero, zero, one);
        work[Error] = decode[Error];
        work[Count] = work[Last] = zero;
        op.Fold(run, work, new Visit<T, TOps>(op, body[4]));

        // Preserve the compact constant summary as a projection of this graph.
        T shape = op.IfEqual(instructions, op.Literal(2), one, zero);
        shape = op.IfEqual(op.Load(zero), op.Literal(Constant), shape, zero);
        T last = op.Multiply(decode[Last], op.Literal(Stride));
        shape = op.IfEqual(op.Load(last), op.Literal(Return), shape, zero);
        shape = op.IfEqual(op.Or(work[Error], body[6]), zero, shape, zero);
        return (work[Error], instructions, work[Cursor], work[Count], decode[Last], shape,
            op.IfEqual(shape, one, op.Load(op.Literal(Literal)), zero));
    }

    private readonly ref struct Decode<T, TOps, TSource>(TOps op, TSource source, T start, T size)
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
            T shortBranch = Range(code, 0x2b, 3), longBranch = Range(code, 0x38, 3);
            T branch = op.Or(shortBranch, longBranch);
            T shortOperand = op.Or(shortBranch, Eq(code, 0x1f));
            T longOperand = op.Or(longBranch, Eq(code, 0x20));
            T length = op.IfEqual(shortOperand, one, C(2), op.IfEqual(longOperand, one, C(5), one));
            T next = op.Add(pc, length);
            T arg = read.Byte(at, 1);
            T signed = op.IfLess(arg, C(128), arg, op.Or(arg, C(0xffffff00)));
            T operand = op.IfEqual(longOperand, one, read.U32(at, 1), signed);
            T target = op.Add(next, operand);
            T literal = op.IfEqual(small, one, op.Subtract(code, C(0x16)), operand);

            T kind = op.IfEqual(code, zero, C(Nop), zero);
            kind = op.IfEqual(Range(code, 0x15, 12), one, C(Constant), kind);
            kind = op.IfEqual(code, C(0x25), C(Dup), kind);
            kind = op.IfEqual(code, C(0x26), C(Pop), kind);
            kind = op.IfEqual(code, C(0x2a), C(Return), kind);
            T branchBase = op.IfEqual(shortBranch, one, C(0x2b), C(0x38));
            kind = op.IfEqual(branch, one, op.Add(C(Jump), op.Subtract(code, branchBase)), kind);
            kind = op.IfEqual(Range(code, 0x58, 3), one, op.Add(C(Add), op.Subtract(code, C(0x58))), kind);
            kind = op.IfEqual(Range(code, 0x5f, 3), one, op.Add(C(And), op.Subtract(code, C(0x5f))), kind);
            kind = op.IfEqual(code, C(0x65), C(Negate), kind);
            kind = op.IfEqual(code, C(0x66), C(Not), kind);

            T fall = op.Or(Eq(kind, Jump), Eq(kind, Return));
            T badTarget = op.IfLess(target, size, zero, branch);
            T badFall = op.IfLess(next, size, zero, Eq(fall, 0));
            T error = op.IfLess(size, next, C(Invalid),
                op.IfEqual(op.Or(badTarget, badFall), zero, zero, C(Invalid)));
            error = op.IfEqual(kind, zero, C(Unsupported), error);
            state[Error] = op.IfEqual(active, one, error, state[Error]);
            state[Cursor] = op.IfEqual(active, one, next, state[Cursor]);
            state[Last] = op.IfEqual(active, one, pc, state[Last]);
            state[Count] = op.Add(state[Count], active);

            T row = op.Multiply(pc, C(Stride));
            T first = op.IfEqual(fall, zero, op.Add(next, one), zero);
            T destination = op.Add(target, one);
            first = op.IfEqual(kind, C(Jump), destination, first);
            T second = op.IfEqual(op.And(branch, Eq(fall, 0)), one, destination, zero);
            op.Store(row, op.IfEqual(active, one, kind, zero), one);
            op.Store(op.Add(row, C(Literal)), op.IfEqual(op.And(active, Eq(kind, Constant)), one, literal, zero), one);
            op.Store(op.Add(row, C(First)), op.IfEqual(active, one, first, zero), one);
            op.Store(op.Add(row, C(Second)), op.IfEqual(active, one, second, zero), one);
            for (int field = In; field < Stride; field++) op.Store(op.Add(row, C((uint)field)), zero, one);
        }
    }

    private readonly struct CheckTargets<T, TOps>(TOps op) : IRowStep<T> where TOps : IIndexedWords<T>
    {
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
        }
    }

    private readonly struct Visit<T, TOps>(TOps op, T maxStack) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        private T Eq(T value, uint n) => op.IfEqual(value, C(n), C(1), C(0));
        private T Field(T row, uint field) => op.Add(row, C(field));
        private T Cell(T pc, uint field) => Field(op.Multiply(pc, C(Stride)), field);

        public void Apply(T head, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T active = op.IfLess(head, state[Cursor], Eq(state[Error], 0), zero);
            T pc = op.Load(Cell(head, Queue));
            T row = op.Multiply(pc, C(Stride));
            T kind = op.Load(row);
            T depth = op.Subtract(op.Load(Field(row, In)), one);
            T binary = op.IfLess(op.Subtract(kind, C(Add)), C(6), one, zero);
            T unary = op.Or(Eq(kind, Negate), Eq(kind, Not));
            T condition = op.Or(Eq(kind, IfFalse), Eq(kind, IfTrue));
            T consumesOne = op.Or(op.Or(condition, unary), op.Or(Eq(kind, Return), Eq(kind, Pop)));
            T pops = op.IfEqual(binary, one, C(2), consumesOne);
            T need = op.IfEqual(kind, C(Dup), one, pops);
            T produces = op.Or(op.Or(binary, unary), op.Or(Eq(kind, Constant), Eq(kind, Dup)));
            T remaining = op.Subtract(depth, pops);
            T after = op.Add(remaining, produces);
            T bad = op.IfLess(depth, need, one, zero);
            bad = op.IfLess(maxStack, after, one, bad);
            bad = op.IfEqual(kind, C(Return), op.IfEqual(depth, one, bad, one), bad);
            state[Error] = op.IfEqual(op.And(active, bad), one, C(Invalid), state[Error]);
            T live = op.And(active, Eq(bad, 0));
            T lhs = op.IfEqual(need, zero, zero, op.Subtract(depth, binary));
            op.Store(Field(row, Left), lhs, live);
            op.Store(Field(row, Right), op.IfEqual(binary, one, depth, zero), live);
            op.Store(Field(row, Out), op.Add(after, one), live);
            op.Store(Field(row, ResultType), produces, live); // 1 = i32
            for (uint field = First; field <= Second; field++)
            {
                T edge = op.Load(Field(row, field));
                T follow = op.IfEqual(edge, zero, zero, live);
                T dest = op.Subtract(edge, one);
                T input = Cell(dest, In);
                T previous = op.Load(input);
                T tag = op.Add(after, one);
                T fresh = op.And(follow, Eq(previous, 0));
                T mismatch = op.IfEqual(previous, zero, zero, op.IfEqual(previous, tag, zero, follow));
                state[Error] = op.IfEqual(mismatch, one, C(Invalid), state[Error]);
                op.Store(input, tag, fresh);
                op.Store(Cell(state[Cursor], Queue), dest, fresh);
                state[Cursor] = op.Add(state[Cursor], fresh);
                state[Count] = op.Add(state[Count], follow);
            }
        }
    }
}
