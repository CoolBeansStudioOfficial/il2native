using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Published semantic facts for the resident subset. This row belongs to
// the middle end: register selection and instruction emission cannot feed it.
internal static class ResidentSolution
{
    private const int Header = 3, Stride = 4;
    private const int Error = 1, Mode = 2, ManagedAt = 3;
    internal static int Width(int capacity) => checked(Header + capacity * Stride);

    [InlineArray(2)]
    private struct State<T> { private T first; }

    internal static T Method<T, TOps>(TOps op, T ordinal) where TOps : IWordOps<T> =>
        op.Add(op.Literal(Header), op.Multiply(ordinal, op.Literal(Stride)));

    internal static void Define<T, TOps>(TOps dst, ResidentFreeze.View<T, TOps> program, TOps live, TOps ids)
        where TOps : IIndexedWords<T>
    {
        T zero = dst.Literal(0), one = dst.Literal(1);
        T end = program.End, count = program.Count, prior = program.Prior;
        var graph = program.Graph;
        T effectError = ResidentEffects.Verify(dst, graph, ids, end, count, program.ProtectedCalls);
        T status = dst.IfEqual(prior, zero, effectError, prior);
        T published = dst.IfEqual(status, zero, count, zero);
        State<T> state = default;
        state[0] = state[1] = zero;
        dst.Fold(published, state, new ProveMethod<T, TOps>(dst, graph, live, ids, end, count));
        dst.Store(zero, status, one);
        dst.Store(one, published, one);
        dst.Store(dst.Literal(2), state[1], one);
    }


    internal readonly struct View<T, TOps>(TOps rows, TOps ids) where TOps : IIndexedWords<T>
    {
        internal T Prior => rows.Load(rows.Literal(0));
        internal T Count => rows.Load(rows.Literal(1));
        internal T Managed => rows.Load(rows.Literal(2));

        internal (T Error, T Mode, T Managed) Ownership(T ordinal)
        {
            T method = Method(rows, ResidentMethodIds.Stable(ids, ordinal));
            return (rows.Load(rows.Add(method, rows.Literal(Error))),
                rows.Load(rows.Add(method, rows.Literal(Mode))), rows.Load(rows.Add(method, rows.Literal(ManagedAt))));
        }
    }

    private readonly struct ProveMethod<T, TOps>(TOps dst, TOps graph, TOps live, TOps ids, T end, T count)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint value) => dst.Literal(value);

        public void Apply(T ordinal, scoped Span<T> state)
        {
            T entry = dst.Subtract(end, dst.Multiply(dst.Add(ordinal, C(1)), C(MethodDirectory.Fields)));
            T args = dst.And(graph.Load(dst.Add(entry, C(1))), C(SsaRows.CallArityMask));
            T start = graph.Load(dst.Add(entry, C(2))), length = graph.Load(dst.Add(entry, C(3)));
            T frameWord = dst.Add(dst.Multiply(start, C(SsaRows.Stride)), C(SsaRows.Frame));
            T locals = dst.And(graph.Load(frameWord), C(65535));
            var proof = FrameOwnership.Verify(graph, live, start, length, count, args, dst.Add(args, locals));
            T row = Method(dst, ResidentMethodIds.Stable(ids, ordinal));
            dst.Store(dst.Add(row, C(Error)), proof.Error, C(1));
            dst.Store(dst.Add(row, C(Mode)), proof.Mode, C(1));
            dst.Store(dst.Add(row, C(ManagedAt)), proof.Managed, C(1));
            state[1] = dst.Or(state[1], proof.Managed);
        }
    }
}
