using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Published semantic facts for the resident subset. This row belongs to
// the middle end: register selection and instruction emission cannot feed it.
internal static class ResidentSolution
{
    internal const uint NoEntry = 15;
    private const int Header = 2, Stride = 4;
    private const int Error = 1, Mode = 2, Managed = 3;
    internal static int Width(int capacity) => checked(Header + capacity * Stride);

    [InlineArray(1)]
    private struct State<T> { private T first; }

    internal static T Method<T, TOps>(TOps op, T ordinal) where TOps : IWordOps<T> =>
        op.Add(op.Literal(Header), op.Multiply(ordinal, op.Literal(Stride)));

    internal static void Define<T, TOps>(TOps dst, TOps graph, TOps live, int graphWidth, int capacity,
        ReadOnlySpan<T> closure) where TOps : IIndexedWords<T>
    {
        T zero = dst.Literal(0), one = dst.Literal(1);
        T end = dst.Literal((uint)(graphWidth - 1)), count = graph.Load(end);
        T prior = dst.IfEqual(closure[0], zero, dst.IfEqual(closure[1], zero, dst.Literal(NoEntry), zero), closure[0]);
        T protectedCalls = graph.Load(dst.Literal((uint)MethodQueue.EffectFlagIndex(capacity)));
        T effectError = ResidentEffects.Verify(dst, graph, end, count, dst.IfEqual(prior, zero, protectedCalls, zero));
        T status = dst.IfEqual(prior, zero, effectError, prior);
        T published = dst.IfEqual(status, zero, count, zero);
        State<T> state = default;
        state[0] = zero;
        dst.Fold(published, state, new ProveMethod<T, TOps>(dst, graph, live, end, count));
        dst.Store(zero, status, one);
        dst.Store(one, published, one);
    }

    internal readonly struct View<T, TOps>(TOps rows) where TOps : IIndexedWords<T>
    {
        internal T Prior => rows.Load(rows.Literal(0));
        internal T Count => rows.Load(rows.Literal(1));

        internal (T Error, T Mode, T Managed) Ownership(T ordinal)
        {
            T method = Method(rows, ordinal);
            return (rows.Load(rows.Add(method, rows.Literal(Error))),
                rows.Load(rows.Add(method, rows.Literal(Mode))), rows.Load(rows.Add(method, rows.Literal(Managed))));
        }
    }

    private readonly struct ProveMethod<T, TOps>(TOps dst, TOps graph, TOps live, T end, T count)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint value) => dst.Literal(value);

        public void Apply(T ordinal, scoped Span<T> state)
        {
            T entry = dst.Subtract(end, dst.Multiply(dst.Add(ordinal, C(1)), C(MethodQueue.Fields)));
            T args = dst.And(graph.Load(dst.Add(entry, C(1))), C(IntegerGraph.CallArityMask));
            T start = graph.Load(dst.Add(entry, C(2))), length = graph.Load(dst.Add(entry, C(3)));
            T frameWord = dst.Add(dst.Multiply(start, C(IntegerGraph.Stride)), C(IntegerGraph.Frame));
            T locals = dst.And(graph.Load(frameWord), C(65535));
            var proof = FrameOwnership.Verify(graph, live, start, length, count, args, dst.Add(args, locals));
            T row = Method(dst, ordinal);
            dst.Store(dst.Add(row, C(Error)), proof.Error, C(1));
            dst.Store(dst.Add(row, C(Mode)), proof.Mode, C(1));
            dst.Store(dst.Add(row, C(Managed)), proof.Managed, C(1));
        }
    }
}
