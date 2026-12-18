using static Il2Native.Compiler.Resident.ResidentOps;
using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// Normal-unwind subset: one finally or two verified regions with explicit resume edges.
// Direct calls are provisional until the frozen graph proves they cannot throw.
// Install explicit verified continuations before SSA traversal.
internal static class FinallyEdges
{
    // Each handler summary stores its first target, presence of endfinally,
    // and whether another leave needs a different target.
    private const int Shape = 0, Primary = 1, RouteHead = 4, Secondary = 5, InnerRouteHead = 8;
    private const int Target = 0, HasEnd = 1, Multiple = 2;
    [InlineArray(9)]
    private struct Plan<T> { private T first; }

    internal readonly ref struct Prepare<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> body)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> method = body;
        private T C(uint n) => op.Literal(n);
        private T Eq(T value, uint n) => op.IfEqual(value, C(n), C(1), C(0));
        private T Boundary(T at, T size)
        {
            T inside = op.IfLess(at, size, C(1), C(0));
            T row = op.Multiply(op.IfEqual(inside, C(1), at, C(0)), C(Stride));
            return op.And(inside, Eq(Eq(op.Load(row), 0), 0));
        }

        public void Apply(T i, scoped Span<T> state)
        {
            var read = new ImageReader<T, TOps, TSource>(op, image);
            T zero = C(0), one = C(1), size = method[3];
            T end = op.Add(method[2], size);
            T rawLength = op.Subtract(end, method[1]);
            T aligned = op.Add(end, op.And(op.Subtract(zero, rawLength), C(3)));
            // EntryBody already verified all extra sections. Only accept one
            // EH section with one or two fully decoded finally clauses.
            T kind = read.Byte(aligned), fat = Eq(op.And(kind, C(0x40)), 0x40);
            T sectionBytes = op.IfEqual(fat, one, op.ShiftRight(read.U32(aligned), 8), read.Byte(aligned, 1));
            T width = op.IfEqual(fat, one, C(24), C(12)), first = op.Add(aligned, C(4));
            T single = op.Add(C(4), width);
            T pair = op.IfEqual(sectionBytes, op.Add(single, width), one, zero);
            T eh = Eq(op.And(kind, C(0xbf)), 1);
            T section = op.And(eh, op.Or(pair, op.IfEqual(sectionBytes, single, one, zero)));
            // Malformed shapes may still evaluate inactive reads in the shared
            // word program. Use the verified PE header as a safe base.
            T at = op.IfEqual(section, one, first, zero);
            var a = Read(at, fat, size, out T aValid);
            T second = op.IfEqual(op.And(section, pair), one, op.Add(first, width), at);
            var b = Read(second, fat, size, out T bValid);
            T aContains = Contains(a, b), bContains = Contains(b, a);
            T geometry = op.Or(Separate(a, b), op.Or(aContains, bContains));
            T pairShape = op.And(bValid, geometry);
            T shape = op.And(op.And(section, aValid), op.IfEqual(pair, one, pairShape, one));
            T ordered = op.Or(Eq(pair, 0), Eq(bContains, 0));
            Region<T> primary = Choose(ordered, a, b), secondary = Choose(ordered, b, a);

            Plan<T> plan = default;
            plan[Shape] = shape;
            for (int slot = 1; slot < 9; slot++) plan[slot] = zero;
            op.Fold(op.IfEqual(shape, one, size, zero), plan, new Check<T, TOps>(op, primary, secondary, pair));
            T primaryReady = op.And(Eq(Eq(plan[Primary + Target], 0), 0), plan[Primary + HasEnd]);
            T secondaryReady = op.And(Eq(Eq(plan[Secondary + Target], 0), 0), plan[Secondary + HasEnd]);
            T valid = op.And(op.And(plan[Shape], primaryReady), op.IfEqual(pair, one, secondaryReady, one));
            T publish = op.IfEqual(valid, one, size, zero);
            op.Fold(publish, plan, new InstallLeaves<T, TOps>(op, primary, secondary, pair));
            op.Fold(publish, plan, new InstallEnds<T, TOps>(op, secondary, pair));
            state[1] = op.IfEqual(valid, one, state[1], C(IntegerSignatures.Unsupported));
        }

        private Region<T> Read(T at, T fat, T size, out T ok)
        {
            var (flags, first, count, handler, handlerSize, _) = MethodSections.ReadClause(op, image, at, fat);
            T one = C(1);
            T tryEnd = op.Add(first, count), handlerEnd = op.Add(handler, handlerSize);
            ok = op.And(Eq(flags, 2), Eq(Eq(handler, 0), 0)); // The entry edge may not start inside a handler.
            ok = op.And(ok, op.And(Boundary(first, size), Boundary(handler, size)));
            ok = op.And(ok, op.IfEqual(tryEnd, size, one, Boundary(tryEnd, size)));
            ok = op.And(ok, op.IfEqual(handlerEnd, size, one, Boundary(handlerEnd, size)));
            return new Region<T>(first, count, handler, handlerSize);
        }

        private T Contains(Region<T> primary, Region<T> secondary)
        {
            T one = C(1), zero = C(0);
            T tryFits = op.IfFits(op.Subtract(secondary.Start, primary.Start), secondary.Length, one, primary.Length, one, zero);
            T handlerFits = op.IfFits(op.Subtract(secondary.Handler, primary.Start), secondary.HandlerLength, one, primary.Length, one, zero);
            return op.And(tryFits, handlerFits);
        }

        private T Separate(Region<T> a, Region<T> b)
        {
            T one = C(1), zero = C(0);
            var words = op;
            T Begin(Region<T> region) => words.IfLess(region.Start, region.Handler, region.Start, region.Handler);
            T End(Region<T> region)
            {
                T tryEnd = words.Add(region.Start, region.Length);
                T handlerEnd = words.Add(region.Handler, region.HandlerLength);
                return words.IfLess(tryEnd, handlerEnd, handlerEnd, tryEnd);
            }
            return op.Or(op.IfLess(Begin(b), End(a), zero, one),
                op.IfLess(Begin(a), End(b), zero, one));
        }

        private Region<T> Choose(T first, Region<T> a, Region<T> b) => new(
            op.IfEqual(first, C(1), a.Start, b.Start), op.IfEqual(first, C(1), a.Length, b.Length),
            op.IfEqual(first, C(1), a.Handler, b.Handler), op.IfEqual(first, C(1), a.HandlerLength, b.HandlerLength));
    }

    private readonly record struct Region<T>(T Start, T Length, T Handler, T HandlerLength)
    {
        internal T Classify<TOps>(TOps op, T pc) where TOps : IWordOps<T>
        {
            T inTry = op.IfLess(op.Subtract(pc, Start), Length, op.Literal(1), op.Literal(0));
            return op.IfLess(op.Subtract(pc, Handler), HandlerLength, op.Literal(2), inTry);
        }
    }

    private readonly struct Check<T, TOps>(TOps op, Region<T> primary, Region<T> secondary, T pair) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        private T Eq(T value, uint n) => op.IfEqual(value, C(n), C(1), C(0));
        private T Field(T at, uint field) => op.Load(op.Add(at, C(field)));
        private T Edge(Region<T> region, T source, T target, T fallthrough)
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
            T leave = Eq(kind, Leave), end = Eq(kind, EndFinally);
            var (primaryValid, exitPrimary, endPrimary) = Flow(primary, pc, kind, a, b, leave, end);
            var (secondaryValid, exitSecondary, endSecondary) = Flow(secondary, pc, kind, a, b, leave, end);
            T handlerEnd = op.Or(endPrimary, op.And(pair, endSecondary));
            T validFlow = op.And(primaryValid, op.IfEqual(pair, one, secondaryValid, one));
            validFlow = op.IfEqual(end, one, handlerEnd, validFlow);
            T safeOp = op.IfLess(kind, C(NewArray), one, zero);
            safeOp = op.And(safeOp, Eq(Eq(kind, Switch), 0));
            safeOp = op.Or(safeOp, op.Or(op.Or(leave, end), FloatOps(op, kind)));
            T outside = op.And(Eq(primary.Classify(op, pc), 0),
                op.IfEqual(pair, one, Eq(secondary.Classify(op, pc), 0), one));
            // Effects in the same method but outside the protected region
            // propagate to callers without requiring this handler to unwind.
            T arrayOp = op.IfLess(op.Subtract(kind, C(NewArray)), C(5), one, zero);
            safeOp = op.Or(safeOp, op.And(outside, op.Or(arrayOp, FaultableInteger(op, kind))));
            T nonReference = Eq(Eq(Field(row, Storage), IntegerSignatures.IntArray), 0);
            safeOp = op.And(safeOp, op.Or(outside, nonReference));

            state[Shape] = op.IfEqual(kind, zero, state[Shape], op.And(state[Shape], op.And(safeOp, validFlow)));
            Record(state, Primary, exitPrimary, endPrimary, a);
            // A leave exiting both tries reaches the outer handler after the
            // inner finally. The original target belongs to the outer handler.
            T next = op.IfEqual(exitPrimary, one, op.Add(primary.Handler, one), a);
            Record(state, Secondary, op.And(pair, exitSecondary), endSecondary, next);
        }

        private (T Valid, T Exit, T End) Flow(Region<T> region, T pc, T kind, T a, T b, T leave, T end)
        {
            T zero = C(0), one = C(1);
            T source = region.Classify(op, pc), dest = region.Classify(op, op.Subtract(a, one));
            T exit = op.And(leave, op.And(Eq(source, 1), Eq(dest, 0)));
            T ordinary = op.And(Edge(region, source, a, Eq(Eq(kind, Jump), 0)), Edge(region, source, b, zero));
            T allowedLeave = op.And(Eq(Eq(a, 0), 0), op.And(Eq(Eq(source, 2), 0), Eq(Eq(dest, 2), 0)));
            allowedLeave = op.And(allowedLeave, op.IfEqual(source, dest, one, exit));
            T flow = op.IfEqual(leave, one, allowedLeave, ordinary);
            return (op.IfEqual(kind, C(Return), Eq(source, 0), flow), exit, op.And(end, Eq(source, 2)));
        }

        private void Record(scoped Span<T> state, int slot, T exit, T end, T target)
        {
            T first = Eq(state[slot + Target], 0);
            T different = op.IfEqual(state[slot + Target], target, C(0), Eq(first, 0));
            state[slot + Multiple] = op.Or(state[slot + Multiple], op.And(exit, different));
            state[slot + Target] = op.IfEqual(op.And(exit, first), C(1), target, state[slot + Target]);
            state[slot + HasEnd] = op.Or(state[slot + HasEnd], end);
        }
    }

    private readonly struct InstallLeaves<T, TOps>(TOps op, Region<T> primary, Region<T> secondary, T pair) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), row = op.Multiply(pc, op.Literal(Stride));
            T field = op.Add(row, op.Literal(First)), kind = op.Load(row), target = op.Load(field);
            T exit = Exit(primary, pc, target, kind);
            T exitSecondary = op.And(pair, Exit(secondary, pc, target, kind));
            T dynamic = op.And(exit, state[Primary + Multiple]);
            // Leave rows themselves carry the continuation list. First goes to
            // the handler, Literal is the original target, High links an
            // earlier leave. The first target is also a direct EndFinally edge.
            T link = op.IfEqual(target, state[Primary + Target], zero, dynamic);
            op.Store(op.Add(row, op.Literal(Literal)), target, dynamic);
            op.Store(op.Add(row, op.Literal(High)), state[RouteHead], link);
            state[RouteHead] = op.IfEqual(link, one, op.Add(pc, one), state[RouteHead]);
            // One leave may resume two handlers. Their next destinations
            // and successor-list links are independent.
            T innerTarget = op.IfEqual(exit, one, op.Add(primary.Handler, one), target);
            T innerDynamic = op.And(exitSecondary, state[Secondary + Multiple]);
            T innerLink = op.IfEqual(innerTarget, state[Secondary + Target], zero, innerDynamic);
            op.Store(op.Add(row, op.Literal(InnerFinallyTarget)), innerTarget, innerDynamic);
            op.Store(op.Add(row, op.Literal(InnerFinallyLink)), state[InnerRouteHead], innerLink);
            state[InnerRouteHead] = op.IfEqual(innerLink, one, op.Add(pc, one), state[InnerRouteHead]);
            T handler = op.IfEqual(exitSecondary, one, secondary.Handler, primary.Handler);
            op.Store(field, op.Add(handler, one), op.Or(exit, exitSecondary));
            // Protection applies to either region. They may be disjoint.
            T protectedA = primary.Classify(op, pc);
            T protectedB = op.IfEqual(pair, one, secondary.Classify(op, pc), zero);
            T call = op.IfEqual(kind, op.Literal(Call), one, zero);
            T requiresProof = op.IfEqual(op.Or(protectedA, protectedB), zero, zero, call);
            T arity = op.Add(row, op.Literal(Arity));
            op.Store(arity, op.Or(op.Load(arity), op.Literal(ProtectedCall)), requiresProof);
        }

        private T Exit(Region<T> region, T pc, T target, T kind)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T source = region.Classify(op, pc), dest = region.Classify(op, op.Subtract(target, one));
            return op.IfEqual(kind, op.Literal(Leave),
                op.IfEqual(source, one, op.IfEqual(dest, zero, one, zero), zero), zero);
        }
    }

    private readonly struct InstallEnds<T, TOps>(TOps op, Region<T> secondary, T pair) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1), row = op.Multiply(pc, op.Literal(Stride));
            T end = op.IfEqual(op.Load(row), op.Literal(EndFinally), one, zero);
            T inside = op.And(pair, op.IfEqual(secondary.Classify(op, pc), op.Literal(2), one, zero));
            op.Store(op.Add(row, op.Literal(First)), op.IfEqual(inside, one, state[Secondary + Target], state[Primary + Target]), end);
            T list = op.IfEqual(inside, one, state[InnerRouteHead], state[RouteHead]);
            op.Store(op.Add(row, op.Literal(Literal)), list, end);
            op.Store(op.Add(row, op.Literal(FinallyResumeSelector)), inside, end);
        }
    }
}
