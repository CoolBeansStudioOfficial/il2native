using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// Normal-unwind subset: one finally, with no operation
// in the method that can throw in the supported integer model. Keep the IL
// transfer kinds; prove and install their explicit edges before SSA traversal.
internal static class FinallyEdges
{
    [InlineArray(5)]
    private struct Plan<T> { private T first; }

    internal readonly ref struct Prepare<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> body)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> method = body;
        private T C(uint n) => op.Literal(n);
        private T Eq(T value, uint n) => op.IfEqual(value, C(n), C(1), C(0));
        private T Boundary(T at) => Eq(Eq(op.Load(op.Multiply(at, C(Stride))), 0), 0);

        public void Apply(T i, scoped Span<T> state)
        {
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T zero = C(0), one = C(1), size = method[3];
            T end = op.Add(method[2], size);
            T rawLength = op.Subtract(end, method[1]);
            T aligned = op.Add(end, op.And(op.Subtract(zero, rawLength), C(3)));
            // EntryBody already verified all extra sections. Only accept one
            // EH section, with one fully decoded finally clause.
            T kind = read.Byte(aligned), fat = Eq(op.And(kind, C(0x40)), 0x40);
            T sectionBytes = op.IfEqual(fat, one, op.ShiftRight(read.U32(aligned), 8), read.Byte(aligned, 1));
            var (flags, first, count, handler, handlerSize, _) =
                MethodSections.ReadClause(op, image, op.Add(aligned, C(4)), fat);
            T shape = op.And(Eq(op.And(kind, C(0xbf)), 1), Eq(flags, 2));
            shape = op.And(shape, op.IfEqual(sectionBytes, op.IfEqual(fat, one, C(28), C(16)), one, zero));
            T tryEnd = op.Add(first, count), handlerEnd = op.Add(handler, handlerSize);
            T ranges = op.And(Boundary(first), Boundary(handler));
            ranges = op.And(ranges, op.IfEqual(tryEnd, size, one, Boundary(tryEnd)));
            ranges = op.And(ranges, op.IfEqual(handlerEnd, size, one, Boundary(handlerEnd)));
            shape = op.And(shape, ranges);

            Plan<T> plan = default;
            plan[0] = shape;
            plan[1] = plan[2] = plan[3] = plan[4] = zero;
            var region = new Region<T>(first, count, handler, handlerSize);
            op.Fold(op.IfEqual(shape, one, size, zero), plan, new Check<T, TOps>(op, region));
            T valid = op.And(plan[0], op.And(Eq(Eq(plan[1], 0), 0), plan[2]));
            // Commit the edges only after validation of the entire method.
            T publish = op.IfEqual(valid, one, size, zero);
            op.Fold(publish, plan, new InstallLeaves<T, TOps>(op, region));
            op.Fold(publish, plan, new InstallEnds<T, TOps>(op));
            state[1] = op.IfEqual(valid, one, state[1], C(IntegerSignatures.Unsupported));
        }
    }

    private readonly record struct Region<T>(T Start, T Length, T Handler, T HandlerLength)
    {
        internal T Classify<TOps>(TOps op, T pc) where TOps : IWordOps<T>
        {
            T inTry = op.IfLess(op.Subtract(pc, Start), Length, op.Literal(1), op.Literal(0));
            return op.IfLess(op.Subtract(pc, Handler), HandlerLength, op.Literal(2), inTry);
        }
    }

    private readonly struct Check<T, TOps>(TOps op, Region<T> region) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        private T Eq(T value, uint n) => op.IfEqual(value, C(n), C(1), C(0));
        private T Field(T at, uint field) => op.Load(op.Add(at, C(field)));
        private T Edge(T source, T target, T fallthrough)
        {
            T zero = C(0), one = C(1);
            T dest = op.Subtract(target, one), destRegion = region.Classify(op, dest);
            T enter = op.And(Eq(source, 0), op.And(fallthrough, op.IfEqual(dest, region.Start, one, zero)));
            T allowed = op.IfEqual(source, destRegion, one, enter);
            return op.IfEqual(target, zero, one, allowed);
        }

        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = C(0), one = C(1), row = op.Multiply(pc, C(Stride)), kind = Field(row, Kind);
            T a = Field(row, First), b = Field(row, Second);
            T source = region.Classify(op, pc), dest = region.Classify(op, op.Subtract(a, one));
            T leave = Eq(kind, Leave), end = Eq(kind, EndFinally);
            T exit = op.And(leave, op.And(Eq(source, 1), Eq(dest, 0)));
            T safeOp = op.And(op.IfLess(kind, C(NewArray), one, zero), Eq(Eq(kind, Call), 0));
            safeOp = op.And(safeOp, Eq(Eq(kind, Switch), 0));
            safeOp = op.Or(safeOp, op.Or(leave, end));
            safeOp = op.And(safeOp, Eq(Eq(Field(row, Storage), IntegerSignatures.IntArray), 0));

            T ordinary = op.And(Edge(source, a, Eq(Eq(kind, Jump), 0)), Edge(source, b, zero));
            T allowedLeave = op.And(Eq(Eq(a, 0), 0), op.And(Eq(Eq(source, 2), 0), Eq(Eq(dest, 2), 0)));
            allowedLeave = op.And(allowedLeave, op.IfEqual(source, dest, one, exit));
            T flow = op.IfEqual(leave, one, allowedLeave, ordinary);
            flow = op.IfEqual(end, one, Eq(source, 2), flow);
            flow = op.IfEqual(kind, C(Return), Eq(source, 0), flow);
            T first = Eq(state[1], 0);
            T different = op.IfEqual(state[1], a, zero, Eq(first, 0));
            T valid = op.And(safeOp, flow);
            state[0] = op.IfEqual(kind, zero, state[0], op.And(state[0], valid));
            state[3] = op.Or(state[3], op.And(exit, different));
            state[1] = op.IfEqual(op.And(exit, first), one, a, state[1]);
            state[2] = op.Or(state[2], end);
        }
    }

    private readonly struct InstallLeaves<T, TOps>(TOps op, Region<T> region) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), row = op.Multiply(pc, op.Literal(Stride));
            T field = op.Add(row, op.Literal(First)), kind = op.Load(row), target = op.Load(field);
            T source = region.Classify(op, pc), dest = region.Classify(op, op.Subtract(target, one));
            T exit = op.IfEqual(kind, op.Literal(Leave),
                op.IfEqual(source, one, op.IfEqual(dest, zero, one, zero), zero), zero);
            T dynamic = op.And(exit, state[3]);
            // Leave rows themselves carry the continuation list. First goes to
            // the handler, Literal is the original target, High links an
            // earlier leave. The first target is also a direct EndFinally edge.
            T link = op.IfEqual(target, state[1], zero, dynamic);
            op.Store(op.Add(row, op.Literal(Literal)), target, dynamic);
            op.Store(op.Add(row, op.Literal(High)), state[4], link);
            state[4] = op.IfEqual(link, one, op.Add(pc, one), state[4]);
            op.Store(field, op.Add(region.Handler, one), exit);
        }
    }

    private readonly struct InstallEnds<T, TOps>(TOps op) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), row = op.Multiply(pc, op.Literal(Stride));
            T end = op.IfEqual(op.Load(row), op.Literal(EndFinally), one, zero);
            op.Store(op.Add(row, op.Literal(First)), state[1], end);
            op.Store(op.Add(row, op.Literal(Literal)), state[4], end);
        }
    }
}
