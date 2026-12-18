using System.Runtime.CompilerServices;

namespace Il2Native.Compiler.Resident;

// Close the current resident direct-call subset before any analysis can run.
// The body rows and directory stay in place as inputs to later maps. The
// published header is separate from the queue's mutable slots.
// Body ordinals describe physical storage; semantic ids are published separately.
internal static class ResidentFreeze
{
    internal const uint NoEntry = 15, UndeclaredCall = 16, InvalidDirectory = 24, DuplicateIdentity = 25;
    internal const int Width = 9;
    // Status, published count, directory end, effects flag, caller token,
    // IL offset, requested definition, bound call shape, selected ordinal + 1.
    [InlineArray(7)]
    private struct CheckState<T> { private T first; }

    internal static void Define<T, TOps>(TOps words, TOps graph, TOps modules, int moduleCount, int capacity,
        ReadOnlySpan<T> closure, Span<T> output) where TOps : IIndexedWords<T>
    {
        T zero = words.Literal(0), one = words.Literal(1);
        T end = words.Literal((uint)(graph.Capacity - 1)), count = graph.Load(end);
        T limit = words.Literal((uint)capacity);
        T prior = words.IfEqual(closure[0], zero, words.IfEqual(closure[1], zero, words.Literal(NoEntry), zero), closure[0]);
        T countOk = words.IfLess(words.Subtract(count, one), limit, one, zero);
        T invalid = words.Literal(InvalidDirectory);
        CheckState<T> state = default;
        state[0] = words.IfEqual(prior, zero, words.IfEqual(countOk, one, zero, invalid), prior);
        for (int i = 1; i < 7; i++) state[i] = zero;
        T active = words.IfEqual(state[0], zero, count, zero);
        words.Fold(active, state, new CheckMethod<T, TOps>(words, graph, end, count, limit));
        T reached = words.IfEqual(state[0], zero, count, zero);
        T duplicate = ResidentMethodIds.Define(words, graph, modules, moduleCount, end, reached);
        T status = words.IfEqual(duplicate, one, words.Literal(DuplicateIdentity), state[0]);
        output[0] = status;
        output[1] = words.IfEqual(status, zero, count, zero);
        output[2] = end;
        output[3] = words.IfEqual(status, zero, graph.Load(words.Literal((uint)MethodDirectory.EffectFlagIndex(capacity))), zero);
        for (int i = 4; i < Width; i++) output[i] = state[i - 2];
    }

    private static T Entry<T, TOps>(TOps words, T end, T ordinal) where TOps : IWordOps<T> =>
        words.Subtract(end, words.Multiply(words.Add(ordinal, words.Literal(1)), words.Literal(MethodDirectory.Fields)));

    internal readonly struct View<T, TOps>(TOps graph, ReadOnlySpan<T> header) where TOps : IIndexedWords<T>
    {
        internal TOps Graph => graph;
        internal T Prior { get; } = header[0];
        internal T Count { get; } = header[1];
        internal T End { get; } = header[2];
        internal T ProtectedCalls { get; } = header[3];
    }

    private readonly struct CheckMethod<T, TOps>(TOps words, TOps graph, T end, T count, T limit)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint value) => words.Literal(value);
        public void Apply(T ordinal, scoped Span<T> state)
        {
            T zero = C(0), one = C(1), entry = Entry(words, end, ordinal);
            T token = graph.Load(entry);
            T start = graph.Load(words.Add(entry, C(2))), length = graph.Load(words.Add(entry, C(3)));
            T tokenOk = words.IfEqual(words.And(token, C(0xff000000)), C(0x06000000),
                words.IfEqual(words.And(token, C(0xffffff)), zero, zero, one), zero);
            T checkedLength = words.IfFits(start, length, one, limit, tokenOk, zero);
            T valid = words.IfEqual(state[1], start, words.IfEqual(length, zero, zero, checkedLength), zero);
            T active = words.IfEqual(state[0], zero, one, zero);
            T bad = words.IfEqual(valid, one, zero, active);
            state[0] = words.IfEqual(bad, one, C(InvalidDirectory), state[0]);
            state[1] = words.IfEqual(valid, one, words.Add(start, length), state[1]);
            state[2] = words.IfEqual(bad, one, token, state[2]);
            T shape = graph.Load(words.Add(entry, one));
            words.Fold(words.IfEqual(words.And(active, valid), one, length, zero), state,
                new CheckCalls<T, TOps>(words, graph, start, end, count, token, shape));
        }
    }

    private readonly struct CheckCalls<T, TOps>(TOps words, TOps graph, T start, T end, T count, T caller, T callerShape)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint value) => words.Literal(value);
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T row = words.Multiply(words.Add(start, pc), C(SsaRows.Stride));
            T active = words.IfEqual(graph.Load(row), C(ResidentOps.Call), one, zero);
            words.Fold(active, state, new CheckCall<T, TOps>(words, graph, row, pc, end, count, caller, callerShape));
        }
    }

    private readonly struct CheckCall<T, TOps>(TOps words, TOps graph, T row, T pc, T end, T count, T caller, T callerShape)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint value) => words.Literal(value);
        public void Apply(T unused, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T live = graph.Load(words.Add(row, C(SsaRows.In)));
            T selected = graph.Load(words.Add(row, C(SsaRows.High)));
            T target = words.Subtract(selected, one);
            T inRange = words.IfLess(target, count, one, zero);
            T entry = Entry(words, end, words.IfEqual(inRange, one, target, zero));
            var (shape, substitution, forwarded) = SsaRows.BindCallShape(words,
                graph.Load(words.Add(row, C(SsaRows.Arity))), callerShape);
            T legal = words.IfEqual(substitution, zero, words.IfEqual(forwarded, one, zero, inRange), inRange);
            T calleeShape = words.And(graph.Load(words.Add(entry, one)), C(SsaRows.CallShapeMask));
            T matches = words.IfEqual(shape, calleeShape, legal, zero);
            T requested = graph.Load(words.Add(row, C(SsaRows.Literal)));
            T declared = words.IfEqual(requested, graph.Load(entry), matches, zero);
            T missing = words.IfEqual(declared, one, zero, words.IfEqual(live, zero, zero, one));
            T first = words.IfEqual(state[0], zero, missing, zero);
            state[0] = words.IfEqual(first, one, C(UndeclaredCall), state[0]);
            words.Fold(first, state, new Miss<T>(caller, pc, requested, shape, selected));
        }
    }

    private readonly struct Miss<T>(T caller, T pc, T requested, T shape, T selected) : IRowStep<T>
    {
        public void Apply(T unused, scoped Span<T> state)
        {
            state[2] = caller;
            state[3] = pc;
            state[4] = requested;
            state[5] = shape;
            state[6] = selected;
        }
    }
}
