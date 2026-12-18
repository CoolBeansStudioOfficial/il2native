using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.IntegerGraph;

namespace Il2Native.Compiler.Resident;

// Region proof for nonescaping arrays of scalars. The allocating invocation,
// not a mutable local, owns storage. All aliases borrow from that invocation.
// The entire closed call graph is checked: no return, element write, or
// unverified call may carry a reference out of the region. Recursion nests
// regions. Every normal and fault exit must restore the same entry mark.
internal static class FrameOwnership
{
    internal const uint Escape = 18, RepeatedAllocation = 19;
    private const int Error = 0, Owns = 1, Managed = 2, LowestTarget = 3;
    // A repeated site may restart the region only if no reference survives
    // the restart. Mode 2 instructs lowering to restore before allocation.
    internal const uint Rewind = 2;
    private const int Sites = 4, Stores = 5, Overwrites = 6, Repeated = 7, Carried = 8;
    [InlineArray(9)]
    private struct Proof<T> { private T first; }

    [InlineArray(2)]
    private struct Walk<T> { private T first; }

    internal static (T Error, T Mode, T Managed) Verify<T, TOps>(TOps op, T graph, T length, T methods)
        where TOps : IIndexedWords<T>
    {
        Proof<T> proof = default;
        proof[Error] = proof[Owns] = proof[Managed] = op.Literal(0);
        proof[LowestTarget] = length;
        for (int i = Sites; i <= Carried; i++) proof[i] = op.Literal(0);
        op.Fold(length, proof, new Inspect<T, TOps>(op, graph, length, methods));
        T zero = op.Literal(0), one = op.Literal(1);
        // Calls may borrow, but cannot retain a reference. A single stloc
        // immediately following the only allocation kills the former binding
        // on every successful path. Failure unwinds without handlers.
        T safe = op.IfEqual(proof[Stores], zero, one,
            op.IfEqual(proof[Stores], one, proof[Overwrites], zero));
        safe = op.IfEqual(proof[Sites], one, safe, zero);
        safe = op.IfEqual(proof[Carried], zero, safe, zero);
        T invalid = op.IfEqual(safe, one, zero, proof[Repeated]);
        T error = op.IfEqual(invalid, one, op.Literal(RepeatedAllocation), proof[Error]);
        T mode = op.IfEqual(proof[Repeated], one, op.Literal(Rewind), proof[Owns]);
        return (error, mode, proof[Managed]);
    }

    private readonly struct Inspect<T, TOps>(TOps op, T graph, T length, T methods) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        private T C(uint value) => op.Literal(value);
        private T Read(T row, uint field) => op.Load(op.Add(row, C(field)));
        public void Apply(T index, scoped Span<T> proof)
        {
            T zero = C(0), one = C(1);
            T pc = op.Subtract(op.Subtract(length, one), index);
            T row = op.Add(graph, op.Multiply(pc, C(Stride)));
            T depth = Read(row, In);
            T kind = op.IfEqual(depth, zero, zero, Read(row, Kind));
            // In reverse order, an edge from the suffix into the prefix may
            // revisit this site. Include every switch arm, not just default.
            T limit = proof[LowestTarget];
            for (uint field = First; field <= Second; field++)
            {
                T dest = op.Subtract(Read(row, field), one);
                limit = op.IfLess(dest, limit, dest, limit);
            }
            proof[LowestTarget] = op.IfEqual(depth, zero, proof[LowestTarget], limit);
            op.Fold(op.IfEqual(kind, C(Switch), Read(row, Literal), zero), proof, new Arm<T, TOps>(op, row));
            T owner = op.IfEqual(kind, C(NewArray), one, zero);
            T loop = op.IfLess(pc, proof[LowestTarget], zero, owner);
            proof[Repeated] = op.Or(proof[Repeated], loop);
            proof[Sites] = op.Add(proof[Sites], owner);
            T storage = Read(row, Storage);
            T store = op.IfEqual(kind, C(StoreLocal), one, op.IfEqual(kind, C(StoreArgument), one, zero));
            T reference = op.IfEqual(storage, C(IntegerSignatures.IntArray), store, zero);
            proof[Stores] = op.Add(proof[Stores], reference);
            T next = op.Subtract(Read(row, First), one);
            T successor = op.Add(graph, op.Multiply(next, C(Stride)));
            T overwrite = op.IfEqual(Read(successor, Kind), C(StoreLocal), owner, zero);
            proof[Overwrites] = op.Or(proof[Overwrites], overwrite);
            Walk<T> incoming = default;
            incoming[1] = zero;
            incoming[0] = Read(row, Top);
            op.Fold(op.IfEqual(loop, one, op.Subtract(depth, one), zero), incoming, new CarriedUse<T, TOps>(op, graph));
            proof[Carried] = op.Or(proof[Carried], incoming[1]);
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

    private readonly struct Arm<T, TOps>(TOps op, T row) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> proof)
        {
            T one = op.Literal(1);
            T arm = op.Add(row, op.Multiply(op.Add(i, one), op.Literal(Stride)));
            T dest = op.Subtract(op.Load(op.Add(arm, op.Literal(Literal))), one);
            proof[LowestTarget] = op.IfLess(dest, proof[LowestTarget], dest, proof[LowestTarget]);
        }
    }

    private readonly struct CarriedUse<T, TOps>(TOps op, T graph) : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> state)
        {
            T row = op.Add(graph, op.Multiply(op.Subtract(state[0], op.Literal(1)), op.Literal(Stride)));
            T type = op.Load(op.Add(row, op.Literal(ResultType)));
            state[1] = op.IfEqual(type, op.Literal(3), op.Literal(1), state[1]);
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
            T safe = op.Or(Is(Call), op.Or(Is(Pop), Is(ArrayLength)));
            safe = op.Or(safe, op.Or(Is(IfTrue), Is(IfFalse)));
            safe = op.Or(safe, op.Or(Is(Equal), op.Or(Is(BranchEqual), Is(BranchNe))));
            safe = op.IfEqual(storage, C(IntegerSignatures.IntArray),
                op.Or(safe, op.Or(Is(StoreLocal), Is(StoreArgument))), safe);
            safe = op.IfEqual(i, C(1), op.Or(safe, Is(LoadElement)), safe);
            safe = op.IfEqual(i, C(2), op.Or(safe, Is(StoreElement)), safe);
            T escape = op.IfEqual(type, C(3), op.IfEqual(safe, C(0), C(Escape), state[1]), state[1]);
            state[1] = op.IfEqual(state[0], C(0), C(Escape), escape);
            state[0] = op.Load(op.Add(row, C(Parent)));
        }
    }
}
