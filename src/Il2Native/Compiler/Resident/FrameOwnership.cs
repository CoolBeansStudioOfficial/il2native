using static Il2Native.Compiler.Resident.ResidentOps;
using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// Scalar arrays can cross method boundaries only through typed calls and returns. A call transfers protection
// for last-use stack arguments to the callee. Other live aliases remain
// protected by the caller's mark. Every exit restores the incoming mark.
internal static class FrameOwnership
{
    internal const uint Escape = 18, InvalidPlan = 19;
    private const int Error = 0, Owns = 1, Managed = 2, Wide = 3;
    internal const uint Preserve = 2;
    [InlineArray(4)]
    private struct Proof<T> { private T first; }

    [InlineArray(2)]
    private struct Walk<T> { private T first; }

    internal static (T Error, T Mode, T Managed) Verify<T, TOps>(TOps op, TOps plan, T start, T length, T methods, T args, T frame)
        where TOps : IIndexedWords<T>
    {
        Proof<T> proof = default;
        proof[Error] = proof[Owns] = proof[Managed] = op.Literal(0);
        proof[Wide] = op.Literal(0);
        op.Fold(length, proof, new Inspect<T, TOps>(op, plan, start, methods, args, frame));
        T zero = op.Literal(0), one = op.Literal(1);
        T mode = op.IfEqual(proof[Wide], one, op.Literal(Preserve), proof[Owns]);
        return (proof[Error],
            op.IfEqual(proof[Owns], zero, zero, mode), proof[Managed]);
    }

    private readonly struct Inspect<T, TOps>(TOps op, TOps plan, T start, T methods, T args, T frame) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint value) => op.Literal(value);
        private T Read(T row, uint field) => op.Load(op.Add(row, C(field)));
        public void Apply(T index, scoped Span<T> proof)
        {
            T zero = C(0), one = C(1);
            T graph = op.Multiply(start, C(Stride)), pos = op.Add(start, index);
            T row = op.Multiply(pos, C(Stride));
            T depth = Read(row, In);
            T kind = op.IfEqual(depth, zero, zero, Read(row, Kind));
            // Forwarders must protect incoming arguments across nested calls
            // even if they allocate no storage of their own.
            T owner = op.IfEqual(kind, C(NewArray), one, op.IfEqual(kind, C(Call), one, zero));
            // Check support along every outgoing edge. Only a definition can
            // supply a successor demand absent at entry. Every load must
            // have support even when its result immediately dies.
            T incoming = plan.Load(pos);
            T required = ReferenceLiveness.Successors(plan, op, start, row, kind);
            T slot = Read(row, Literal);
            T local = op.IfLess(op.Subtract(kind, C(LoadLocal)), C(2), one, zero);
            T bit = ReferenceLiveness.Bit(op, op.Add(slot, op.Multiply(local, args)));
            T reference = op.IfEqual(Read(row, Storage), C(IntegerSignatures.IntArray), bit, zero);
            T supply = op.IfEqual(kind, C(StoreLocal), reference, op.IfEqual(kind, C(StoreArgument), reference, zero));
            T demand = op.IfEqual(kind, C(LoadLocal), reference, op.IfEqual(kind, C(LoadArgument), reference, zero));
            required = op.Or(required, demand);
            T expected = op.Subtract(required, op.And(required, supply));
            T error = op.IfEqual(incoming, expected, proof[Error], C(InvalidPlan));
            proof[Error] = op.IfEqual(depth, zero, proof[Error], error);
            // Never truncate a root set. Retain the full region when the
            // compact mask cannot represent a method's register file.
            proof[Wide] = op.IfLess(C(33), op.Add(frame, depth), one, proof[Wide]);
            proof[Owns] = op.Or(proof[Owns], owner);
            T managed = op.IfLess(op.Subtract(kind, C(NewArray)), C(4), one, zero);
            proof[Managed] = op.Or(proof[Managed], managed);
            T target = op.Subtract(Read(row, High), one);
            T missing = op.IfLess(target, methods, zero, op.IfEqual(kind, C(Call), one, zero));
            proof[Error] = op.IfEqual(missing, one, C(Escape), proof[Error]);

            T produced = op.IfEqual(Read(row, ResultType), zero, zero, one);
            T consumed = op.Subtract(op.Add(depth, produced), Read(row, Out));
            Walk<T> use = default;
            use[0] = Read(row, Top);
            use[1] = proof[Error];
            op.Fold(op.IfEqual(depth, zero, zero, consumed), use,
                new Use<T, TOps>(op, graph, kind, Read(row, Storage)));
            proof[Error] = use[1];
        }
    }

    internal static T Roots<T, TOps>(TOps op, T graph, T depth, T top, T frame, T live)
        where TOps : IIndexedWords<T>
    {
        Walk<T> walk = default;
        walk[0] = top;
        walk[1] = live;
        op.Fold(depth, walk, new StackRoots<T, TOps>(op, graph, op.Add(frame, depth)));
        return walk[1];
    }

    private readonly struct StackRoots<T, TOps>(TOps op, T graph, T end) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> state)
        {
            T row = op.Add(graph, op.Multiply(op.Subtract(state[0], op.Literal(1)), op.Literal(Stride)));
            T type = op.Load(op.Add(row, op.Literal(ResultType)));
            T bit = ReferenceLiveness.Bit(op, op.Subtract(op.Subtract(end, i), op.Literal(1)));
            state[1] = op.IfEqual(type, op.Literal(3), op.Or(state[1], bit), state[1]);
            state[0] = op.Load(op.Add(row, op.Literal(Parent)));
        }
    }

    private readonly struct Use<T, TOps>(TOps op, T graph, T kind, T storage) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint n) => op.Literal(n);
        private T Is(uint n) => op.IfEqual(kind, C(n), C(1), C(0));
        public void Apply(T i, scoped Span<T> state)
        {
            T row = op.Add(graph, op.Multiply(op.Subtract(state[0], C(1)), C(Stride)));
            T type = op.Load(op.Add(row, C(ResultType)));
            // Protected leaves are admitted only for reference-free finally
            // plans. In other methods a consumed stack reference is discarded.
            T discard = op.Or(Is(Pop), Is(Leave));
            T safe = op.Or(Is(Call), op.Or(discard, Is(ArrayLength)));
            safe = op.Or(safe, op.Or(Is(IfTrue), Is(IfFalse)));
            safe = op.Or(safe, op.Or(Is(Equal), op.Or(Is(BranchEqual), Is(BranchNe))));
            safe = op.IfEqual(storage, C(IntegerSignatures.IntArray),
                op.Or(safe, op.Or(Is(Return), op.Or(Is(StoreLocal), Is(StoreArgument)))), safe);
            safe = op.IfEqual(i, C(1), op.Or(safe, Is(LoadElement)), safe);
            safe = op.IfEqual(i, C(2), op.Or(safe, Is(StoreElement)), safe);
            T escape = op.IfEqual(type, C(3), op.IfEqual(safe, C(0), C(Escape), state[1]), state[1]);
            state[1] = op.IfEqual(state[0], C(0), C(Escape), escape);
            state[0] = op.Load(op.Add(row, C(Parent)));
        }
    }
}
