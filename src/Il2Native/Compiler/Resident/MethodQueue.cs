using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// Graphs grow from the front in IL byte units. A FIFO directory at the back
// records token, arity, start and length in deterministic first-use order.
// The final word publishes its length only after successful traversal.
internal static class MethodQueue
{
    internal const int Fields = 4;
    internal static int Width(int bytes) => checked(bytes * (Stride + Fields) + 1);
    private const int Tail = 0, Used = 1, Error = 2, Fresh = 3;
    [InlineArray(10)]
    private struct State<T> { private T first; }
    [InlineArray(8)]
    private struct Row<T> { private T first; }

    internal static (T Status, T Instructions, T Reached, T Edges, T LastOffset, T ConstantShape, T Value)
        Import<T, TOps, TSource>(TOps op, TSource image, ReadOnlySpan<T> metadata, ReadOnlySpan<T> info,
            ReadOnlySpan<T> headers, ReadOnlySpan<T> raw)
        where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        T zero = op.Literal(0), one = op.Literal(1);
        T capacity = op.Literal((uint)((op.Capacity - 1) / (Stride + Fields)));
        T end = op.Literal((uint)(op.Capacity - 1));
        T first = op.Subtract(end, op.Literal(Fields));
        op.Store(first, info[3], one);
        op.Store(op.Add(first, one), zero, one);
        State<T> state = default;
        for (int i = 0; i < 10; i++) state[i] = zero;
        state[Tail] = op.IfEqual(info[3], zero, zero, one);
        op.Fold(capacity, state, new Process<T, TOps, TSource>(op, image, metadata, info, headers, raw,
            capacity, first), tailSlot: Tail);
        op.Store(end, state[Tail], one);
        return (state[Error], state[4], state[5], state[6], state[7], state[8], state[9]);
    }

    private readonly ref struct Process<T, TOps, TSource>(TOps op, TSource source, ReadOnlySpan<T> metadata,
        ReadOnlySpan<T> info, ReadOnlySpan<T> headers, ReadOnlySpan<T> raw, T capacity, T first)
        : IRowStep<T> where TOps : IIndexedWords<T> where TSource : IByteSlice<T>, allows ref struct
    {
        private readonly TSource image = source;
        private readonly ReadOnlySpan<T> methods = metadata, data = info, header = headers, entry = raw;
        private T C(uint n) => op.Literal(n);

        public void Apply(T head, scoped Span<T> state)
        {
            T zero = C(0), one = C(1);
            T slot = op.Subtract(first, op.Multiply(head, C(Fields)));
            T token = op.Load(slot), args = op.Load(op.Add(slot, one));
            Row<T> selected = default, body = default;
            DependencyMethod.Define(op, image, methods, op.IfEqual(head, zero, zero, token), selected);
            EntryBody.Define(op, image, header, selected, body);
            for (int i = 0; i < 8; i++) body[i] = op.IfEqual(head, zero, entry[i], body[i]);

            var locals = IntegerSignatures.Locals(op, image, methods, data, body[5], body[7]);
            T start = state[Used], available = op.Subtract(capacity, start);
            T offset = op.Multiply(start, C(Stride));
            var window = new WordWindow<T, TOps>(op, offset, op.Multiply(available, C(Stride)));
            var graph = IntegerGraph.Import<T, WordWindow<T, TOps>, TSource>(window, image, body, args,
                locals.Count, methods, data, available);
            T error = op.IfEqual(locals.Status, zero, graph.Status, locals.Status);
            error = op.IfEqual(body[3], zero, C(IntegerSignatures.Unsupported), error);
            error = op.IfEqual(body[6], zero, error, C(IntegerSignatures.Unsupported));
            error = op.IfEqual(body[0], zero, error, body[0]);

            // Root initializer dependencies are published in the following map.
            // Never close over a callee with unresolved initializer effects.
            Row<T> layout = default, summary = default, dependencies = default;
            data[8..].CopyTo(layout);
            layout[7] = op.And(token, C(0xffffff));
            summary[0] = error;
            summary[1] = head;
            EntryDependencies.Define(op, image, methods, layout, summary, dependencies[..4]);
            T pending = op.IfEqual(op.Or(dependencies[1], dependencies[2]), zero, zero, C(11));
            T dependency = op.IfEqual(dependencies[0], zero, pending, dependencies[0]);
            state[Error] = op.IfEqual(error, zero, dependency, error);

            state[4] = op.IfEqual(head, zero, graph.Instructions, state[4]);
            state[5] = op.IfEqual(head, zero, graph.Reached, state[5]);
            state[6] = op.IfEqual(head, zero, graph.Edges, state[6]);
            state[7] = op.IfEqual(head, zero, graph.LastOffset, state[7]);
            state[8] = op.IfEqual(head, zero, graph.ConstantShape, state[8]);
            state[9] = op.IfEqual(head, zero, graph.Value, state[9]);
            op.Store(op.Add(slot, C(2)), start, one);
            op.Store(op.Add(slot, C(3)), body[3], one);
            T size = op.IfEqual(state[Error], zero, body[3], zero);
            state[Used] = op.Add(start, size);
            op.Fold(size, state, new Discover<T, TOps>(op, offset, capacity, first));
            state[Tail] = op.IfEqual(state[Error], zero, state[Tail], zero);
        }
    }

    private readonly struct Discover<T, TOps>(TOps op, T offset, T capacity, T first) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T pc, scoped Span<T> state)
        {
            T zero = op.Literal(0), one = op.Literal(1);
            T row = op.Add(offset, op.Multiply(pc, op.Literal(Stride)));
            T live = op.IfEqual(op.Load(op.Add(row, op.Literal(In))), zero, zero, one);
            T call = op.IfEqual(op.Load(row), op.Literal(Call), live, zero);
            T token = op.Load(op.Add(row, op.Literal(Literal)));
            state[Fresh] = call;
            op.Fold(op.IfEqual(call, zero, zero, state[Tail]), state, new Find<T, TOps>(op, first, token));
            T room = op.IfLess(state[Tail], capacity, one, zero);
            T append = op.And(room, state[Fresh]);
            T slot = op.Subtract(first, op.Multiply(state[Tail], op.Literal(Fields)));
            op.Store(slot, token, append);
            op.Store(op.Add(slot, one), op.Load(op.Add(row, op.Literal(Arity))), append);
            state[Tail] = op.Add(state[Tail], append);
            state[Error] = op.IfEqual(append, state[Fresh], state[Error], op.Literal(CapacityExceeded));
        }
    }

    private readonly struct Find<T, TOps>(TOps op, T first, T token) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            T slot = op.Subtract(first, op.Multiply(i, op.Literal(Fields)));
            state[Fresh] = op.IfEqual(op.Load(slot), token, op.Literal(0), state[Fresh]);
        }
    }
}
