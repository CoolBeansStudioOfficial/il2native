using System.Runtime.CompilerServices;
using static Il2Native.Compiler.Resident.ResidentOps;

namespace Il2Native.Compiler.Resident;

// Physically packed bodies stay in scan order. The semantic id is a dense
// rank of (canonical module, local MethodDef RID, closed substitution).
// Output rows are keyed by body ordinal until linked; all analysis identities
// use the inverse rank. No heap address, worker order or host sort is used.
internal static class ResidentMethodIds
{
    internal const int OrdinalStride = 4, InverseField = 3; // module, method key, ordinal by id, id by ordinal

    internal static int Width(int methods) => checked(OrdinalStride * methods);

    [InlineArray(3)]
    private struct OrderState<T> { private T first; }

    internal static T Define<T, TOps>(TOps dst, TOps graph, TOps modules, int moduleCount, T end, T count)
        where TOps : IIndexedWords<T>
    {
        T zero = dst.Literal(0), one = dst.Literal(1);
        OrderState<T> st = default;
        for (int i = 0; i < 3; i++) st[i] = zero;
        dst.Fold(count, st, new Keys<T, TOps>(dst, graph, modules, moduleCount, end));
        T sort = dst.IfEqual(st[2], zero, zero, count);
        dst.Fold(dst.ShiftRight(sort, 1), st, new Heapify<T, TOps>(dst, sort));
        dst.Fold(dst.IfEqual(sort, zero, zero, dst.Subtract(sort, one)), st, new Extract<T, TOps>(dst, sort));
        st[0] = st[1] = st[2] = zero;
        dst.Fold(count, st, new Invert<T, TOps>(dst));
        return st[2];
    }

    internal static T Stable<T, TOps>(TOps rows, T physical) where TOps : IIndexedWords<T> =>
        rows.Load(At(rows, physical, InverseField));

    private static T At<T, TOps>(TOps op, T ordinal, uint field) where TOps : IWordOps<T> =>
        op.Add(op.Multiply(ordinal, op.Literal(OrdinalStride)), op.Literal(field));

    internal static T Physical<T, TOps>(TOps rows, T sorted) where TOps : IIndexedWords<T> =>
        rows.Load(At(rows, sorted, 2));

    private static T Less<T, TOps>(TOps rows, T am, T ak, T bm, T bk) where TOps : IWordOps<T>
    {
        T zero = rows.Literal(0), one = rows.Literal(1);
        return rows.IfEqual(am, bm, rows.IfLess(ak, bk, one, zero), rows.IfLess(am, bm, one, zero));
    }

    private static T Before<T, TOps>(TOps rows, T a, T b) where TOps : IIndexedWords<T> =>
        Less(rows, rows.Load(At(rows, a, 0)), rows.Load(At(rows, a, 1)),
            rows.Load(At(rows, b, 0)), rows.Load(At(rows, b, 1)));

    private readonly struct Keys<T, TOps>(TOps dst, TOps graph, TOps modules, int moduleCount, T end)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        private T C(uint n) => dst.Literal(n);
        public void Apply(T ordinal, scoped Span<T> st)
        {
            T entry = dst.Subtract(end, dst.Multiply(dst.Add(ordinal, C(1)), C(MethodQueue.Fields)));
            T rid = dst.And(graph.Load(entry), C(0xffffff));
            T module = C(0), local = rid;
            if (moduleCount != 0)
            {
                OrderState<T> best = default;
                best[0] = C(0);
                best[1] = C((uint)moduleCount);
                best[2] = C((uint)(System.Numerics.BitOperations.Log2((uint)moduleCount) + 1));
                dst.Fold(best[2], best, new FindModule<T, TOps>(dst, modules, rid), 2);
                T scope = dst.Multiply(dst.Subtract(best[0], C(1)), C(CanonicalModules.Width));
                module = modules.Load(dst.Add(scope, C(1)));
                local = dst.Subtract(rid, modules.Load(scope));
            }
            T shape = dst.And(graph.Load(dst.Add(entry, C(1))), C(IntegerGraph.CallSubstitutionMask));
            T key = dst.Or(dst.ShiftLeft(local, 8), dst.ShiftRight(shape, 16));
            st[2] = dst.Or(st[2], Less(dst, module, key, st[0], st[1]));
            st[0] = module;
            st[1] = key;
            dst.Store(At(dst, ordinal, 0), module, C(1));
            dst.Store(At(dst, ordinal, 1), key, C(1));
            dst.Store(At(dst, ordinal, 2), ordinal, C(1));
        }
    }

    private readonly struct FindModule<T, TOps>(TOps op, TOps modules, T rid)
        : IRowStep<T> where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> best)
        {
            T mid = op.ShiftRight(op.Add(best[0], best[1]), 1);
            T row = op.Multiply(mid, op.Literal(CanonicalModules.Width));
            T basis = modules.Load(row), zero = op.Literal(0), one = op.Literal(1);
            T fits = op.IfLess(basis, rid, one, zero);
            best[0] = op.IfEqual(fits, one, op.Add(mid, one), best[0]);
            best[1] = op.IfEqual(fits, one, best[1], mid);
            best[2] = op.IfEqual(best[0], best[1], zero, best[2]);
        }
    }

    private readonly struct Heapify<T, TOps>(TOps rows, T count) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> unused)
        {
            T node = rows.Subtract(rows.ShiftRight(count, 1), rows.Add(index, rows.Literal(1)));
            Sift(rows, node, count);
        }
    }

    private readonly struct Extract<T, TOps>(TOps rows, T count) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T index, scoped Span<T> unused)
        {
            T zero = rows.Literal(0), one = rows.Literal(1);
            T last = rows.Subtract(count, rows.Add(index, one));
            T first = Physical(rows, zero), value = Physical(rows, last);
            rows.Store(At(rows, last, 2), first, one);
            rows.Store(At(rows, zero, 2), value, one);
            Sift(rows, zero, last);
        }
    }

    private static void Sift<T, TOps>(TOps rows, T node, T count) where TOps : IIndexedWords<T>
    {
        OrderState<T> state = default;
        state[0] = node;
        state[1] = rows.Literal(31);
        state[2] = Physical(rows, node);
        rows.Fold(state[1], state, new Descend<T, TOps>(rows, count), 1);
        rows.Store(At(rows, state[0], 2), state[2], rows.Literal(1));
    }

    private readonly struct Descend<T, TOps>(TOps rows, T count) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T i, scoped Span<T> st)
        {
            T zero = rows.Literal(0), one = rows.Literal(1);
            T left = rows.Add(rows.ShiftLeft(st[0], 1), one);
            T right = rows.Add(left, one);
            T hasLeft = rows.IfLess(left, count, one, zero);
            T a = Physical(rows, rows.IfEqual(hasLeft, one, left, zero));
            T b = Physical(rows, rows.IfLess(right, count, right, zero));
            T useRight = rows.IfLess(right, count, Before(rows, a, b), zero);
            T child = rows.IfEqual(useRight, one, b, a);
            T next = rows.IfEqual(useRight, one, right, left);
            T descend = rows.And(hasLeft, Before(rows, st[2], child));
            rows.Store(At(rows, st[0], 2), child, descend);
            st[0] = rows.IfEqual(descend, one, next, st[0]);
            st[1] = rows.IfEqual(descend, one, st[1], zero);
        }
    }

    private readonly struct Invert<T, TOps>(TOps rows) : IRowStep<T>
        where TOps : IIndexedWords<T>
    {
        public void Apply(T id, scoped Span<T> st)
        {
            T zero = rows.Literal(0), one = rows.Literal(1);
            T ordinal = Physical(rows, id);
            T module = rows.Load(At(rows, ordinal, 0)), key = rows.Load(At(rows, ordinal, 1));
            T match = rows.IfEqual(module, st[0], rows.IfEqual(key, st[1], one, zero), zero);
            st[2] = rows.Or(st[2], rows.IfEqual(id, zero, zero, match));
            st[0] = module;
            st[1] = key;
            rows.Store(At(rows, ordinal, InverseField), id, one);
        }
    }
}
