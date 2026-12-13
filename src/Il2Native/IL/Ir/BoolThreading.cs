#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>
/// A condition materialized as 0 or 1 and then branched on, as a Debug build of C# writes `a &amp;&amp; b`, `a || b` and `!(a &amp;&amp; b)`
/// in an `if` (the value goes through a local, the branch tests the local):
/// <code>
///   P:  brfalse a → F      T: ... b ...; br M(b)       F: br M(0)       M: v = phi(b, 0); if (v) → X else Y
/// </code>
/// A predecessor whose phi input is a constant knows which way the branch goes, so its edge goes there directly (jump threading,
/// the edge from `F` straight to `Y`); what is left of M, the branch on the one remaining input, is the branch on `b` that a Release
/// build writes. A plugin reads the IR, and a program is the same program in either build: the conditions it sees (a gate, a path
/// condition, a solved timer) are the same ones. The rule is exact, for a block M that has one phi, whose other code is a pure
/// test of it (comparisons and operators over the phi and constants, used only there) ending in the branch: for each predecessor
/// whose input is a constant, the branch's way is computed and the edge is made to go to it. Nothing else of the program changes
/// (a value the phi has, no one else sees; the other blocks' dominance holds, the new edge's source dominated M).
/// </summary>
static class BoolThreading
{
    public static void Run(FBody body)
    {
        // (the blocks a pass takes away leave the list at the pass's end: a test of the list for each block was quadratic)
        var gone = new bool[body.BlockCount];
        var goneList = new List<int>();
        // (a node of M's pure test, by index: marked for one block's try, cleared after it)
        var pure = new bool[body.NodeCount];
        for (bool changed = true; changed;)
        {
            changed = false;
            var snapshot = body.Blocks.ToArray();
            foreach (var m in snapshot)
                if (!gone[m.Ix] && Thread(body, m, gone, goneList, pure)) changed = true;
            if (goneList.Count == 0) continue;
            body.Blocks.RemoveAll(b => gone[b.Ix]);
            foreach (int g in goneList) gone[g] = false;
            goneList.Clear();
        }
        FoldConstantBranches(body);
    }

    /// <summary>A branch on a pure test of constants only goes one way. It is what threading leaves when the import's facts took the
    /// other inputs of M's phi away (a BranchTo fact dropped a predecessor, the phi of one input is that input, RemoveTrivialPhis): the
    /// import without the facts threaded each constant input's edge past M, so the engine's evaluation of it never runs M's other way, and
    /// the import with the facts goes M's way only, the same blocks. The blocks no way reaches then leave (not the entry, nor a region's).</summary>
    static void FoldConstantBranches(FBody body)
    {
        bool folded = false;
        foreach (var b in body.Blocks)
        {
            var term = b.Term;
            if (term.IsNull || term.Op != Opc.BrIf || term.A.Count != 1 || b.Succs.Count != 2 || b.Succs[0] == b.Succs[1]) continue;
            if (Eval(term.A[0], default, 0) is not { } v) continue;
            int drop = v != 0 ? 1 : 0;
            var d = b.Succs[drop];
            int ix = d.Preds.IndexOf(b);
            if (ix < 0) continue;
            DropPred(d, ix);
            b.Succs.RemoveAt(drop);
            term.Op = Opc.Br; term.A.Clear();
            b.NoBranchFact = true;
            folded = true;
        }
        if (!folded) return;
        var heads = new bool[body.BlockCount];
        foreach (var x in body.Blocks) if (x.ILStart < 0) heads[x.Ix] = true;
        foreach (var r in body.Regions) if (!r.Entry.IsNull) heads[r.Entry.Ix] = true;
        var gone = new bool[body.BlockCount];
        var work = new Stack<FBlock>();
        foreach (var x in body.Blocks) if (x.Preds.Count == 0 && !heads[x.Ix]) work.Push(x);
        while (work.Count > 0)
        {
            var x = work.Pop();
            if (gone[x.Ix]) continue;
            gone[x.Ix] = true;
            foreach (var s in x.Succs)
            {
                int ix = s.Preds.IndexOf(x);
                if (ix < 0) continue;
                DropPred(s, ix);
                if (s.Preds.Count == 0 && !heads[s.Ix]) work.Push(s);
            }
        }
        body.Blocks.RemoveAll(b => gone[b.Ix]);
    }

    /// <summary>A block's predecessor ix leaves it, and its phis' input from it.</summary>
    static void DropPred(FBlock d, int ix)
    {
        d.Preds.RemoveAt(ix);
        foreach (var ph in d.Phis) ph.A.RemoveAt(ix);
    }

    /// <summary>The input at ix leaves a phi (none when it has no such input).</summary>
    static void DropInput(FNode ph, int ix) { if (ix < ph.A.Count) ph.A.RemoveAt(ix); }

    static bool Uses(FNode n, bool[] pure)
    {
        foreach (int a in n.A.Ixs) if (a >= 0 && pure[a]) return true;
        return false;
    }

    static bool Thread(FBody body, FBlock m, bool[] gone, List<int> goneList, bool[] pure)
    {
        if (m.Phis.Count != 1 || m.Succs.Count != 2 || m.Preds.Count < 2) return false;
        var p = m.Phis[0];
        if (p.Kind != VK.I32 || p.A.Count != m.Preds.Count) return false;
        var term = m.Term;
        if (term.IsNull || term.Op != Opc.BrIf) return false;
        var marked = new List<int>();
        try { return Thread(body, m, p, term, gone, goneList, pure, marked); }
        finally { foreach (int x in marked) pure[x] = false; }
    }

    static bool Thread(FBody body, FBlock m, FNode p, FNode term, bool[] gone, List<int> goneList, bool[] pure, List<int> marked)
    {
        // (M's code: pure nodes over the phi and constants, then the branch; nothing else uses them or the phi)
        void Mark(FNode n) { if (!pure[n.Ix]) { pure[n.Ix] = true; marked.Add(n.Ix); } }
        Mark(p);
        foreach (var n in m.Code)
        {
            if (n == term) break;
            if (n.Op is not (Opc.Const or Opc.Cmp or Opc.Un or Opc.Bin) || n.Kind != VK.I32 || n.Ovf) return false;
            foreach (var a in n.A) if (!(!a.IsNull && pure[a.Ix]) && a.Op != Opc.Const) return false;
            Mark(n);
        }
        if (term.A.Count != 1 || term.A[0].IsNull || !pure[term.A[0].Ix]) return false;
        foreach (var b in body.Blocks)
        {
            if (gone[b.Ix]) continue;
            if (b != m)
            {
                foreach (var n in b.Phis) if (Uses(n, pure)) return false;
                foreach (var n in b.Code) if (Uses(n, pure)) return false;
            }
            else foreach (var n in b.Code) if (!pure[n.Ix] && n != term && Uses(n, pure)) return false;
        }
        for (int k = 0; k < m.Preds.Count; k++)
        {
            var q = m.Preds[k];
            var c = p.A[k];
            if (c.IsNull || c.Op != Opc.Const || c.Kind != VK.I32 || CountOf(q.Succs, m) != 1 || q == m) continue;
            if (Eval(term.A[0], p, c.I) is not { } taken) continue;
            var t = m.Succs[taken != 0 ? 0 : 1];
            if (t == m || t.Preds.Contains(q) || q.Region != t.Region || q.Region != m.Region) continue;
            // (the edge Q → M becomes Q → T; T's phis get Q's input: what they have from M)
            int im = t.Preds.IndexOf(m);
            if (im < 0) continue;
            bool skip = false;
            foreach (var ph in t.Phis) if (ph.A.Count != t.Preds.Count) { skip = true; break; }
            if (skip) continue;
            foreach (var ph in t.Phis) { var x = ph.A[im]; if (!x.IsNull && pure[x.Ix]) { skip = true; break; } }
            if (skip) continue;
            m.NoBranchFact = true;
            int qi = q.Succs.IndexOf(m);
            var qs = q.Succs; qs[qi] = t;
            t.Preds.Add(q);
            foreach (var ph in t.Phis) ph.A.Add(ph.A[im]);
            m.Preds.RemoveAt(k);
            DropInput(p, k);
            // (the phi of one input is that input; of none, M is no more)
            if (m.Preds.Count == 1)
            {
                var only = p.A[0];
                m.Phis.Clear();
                foreach (var n in m.Code) { var a = n.A; for (int i = 0; i < a.Count; i++) if (a[i] == p) a[i] = only; }
            }
            else if (m.Preds.Count == 0)
            {
                gone[m.Ix] = true; goneList.Add(m.Ix);
                foreach (var s in m.Succs)
                {
                    int ix = s.Preds.IndexOf(m);
                    if (ix < 0) continue;
                    s.Preds.RemoveAt(ix);
                    foreach (var ph in s.Phis) DropInput(ph, ix);
                }
            }
            return true;
        }
        return false;
    }

    static int CountOf(FList<FBlock> l, FBlock x)
    {
        int c = 0;
        foreach (int i in l.Ixs) if (i == x.Ix) c++;
        return c;
    }

    /// <summary>The value of a pure test with the phi as c: null when it is not made of what this evaluates.</summary>
    static long? Eval(FNode n, FNode phi, long c)
    {
        if (!phi.IsNull && n == phi) return c;
        switch (n.Op)
        {
            case Opc.Const: return n.Kind == VK.I32 ? (int)n.I : null;
            case Opc.Un:
            {
                if (Eval(n.A[0], phi, c) is not { } v) return null;
                return (UnOp)n.Sub == UnOp.Neg ? (int)-v : (int)~v;
            }
            case Opc.Cmp:
            {
                if (n.A[0].Kind != VK.I32 || n.A[1].Kind != VK.I32) return null;
                if (Eval(n.A[0], phi, c) is not { } a || Eval(n.A[1], phi, c) is not { } b) return null;
                int x = (int)a, y = (int)b;
                return (CmpOp)n.Sub switch
                {
                    CmpOp.Eq => x == y ? 1 : 0, CmpOp.Ne => x != y ? 1 : 0,
                    CmpOp.Gt => x > y ? 1 : 0, CmpOp.Ge => x >= y ? 1 : 0, CmpOp.Lt => x < y ? 1 : 0, CmpOp.Le => x <= y ? 1 : 0,
                    CmpOp.GtUn => (uint)x > (uint)y ? 1 : 0, CmpOp.GeUn => (uint)x >= (uint)y ? 1 : 0,
                    CmpOp.LtUn => (uint)x < (uint)y ? 1 : 0, CmpOp.LeUn => (uint)x <= (uint)y ? 1 : 0,
                    _ => null,
                };
            }
            case Opc.Bin:
            {
                if (Eval(n.A[0], phi, c) is not { } a || Eval(n.A[1], phi, c) is not { } b) return null;
                int x = (int)a, y = (int)b;
                return (BinOp)n.Sub switch { BinOp.And => x & y, BinOp.Or => x | y, BinOp.Xor => x ^ y, _ => null };
            }
        }
        return null;
    }
}
