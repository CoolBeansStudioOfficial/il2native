using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// A frame slot names a block argument. Its incoming value dies at a store,
// irrespective of whether the replacement has the same IL local number.
// Evaluation-stack arguments are explicit in the SSA graph and do not
// participate in the fixed point. Each bit denotes one incoming frame value.
internal static class ReferenceLiveness
{
    [InlineArray(2)]
    private struct State<T> { private T first; }

    [InlineArray(4)]
    private struct Route<T> { private T first; }

    internal static T Bit<T, TOps>(TOps op, T slot) where TOps : IWordOps<T>
    {
        T value = op.Literal(1);
        for (int n = 1; n < 32; n *= 2)
            value = op.IfEqual(op.And(slot, op.Literal((uint)n)), op.Literal(0), value, op.ShiftLeft(value, n));
        return value;
    }

    internal static void Define<T, TOps>(TOps dst, TOps src, int width, ReadOnlySpan<T> closure)
        where TOps : IIndexedWords<T>
    {
        T end = dst.Literal((uint)(width - 1)), zero = dst.Literal(0);
        State<T> state = default;
        state[0] = state[1] = zero;
        dst.Fold(dst.IfEqual(closure[0], zero, src.Load(end), zero), state, new Method<T, TOps>(dst, src, end));
    }

    private readonly struct Method<T, TOps>(TOps dst, TOps src, T end) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T entry = dst.Subtract(end, dst.Multiply(dst.Add(index, dst.Literal(1)), dst.Literal(MethodQueue.Fields)));
            T args = dst.And(src.Load(dst.Add(entry, dst.Literal(1))), dst.Literal(CallArityMask));
            T start = src.Load(dst.Add(entry, dst.Literal(2))), length = src.Load(dst.Add(entry, dst.Literal(3)));
            state[0] = dst.Literal(0);
            dst.Fold(length, state, new Initialize<T, TOps>(dst, src, start));
            // Every live bit has a simple witness path to a use. At most
            // length sweeps suffice even with irreducible control flow.
            state[1] = state[0];
            dst.Fold(length, state, new Sweep<T, TOps>(dst, src, start, length, args), 1);
        }
    }

    private readonly struct Initialize<T, TOps>(TOps dst, TOps src, T start) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T pos = dst.Add(start, pc);
            dst.Store(pos, dst.Literal(0), dst.Literal(1));
            T storage = src.Load(dst.Add(dst.Multiply(pos, dst.Literal(Stride)), dst.Literal(Storage)));
            state[0] = dst.IfEqual(storage, dst.Literal(IntegerSignatures.IntArray), dst.Literal(1), state[0]);
        }
    }

    private readonly struct Sweep<T, TOps>(TOps dst, TOps src, T start, T length, T args) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T pass, scoped Span<T> state)
        {
            state[0] = dst.Literal(0);
            dst.Fold(length, state, new Transfer<T, TOps>(dst, src, start, length, args));
            state[1] = dst.IfEqual(state[0], dst.Literal(0), dst.Literal(0), length);
        }
    }

    internal static T Successors<T, TOps>(TOps plan, TOps src, T start, T row, T kind)
        where TOps : IIndexedWords<T>
    {
        var edges = new Edges<T, TOps>(plan, src, start, row);
        State<T> join = default;
        join[0] = plan.Or(edges.Read(plan.Add(row, plan.Literal(First))), edges.Read(plan.Add(row, plan.Literal(Second))));
        join[1] = plan.Literal(0);
        plan.Fold(plan.IfEqual(kind, plan.Literal(Switch), src.Load(plan.Add(row, plan.Literal(Literal))),
            plan.Literal(0)), join, edges);
        T zero = plan.Literal(0);
        Route<T> route = default;
        route[0] = join[0];
        route[1] = plan.IfEqual(kind, plan.Literal(EndFinally), src.Load(plan.Add(row, plan.Literal(Literal))), zero);
        route[2] = plan.IfEqual(route[1], zero, zero, plan.Literal((uint)(src.Capacity / Stride)));
        route[3] = src.Load(plan.Add(row, plan.Literal(FinallyResumeSelector)));
        plan.Fold(route[2], route, new ReturnEdges<T, TOps>(plan, src, start), 2);
        return route[0];
    }

    private readonly struct ReturnEdges<T, TOps>(TOps plan, TOps src, T start) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            T zero = plan.Literal(0), one = plan.Literal(1);
            var (target, next) = FinallyContinuation(src, start, state[1], state[3]);
            state[0] = plan.Or(state[0], plan.Load(plan.Add(start, plan.Subtract(target, one))));
            state[1] = next;
            state[2] = plan.IfEqual(next, zero, zero, state[2]);
        }
    }

    private readonly struct Edges<T, TOps>(TOps plan, TOps src, T start, T row) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        internal T Read(T field)
        {
            T target = src.Load(field);
            return plan.IfEqual(target, plan.Literal(0), plan.Literal(0),
                plan.Load(plan.Add(start, plan.Subtract(target, plan.Literal(1)))));
        }

        public void Apply(T i, scoped Span<T> state)
        {
            T arm = plan.Add(row, plan.Multiply(plan.Add(i, plan.Literal(1)), plan.Literal(Stride)));
            state[0] = plan.Or(state[0], Read(plan.Add(arm, plan.Literal(Literal))));
        }
    }

    private readonly struct Transfer<T, TOps>(TOps dst, TOps src, T start, T length, T args) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => dst.Literal(n);
        public void Apply(T step, scoped Span<T> state)
        {
            T pos = dst.Add(start, dst.Subtract(dst.Subtract(length, C(1)), step));
            T row = dst.Multiply(pos, C(Stride));
            T active = src.Load(dst.Add(row, C(In)));
            T kind = dst.IfEqual(active, C(0), C(0), src.Load(row));
            T after = Successors(dst, src, start, row, kind);
            T slot = src.Load(dst.Add(row, C(Literal)));
            T local = dst.IfLess(dst.Subtract(kind, C(LoadLocal)), C(2), C(1), C(0));
            T bit = Bit(dst, dst.Add(slot, dst.Multiply(local, args)));
            T load = dst.IfEqual(kind, C(LoadLocal), C(1), dst.IfEqual(kind, C(LoadArgument), C(1), C(0)));
            T store = dst.IfEqual(kind, C(StoreLocal), C(1), dst.IfEqual(kind, C(StoreArgument), C(1), C(0)));
            T changed = dst.IfEqual(load, C(1), dst.Or(after, bit),
                dst.IfEqual(store, C(1), dst.Subtract(after, dst.And(after, bit)), after));
            T before = dst.IfEqual(src.Load(dst.Add(row, C(Storage))), C(IntegerSignatures.IntArray), changed, after);
            before = dst.IfEqual(active, C(0), C(0), before);
            state[0] = dst.IfEqual(dst.Load(pos), before, state[0], C(1));
            dst.Store(pos, before, C(1));
        }
    }
}
