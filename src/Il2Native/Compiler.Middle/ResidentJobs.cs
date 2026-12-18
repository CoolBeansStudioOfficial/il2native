using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.ResidentOps;
using static Il2Native.Compiler.Resident.SsaRows;

namespace Il2Native.Compiler.Resident;

// Commit jobs in physical emission order. The direct-call subset has no
// alternative targets: keep each root and each body with a checked incoming
// demand from an already demanded body. The earlier-ordinal witness makes
// purely cyclic (unrooted) demand impossible.
internal static class ResidentJobs
{
    internal const uint Unrooted = 26;
    internal const int Width = 2;

    [InlineArray(1)]
    private struct State<T> { private T first; }

    internal static void Define<T, TOps>(TOps dst, ResidentFreeze.View<T, TOps> program,
        ResidentSolution.View<T, TOps> solution, T rootCount, Span<T> directory) where TOps : IIndexedWords<T>
    {
        T zero = dst.Literal(0), one = dst.Literal(1);
        T count = solution.Count;
        T valid = dst.IfLess(dst.Subtract(rootCount, one), count, zero, dst.Literal(Unrooted));
        State<T> state = default;
        state[0] = dst.IfEqual(solution.Prior, zero, valid, solution.Prior);
        dst.Fold(dst.IfEqual(state[0], zero, count, zero), state,
            new Demand<T, TOps>(dst, program.Graph, solution, program.End, rootCount));
        // All selected bodies form a verified dense prefix of the existing
        // frozen directory. Retain that encoding rather than copying its
        // ordinals and demand witnesses into another per-method allocation.
        directory[0] = state[0];
        directory[1] = dst.IfEqual(state[0], zero, count, zero);
    }

    internal readonly struct View<T, TOps>(ReadOnlySpan<T> directory) where TOps : IIndexedWords<T>
    {
        internal T Status { get; } = directory[0];
        internal T Count { get; } = directory[1];
        internal T Body(T position) => position;
    }

    private readonly struct Demand<T, TOps>(TOps dst, TOps graph, ResidentSolution.View<T, TOps> solution, T end, T roots)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => dst.Literal(n);
        public void Apply(T ordinal, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T entry = dst.Subtract(end, dst.Multiply(dst.Add(ordinal, one), C(MethodDirectory.Fields)));
            T start = graph.Load(dst.Add(entry, C(2)));
            T reason = graph.Load(dst.Add(entry, C(MethodDirectory.Cause)));
            T previous = dst.Subtract(reason, one);
            T earlier = dst.IfLess(previous, start, one, zero);
            T source = dst.Multiply(dst.IfEqual(earlier, one, previous, zero), C(SsaRows.Stride));
            T live = graph.Load(dst.Add(source, C(In)));
            T current = dst.Add(ordinal, one);
            T resolved = graph.Load(dst.Add(source, C(High)));
            T call = dst.IfEqual(graph.Load(source), C(Call),
                dst.IfEqual(live, zero, zero, dst.IfEqual(resolved, current, earlier, zero)), zero);
            T valid = dst.IfLess(ordinal, roots, dst.IfEqual(reason, zero, one, zero), call);
            T error = dst.IfEqual(valid, one, solution.Ownership(ordinal).Error, C(Unrooted));
            state[0] = dst.IfEqual(state[0], zero, error, state[0]);

        }
    }
}
