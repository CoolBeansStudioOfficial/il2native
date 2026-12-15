#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>
/// If-conversion, as LLVM does it for NativeAOT's code: a branch around a few pure operations whose results meet in a phi
/// becomes the operations done always and a `select`:
/// <code>
///   if (len == 3) sum++;     →     sum = select(len == 3, sum + 1, sum)
/// </code>
/// The branch on a value the data decides (a word's length in a list's walk) is mispredicted for a share of the nodes; the
/// select is a few instructions with none. Exact, for numbers only (no object reference, no struct): the operations moved
/// before the branch are the ones that cannot trap or have an effect (add, sub, mul, bitwise, shifts, comparisons,
/// conversions, no division, no checked arithmetic, no memory), at most MaxOps of them in the whole of both sides; the
/// blocks they were in go. Triangles (one side) and diamonds (two) whose join has no other predecessor. Run at lowering, after
/// the plugins read the program's branches.
/// </summary>
static class IfConversion
{
    const int MaxOps = 4;

    /// <summary>One run's state: who uses each value (built once, kept up to date), the phis the conversions cleared and the
    /// blocks they dropped (taken out of the lists once a pass). Linear in the body: a method of 65k `if (f) i++;` used to
    /// rescan every node for each conversion.</summary>
    sealed class State
    {
        public readonly Dictionary<FNode, List<FNode>> Users = new();
        public readonly HashSet<FNode> Dead = new();
        public readonly HashSet<FBlock> Dropped = new();
        public bool Edited;
        public void Use(FNode u)
        {
            foreach (var a in u.A)
            {
                if (a.IsNull) continue;
                if (!Users.TryGetValue(a, out var l)) Users[a] = l = [];
                l.Add(u);
            }
        }
    }

    public static void Run(FBody body)
    {
        var st = new State();
        st.Users.EnsureCapacity(body.ValueCount);
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) st.Use(n);
            foreach (var n in b.Code) st.Use(n);
        }
        for (bool changed = true; changed;)
        {
            changed = false;
            var snapshot = new List<FBlock>(body.Blocks);
            foreach (var p in snapshot)
                if (!st.Dropped.Contains(p) && Convert(body, p, st)) changed = true;
            if (st.Dropped.Count == 0) continue;
            body.Blocks.RemoveAll(st.Dropped.Contains);
            var regions = new HashSet<FRegion>();
            foreach (var s in st.Dropped)
                for (var r = s.Region; !r.IsNull; r = r.Parent)
                    if (regions.Add(r)) r.Blocks.RemoveAll(st.Dropped.Contains);
            st.Dropped.Clear();
        }
        if (st.Edited) body.Edited();
    }

    static bool Uses(FNode u, FNode v)
    {
        foreach (var a in u.A) if (a == v) return true;
        return false;
    }

    static bool IsNumber(VK k) => k is VK.I32 or VK.I64 or VK.F32 or VK.F64;

    /// <summary>A side block: its one predecessor is p, its one successor m, its code only pure numeric operations then the jump.</summary>
    static bool Side(FBlock s, FBlock p, FBlock m, out List<FNode> ops)
    {
        ops = [];
        if (s.Preds.Count != 1 || s.Preds[0] != p || s.Succs.Count != 1 || s.Succs[0] != m || s.Phis.Count != 0 || s.Region != p.Region) return false;
        var term = s.TermOrNull;
        if (term is not { Op: Opc.Br }) return false;
        foreach (var n in s.Code)
        {
            if (n == term) break;
            if (!IsPure(n)) return false;
            ops.Add(n);
        }
        return true;
    }

    static bool IsPure(FNode n) => n.Op switch
    {
        Opc.Const => IsNumber(n.Kind),
        Opc.Bin => IsNumber(n.Kind) && !n.Ovf && (BinOp)n.Sub is not (BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn),
        Opc.Un => IsNumber(n.Kind),
        Opc.Cmp => n.Kind == VK.I32,
        Opc.Conv => IsNumber(n.Kind) && !n.Ovf,
        Opc.Select => IsNumber(n.Kind),
        _ => false,
    };

    static bool Convert(FBody body, FBlock p, State st)
    {
        if (p.TermOrNull is not { Op: Opc.BrIf } term || p.Succs.Count != 2 || term.ArgCount != 1) return false;
        var s0 = p.Succs[0]; var s1 = p.Succs[1];
        if (s0 == s1) return false;
        FBlock m;
        List<FNode> ops0 = [], ops1 = [];
        bool t0, t1;
        // (a triangle: one side is the join itself; a diamond: both sides go to it)
        if (s0.Succs.Count == 1 && s0.Succs[0] == s1) { m = s1; t0 = Side(s0, p, m, out ops0); t1 = false; if (!t0) return false; }
        else if (s1.Succs.Count == 1 && s1.Succs[0] == s0) { m = s0; t1 = Side(s1, p, m, out ops1); t0 = false; if (!t1) return false; }
        else if (s0.Succs.Count == 1 && s1.Succs.Count == 1 && s0.Succs[0] == s1.Succs[0] && s0.Succs[0] != p)
        {
            m = s0.Succs[0];
            t0 = Side(s0, p, m, out ops0); t1 = Side(s1, p, m, out ops1);
            if (!t0 || !t1) return false;
        }
        else return false;
        if (ops0.Count + ops1.Count > MaxOps || m.Region != p.Region) return false;
        // (the join has no other predecessor, and its phis are numbers)
        int expected = (t0 ? 1 : 0) + (t1 ? 1 : 0) + (t0 && t1 ? 0 : 1);
        if (m.Preds.Count != expected || m.Phis.Count == 0) return false;
        foreach (var ph in m.Phis) if (!IsNumber(ph.Kind) || ph.ArgCount != m.Preds.Count) return false;
        // (the values the sides compute are used in the join's phis only)
        var moved = new HashSet<FNode>(ops0);
        foreach (var n in ops1) moved.Add(n);
        foreach (var v in moved)
            if (st.Users.TryGetValue(v, out var users))
                foreach (var u in users)
                    if (!moved.Contains(u) && !st.Dead.Contains(u) && Uses(u, v) && !m.Phis.Contains(u)) return false;
        var sideOf = new Dictionary<FBlock, bool>();  // pred of m -> is it the "true" way
        if (t0 && t1) { sideOf[s0] = true; sideOf[s1] = false; }
        else if (t0) { sideOf[s0] = true; sideOf[p] = false; }
        else { sideOf[s1] = false; sideOf[p] = true; }
        // (the joint's predecessors are exactly those)
        foreach (var q in m.Preds) if (!sideOf.ContainsKey(q)) return false;
        if (sideOf.Count != m.Preds.Count) return false;

        int at = p.Code.IndexOf(term);
        // (from here the body changes, whatever the result: Body.Edited)
        st.Edited = true;
        // the operations of both sides, in P before the branch
        foreach (var n in ops0) { n.Block = p; p.Code.Insert(at++, n); }
        foreach (var n in ops1) { n.Block = p; p.Code.Insert(at++, n); }
        var selects = new List<(FNode phi, FNode sel)>();
        foreach (var ph in m.Phis)
        {
            FNode? vTrue = null, vFalse = null;
            for (int k = 0; k < m.Preds.Count; k++)
                if (sideOf[m.Preds[k]]) vTrue = ph.A[k]; else vFalse = ph.A[k];
            if (vTrue is not { } vt || vFalse is not { } vf) return false;
            var sel = body.Make(Opc.Select, ph.Kind, p, [term.A[0], vt, vf], st: ph.SType, type: ph.Type);
            selects.Add((ph, sel));
        }
        foreach (var (_, sel) in selects) { p.Code.Insert(at++, sel); st.Use(sel); }
        // the phis' uses are the selects'
        var map = new Dictionary<FNode, FNode>();
        foreach (var (ph, sel) in selects) map[ph] = sel;
        foreach (var (ph, _) in selects)
        {
            if (!st.Users.TryGetValue(ph, out var users)) continue;
            foreach (var u in users)
            {
                if (st.Dead.Contains(u)) continue;
                for (int i = 0; i < u.ArgCount; i++)
                    if (!u.A[i].IsNull && map.TryGetValue(u.A[i], out var r))
                    {
                        u.A.Set(i, r);
                        if (!st.Users.TryGetValue(r, out var l)) st.Users[r] = l = [];
                        l.Add(u);
                    }
            }
        }
        foreach (var ph in m.Phis) st.Dead.Add(ph);
        m.Phis.Clear();
        // the branch becomes a jump to the join; the side blocks are gone
        term.Op = Opc.Br; term.A.Clear();
        p.Succs.Clear(); p.Succs.Add(m);
        m.Preds.Clear(); m.Preds.Add(p);
        if (t0) st.Dropped.Add(s0);
        if (t1) st.Dropped.Add(s1);
        return true;
    }
}
