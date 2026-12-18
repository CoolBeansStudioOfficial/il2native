using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.RegisterPlan;

namespace Il2Native.Compiler.Resident;

// Seed effects of array operations and faultable arithmetic from owned IR;
// track protected direct calls before computing their transitive effects,
// then propagate the effect over the frozen call indices, including cycles.
// Calls inside protected regions must have empty transitive effects.
internal static class ResidentEffects
{
    private const uint EffectMayThrow = 1, EffectHasCall = 2, EffectHasProtectedCall = 4;
    [InlineArray(2)]
    private struct Pair<T> { private T first; }

    internal static T Verify<T, TOps>(TOps plan, TOps graph, T graphEnd, T count, T enabled)
        where TOps : IIndexedWords<T>
    {
        T zero = plan.Literal(0), one = plan.Literal(1);
        T active = plan.IfEqual(enabled, one, count, zero);
        Pair<T> state = default;
        state[0] = state[1] = zero;
        plan.Fold(active, state, new Seed<T, TOps>(plan, graph, graphEnd));
        T solve = plan.IfEqual(state[0], zero, zero, active);
        state[1] = solve;
        plan.Fold(solve, state, new Sweep<T, TOps>(plan, graph, graphEnd, count), 1);
        state[0] = zero;
        plan.Fold(solve, state, new Check<T, TOps>(plan, graph, graphEnd, count));
        return state[0];
    }

    private static T Row<T, TOps>(TOps op, T end, T ordinal) where TOps : IWordOps<T> =>
        op.Subtract(end, op.Multiply(op.Add(ordinal, op.Literal(1)), op.Literal(Method)));

    private static T SourceRow<T, TOps>(TOps op, T end, T ordinal) where TOps : IWordOps<T> =>
        op.Subtract(end, op.Multiply(op.Add(ordinal, op.Literal(1)), op.Literal(MethodQueue.Fields)));

    private readonly struct Seed<T, TOps>(TOps plan, TOps graph, T graphEnd)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T ordinal, scoped Span<T> state)
        {
            T zero = plan.Literal(0), one = plan.Literal(1);
            T source = SourceRow(plan, graphEnd, ordinal);
            T start = graph.Load(plan.Add(source, plan.Literal(2)));
            T length = graph.Load(plan.Add(source, plan.Literal(3)));
            Pair<T> seed = default;
            seed[0] = seed[1] = zero;
            plan.Fold(length, seed, new DirectEffects<T, TOps>(plan, graph, start));
            T dest = Row(plan, plan.Literal((uint)(plan.Capacity - 1)), ordinal);
            plan.Store(plan.Add(dest, plan.Literal(4)), seed[0], one);
            state[0] = plan.Or(state[0], plan.And(seed[0], plan.Literal(EffectMayThrow)));
        }
    }

    private readonly struct DirectEffects<T, TOps>(TOps plan, TOps graph, T start)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = plan.Literal(0);
            T row = plan.Multiply(plan.Add(start, pc), plan.Literal(IntegerGraph.Stride));
            T live = graph.Load(plan.Add(row, plan.Literal(IntegerGraph.In)));
            T kind = plan.IfEqual(live, zero, zero, graph.Load(row));
            T direct = plan.IfLess(plan.Subtract(kind, plan.Literal(IntegerGraph.NewArray)), plan.Literal(4),
                plan.Literal(EffectMayThrow), zero);
            T result = graph.Load(plan.Add(row, plan.Literal(IntegerGraph.ResultType)));
            direct = plan.Or(direct, plan.Multiply(IntegerGraph.FaultableInteger(plan, kind, result), plan.Literal(EffectMayThrow)));
            T calls = plan.IfEqual(kind, plan.Literal(IntegerGraph.Call), plan.Literal(EffectHasCall), zero);
            T arity = graph.Load(plan.Add(row, plan.Literal(IntegerGraph.Arity)));
            T protectedSite = plan.And(arity, plan.Literal(IntegerGraph.ProtectedCall));
            T guarded = plan.IfEqual(calls, zero, zero,
                plan.IfEqual(protectedSite, zero, zero, plan.Literal(EffectHasProtectedCall)));
            state[0] = plan.Or(state[0], plan.Or(direct, plan.Or(calls, guarded)));
        }
    }

    private readonly struct Sweep<T, TOps>(TOps plan, TOps graph, T graphEnd, T count)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            T zero = plan.Literal(0);
            state[0] = zero;
            plan.Fold(count, state, new MethodNode<T, TOps>(plan, graph, graphEnd, count));
            state[1] = plan.IfEqual(state[0], zero, zero, state[1]);
        }
    }

    private readonly struct MethodNode<T, TOps>(TOps plan, TOps graph, T graphEnd, T count)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T ordinal, scoped Span<T> state)
        {
            T zero = plan.Literal(0), one = plan.Literal(1);
            T end = plan.Literal((uint)(plan.Capacity - 1));
            T method = Row(plan, end, ordinal), flagsAt = plan.Add(method, plan.Literal(4));
            T flags = plan.Load(flagsAt);
            T conditional = plan.And(flags, plan.Literal(EffectMayThrow | EffectHasCall));
            T scan = plan.IfEqual(conditional, plan.Literal(EffectHasCall), one, zero);
            T source = SourceRow(plan, graphEnd, ordinal);
            T start = graph.Load(plan.Add(source, plan.Literal(2)));
            T length = graph.Load(plan.Add(source, plan.Literal(3)));
            Pair<T> calls = default;
            calls[0] = zero;
            calls[1] = plan.IfEqual(scan, one, length, zero);
            plan.Fold(calls[1], calls, new CallEdge<T, TOps>(plan, graph, start, end, count, protectedOnly: false), 1);
            T updated = plan.Or(flags, calls[0]);
            plan.Store(flagsAt, updated, scan);
            state[0] = plan.IfEqual(updated, flags, state[0], one);
        }
    }

    private readonly struct CallEdge<T, TOps>(TOps plan, TOps graph, T start, T end, T count, bool protectedOnly)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = plan.Literal(0), one = plan.Literal(1);
            T row = plan.Multiply(plan.Add(start, pc), plan.Literal(IntegerGraph.Stride));
            T live = graph.Load(plan.Add(row, plan.Literal(IntegerGraph.In)));
            T kind = graph.Load(row);
            T call = plan.IfEqual(kind, plan.Literal(IntegerGraph.Call), plan.IfEqual(live, zero, zero, one), zero);
            if (protectedOnly)
            {
                T flags = graph.Load(plan.Add(row, plan.Literal(IntegerGraph.Arity)));
                call = plan.IfEqual(plan.And(flags, plan.Literal(IntegerGraph.ProtectedCall)), zero, zero, call);
            }
            T callee = plan.Subtract(graph.Load(plan.Add(row, plan.Literal(IntegerGraph.High))), one);
            T valid = plan.IfLess(callee, count, call, zero);
            T target = Row(plan, end, plan.IfEqual(valid, one, callee, zero));
            T effect = plan.And(plan.Load(plan.Add(target, plan.Literal(4))), plan.Literal(EffectMayThrow));
            // Invalid indices still fail lowering. Never trust their effects.
            effect = plan.IfEqual(valid, one, effect, plan.Literal(EffectMayThrow));
            state[0] = plan.IfEqual(call, one, effect, zero);
            state[1] = plan.IfEqual(state[0], zero, state[1], zero);
        }
    }

    private readonly struct Check<T, TOps>(TOps plan, TOps graph, T graphEnd, T count)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T ordinal, scoped Span<T> state)
        {
            const uint proof = EffectMayThrow | EffectHasProtectedCall;
            T zero = plan.Literal(0), end = plan.Literal((uint)(plan.Capacity - 1));
            T method = Row(plan, end, ordinal);
            T flags = plan.Load(plan.Add(method, plan.Literal(4)));
            T source = SourceRow(plan, graphEnd, ordinal);
            T start = graph.Load(plan.Add(source, plan.Literal(2)));
            T length = graph.Load(plan.Add(source, plan.Literal(3)));
            Pair<T> calls = default;
            calls[0] = zero;
            calls[1] = plan.IfEqual(plan.And(flags, plan.Literal(proof)), plan.Literal(proof), length, zero);
            plan.Fold(calls[1], calls, new CallEdge<T, TOps>(plan, graph, start, end, count, protectedOnly: true), 1);
            state[0] = plan.IfEqual(calls[0], zero, state[0], plan.Literal(IntegerSignatures.Unsupported));
        }
    }
}
