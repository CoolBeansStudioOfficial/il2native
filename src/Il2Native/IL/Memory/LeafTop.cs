#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

// B11b (docs/design/SHIFT-5.md, ruling coord/shift-5 221802, rule 4 "boxes from a type id"): the leaf-Top kind of an unknown
// set. LeafTop means "some box of a program value type with a type record, no reference fields, not Nullable`1; which one is
// unknown". It is not a set: a LeafTop variable's set is null (Top), as every other unknown one, and the kind is one bit beside
// it (State.LeafTop for a solve variable, MethodState.Leaf for a node's value). So every consumer that does not name LeafTop
// sees Top, and no dispatch, cast, type test, devirtualization or delegate answer changes. Only the consumers that ask what a
// value can REACH name it, each with a "// leaf-top:" comment, and the list is closed (a grep check waits for testing, step 3
// of docs/ROSTER.md section 1; `grep -rn "leaf-top" src/Il2Native/IL` lists them):
//   - Threads.cs, the type-level phase (ShareField): storing it in a shared slot shares the leaf types the slot admits and
//     saturates nothing (a leaf reaches nothing); the box's own counts stay as Top's (the box may move between threads).
//   - Threads.cs, the site-token phase (ShareSet, coord/shift-5 225254 (2)): a slot whose field is LeafTop shares the leaf tokens
//     its declared cone admits (LeafTokensUnder: AllLeaf through TokenType) and saturates nothing. The fact is the type solve's
//     (FieldLeafTop): both solves see the same stores, so a field the type solve holds only leaf boxes in holds only their tokens.
//   - Groups.cs: a slot that holds it has edges to the leaf types its declared type admits, none of which has an edge out.
//   - TypeSets.cs: the propagation itself (Write, the evaluation loop), not a consumer.
// The root: the result of RuntimeHelpers.InternalBoxValue, Rt.Take<object>(Rt.AllocObject(off + size, id)), InternalBox's value
// branch (and BoxValueType's box). It runs only for a value type's id (InternalBox's reference branch returns before it; its
// other callers box an enum's or a value type's data) and throws for a struct with references or a Nullable`1 (Flags2), so the
// box is a leaf. The kind moves only along moves of the value: a call's result from the
// callees' returns (a pass-through's arguments too), a phi, a local's load from its stores, and a return, a store or an
// argument from the value moved. Anything else that is unknown is plain Top.
// The joins: LeafTop with LeafTop is LeafTop; with a known set it stays LeafTop when every member passes the leaf test, else
// Top; with Top it is Top. A join of known leaf sets that passes the cap is LeafTop too (it replaces only the fall to Top:
// under the cap the set stays exact). The test is a pure type property, so the joins are order-free, and the kind only ever
// goes from LeafTop to Top (monotone).
// Off: IL2NATIVE_NO_ROOT_TYPEIDS=1 (or IL2NATIVE_NO_TYPE_ROOTS=1): no root, so no variable is LeafTop (InternalBox's value
// branch is Top, as before). Not propagated in the site-token solve, whose ids are tokens: its consumer reads the type solve's.
public sealed partial class ProgramSolution
{
    static readonly bool s_noRootTypeIds = s_noTypeRoots || Environment.GetEnvironmentVariable("IL2NATIVE_NO_ROOT_TYPEIDS") == "1";

    bool[]? _isLeafBox;
    TypeDesc[]? _leafBoxOf;
    IdSet? _leafIds;

    bool LeafTopOn => !s_noRootTypeIds && !_tokMode;

    /// <summary>The leaf test: a value type with no reference fields, not Nullable`1 (a box of it holds no reference).</summary>
    static bool IsLeafBoxType(TypeDesc t) =>
        t.IsValueType && !t.IsByRef && !t.IsPointer && !t.IsFunctionPointer && !t.IsNullable && t is DefType { ContainsGCPointers: false };

    bool[] LeafBoxes()
    {
        if (_isLeafBox != null && ReferenceEquals(_leafBoxOf, _all)) return _isLeafBox;
        var all = _all!;
        var r = new bool[all.Length];
        var ids = new List<int>();
        for (int i = 0; i < all.Length; i++) if (IsLeafBoxType(all[i])) { r[i] = true; ids.Add(i); }
        _leafBoxOf = all;
        _leafIds = Pool.OfSorted([.. ids]);
        return _isLeafBox = r;
    }

    /// <summary>Every member of a known set passes the leaf test (a pseudo-type or a token never does).</summary>
    bool AllLeaf(IdSet s)
    {
        var leaf = LeafBoxes();
        foreach (int i in s.Items) if (i >= leaf.Length || !leaf[i]) return false;
        return true;
    }

    /// <summary>A value joined into a LeafTop (or into a set that passes the cap) keeps it LeafTop: a known set of leaves, or an
    /// unknown value whose node is LeafTop.</summary>
    bool LeafOk(IdSet? add, Node? src) => add is { } a ? AllLeaf(a) : src != null && IsLeafNode(src);

    /// <summary>A solve variable is LeafTop, or known and all leaves.</summary>
    bool LeafOkVar(State st, int id) => st.Sets[id] is { } s ? AllLeaf(s) : st.LeafTop.Contains(id);

    /// <summary>The value of a node of the method being evaluated is LeafTop.</summary>
    bool IsLeafNode(Node n)
    {
        var ms = _curState;
        if (ms == null || n.Kind != VK.Ref || n.Id >= ms.Dense.Length) return false;
        int d = ms.Dense[n.Id];
        return d > 0 && ms.Leaf[d - 1];
    }

    /// <summary>A node whose value is unknown is LeafTop: the root, or a move of LeafTop values (the cases of Value that only
    /// read the variables and values named here). Called with the same reads Value made, so its method runs again when they
    /// change.</summary>
    bool NodeLeaf(MethodDesc m, Body body, Node n, State st, Func<Node, IdSet?> of, MethodState ms)
    {
        if (!LeafTopOn) return false;
        bool ValueOk(Node a) => of(a) is { } s ? AllLeaf(s) : IsLeafNode(a);
        switch (n.Op)
        {
            case Opc.Phi:
                foreach (var a in n.A) if (!ValueOk(a)) return false;
                return true;
            case Opc.VarLd:
            {
                int slot = (int)n.I;
                if (ms.Taken.Contains(slot) || body.Vars[slot].ArgIndex >= 0) return false;
                if (ms.SlotStores.TryGetValue(slot, out var stores)) foreach (var x in stores) if (!ValueOk(x)) return false;
                return true;
            }
            case Opc.Call when n.X is MethodDesc cm:
            {
                if (IsInternalBoxValue(m, cm, n)) return true;
                if (IsIntrinsic(m, cm) || RefSlotApi(cm) != null || ArraysApi(cm) != null || IsBorrowObject(cm) || cm.OwningType.IsDelegate) return false;
                if ((CallKind)n.Sub == CallKind.Direct) return CallResultLeaf(st, cm, n, ValueOk);
                foreach (var t in TargetsOver(cm, n.A.Length > 0 ? n.A[0] : null, of)) if (!CallResultLeaf(st, t, n, ValueOk)) return false;
                return true;
            }
            default: return false;
        }
    }

    /// <summary>CallResult's reads, LeafTop or leaves: the return the call reads and the arguments a pass-through returns.</summary>
    bool CallResultLeaf(State st, MethodDesc target, Node call, Func<Node, bool> valueOk)
    {
        if (PassThrough(target) is { } ps)
        {
            bool all = true;
            foreach (int p in ps) if (p >= call.A.Length || call.A[p].Kind != VK.Ref) { all = false; break; }
            if (all)
            {
                if (!LeafOkVar(st, VarId(st, new Var(VarKind.Ret, target, 1, default)))) return false;
                foreach (int p in ps) if (!valueOk(call.A[p])) return false;
                return true;
            }
        }
        return LeafOkVar(st, VarId(st, new Var(VarKind.Ret, target, 0, default)));
    }

    /// <summary>The root: Rt.Take&lt;object&gt;(Rt.AllocObject(...)) in RuntimeHelpers.InternalBoxValue.</summary>
    static bool IsInternalBoxValue(MethodDesc m, MethodDesc cm, Node n) =>
        m.GetName() == "InternalBoxValue" && m.OwningType is MetadataType { } rh && rh.GetName() == "RuntimeHelpers" && rh.GetNamespace() == "System.Runtime.CompilerServices"
        && cm.GetName() == "Take" && cm.HasInstantiation && cm.Instantiation[0].IsObject && IsRt(cm.OwningType)
        && n.A.Length == 1 && n.A[0] is { Op: Opc.Call, X: MethodDesc alloc } && alloc.GetName() == "AllocObject" && IsRt(alloc.OwningType);

    static bool IsRt(TypeDesc t) => t is MetadataType { } rt && rt.GetName() == "Rt" && rt.GetNamespace() == "Il2Native.Runtime";

    // ---- what the consumers that name LeafTop ask

    /// <summary>A key's holds (HoldsSet: the key and the slots it may alias) are LeafTop: unknown, and every part LeafTop or
    /// leaves. False when the holds are known, or Top.</summary>
    internal bool KeyLeafTop(MemKey k)
    {
        if (!LeafTopOn || !TypeSetsSolved || _ts is not { } st) return false;
        bool frozen = IsFrozen(st);
        var v = new Var(VarKind.Key, null, 0, k);
        int id = frozen ? (st.Ids.TryGetValue(v, out int x) ? x : -1) : VarId(st, v);
        IdSet? acc = id >= 0 ? st.Sets[id] : InitOf(st, v);
        bool leaf = id >= 0 ? LeafOkVar(st, id) : acc is { } a0 && AllLeaf(a0);
        if (!leaf) return false;
        foreach (int s in frozen ? FrozenAliases(st, id, k) : AliasesOf(st, id))
        {
            if (!LeafOkVar(st, s)) return false;
            acc = acc is { } p && st.Sets[s] is { } q ? Pool.Join(p, q) : null;
        }
        return acc == null || CapCount(acc.Value) > s_cap;
    }

    /// <summary>A field's holds are LeafTop (FieldHolds is null, and what it holds is a leaf box).</summary>
    public bool FieldLeafTop(FieldDesc f) => KeyLeafTop(FKey(f));

    /// <summary>The leaf box types a declared type admits (the types a LeafTop slot of that type may hold).</summary>
    public IEnumerable<TypeDesc> LeafBoxesUnder(TypeDesc declared)
    {
        var leaf = LeafBoxes();
        for (int i = 0; i < leaf.Length; i++) if (leaf[i] && _all![i].CanCastTo(declared)) yield return _all[i];
    }

    /// <summary>The site-token solve's ids a LeafTop slot of a declared type may hold (the token phase's ShareSet): the declared
    /// cone's tokens, a type's own and its sites', whose type passes the leaf test (AllLeaf through TokenType).</summary>
    internal IEnumerable<int> LeafTokensUnder(TypeDesc declared)
    {
        foreach (int c in TokenCone(declared)) if (IsLeafBoxType(TokenType(c))) yield return c;
    }

    /// <summary>The leaf box types, as the solve's ids.</summary>
    internal IdSet LeafIds { get { LeafBoxes(); return _leafIds!.Value; } }
}
