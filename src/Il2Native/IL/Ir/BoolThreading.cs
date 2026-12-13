#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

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
    public static void Run(Body body)
    {
        // (the blocks a pass takes away leave the list at the pass's end: a test of the list for each block was quadratic)
        var gone = new HashSet<Block>();
        for (bool changed = true; changed;)
        {
            changed = false;
            var snapshot = new List<Block>(body.Blocks);
            foreach (var m in snapshot)
                if (!gone.Contains(m) && Thread(body, m, gone)) changed = true;
            if (gone.Count == 0) continue;
            body.Blocks.RemoveAll(gone.Contains);
            gone.Clear();
        }
        FoldConstantBranches(body);
    }

    /// <summary>A branch on a pure test of constants only goes one way. It is what threading leaves when the import's facts took the
    /// other inputs of M's phi away (a BranchTo fact dropped a predecessor, the phi of one input is that input, RemoveTrivialPhis): the
    /// import without the facts threaded each constant input's edge past M, so the engine's evaluation of it never runs M's other way, and
    /// the import with the facts goes M's way only, the same blocks. The blocks no way reaches then leave (not the entry, nor a region's).</summary>
    static void FoldConstantBranches(Body body)
    {
        bool folded = false;
        foreach (var b in body.Blocks)
        {
            if (b.Term is not { Op: Opc.BrIf } term || term.A.Length != 1 || b.Succs.Count != 2 || b.Succs[0] == b.Succs[1]) continue;
            if (Eval(term.A[0], null, 0) is not { } v) continue;
            int drop = v != 0 ? 1 : 0;
            var d = b.Succs[drop];
            int ix = d.Preds.IndexOf(b);
            if (ix < 0) continue;
            DropPred(d, ix);
            b.Succs.RemoveAt(drop);
            term.Op = Opc.Br; term.A = [];
            b.NoBranchFact = true;
            folded = true;
        }
        if (!folded) return;
        var heads = new HashSet<Block>();
        foreach (var x in body.Blocks) if (x.ILStart < 0) heads.Add(x);
        foreach (var r in body.Regions) heads.Add(r.Entry);
        var gone = new HashSet<Block>();
        var work = new Stack<Block>();
        foreach (var x in body.Blocks) if (x.Preds.Count == 0 && !heads.Contains(x)) work.Push(x);
        while (work.Count > 0)
        {
            var x = work.Pop();
            if (!gone.Add(x)) continue;
            foreach (var s in x.Succs)
            {
                int ix = s.Preds.IndexOf(x);
                if (ix < 0) continue;
                DropPred(s, ix);
                if (s.Preds.Count == 0 && !heads.Contains(s)) work.Push(s);
            }
        }
        body.Blocks.RemoveAll(gone.Contains);
    }

    /// <summary>A block's predecessor ix leaves it, and its phis' input from it.</summary>
    static void DropPred(Block d, int ix)
    {
        d.Preds.RemoveAt(ix);
        foreach (var ph in d.Phis)
        {
            var a = new Node[ph.A.Length - 1];
            for (int i = 0, j = 0; i < ph.A.Length; i++) if (i != ix) a[j++] = ph.A[i];
            ph.A = a;
        }
    }

    static bool Thread(Body body, Block m, HashSet<Block> gone)
    {
        if (m.Phis.Count != 1 || m.Succs.Count != 2 || m.Preds.Count < 2) return false;
        var p = m.Phis[0];
        if (p.Kind != VK.I32 || p.A.Length != m.Preds.Count) return false;
        var term = m.Term;
        if (term is not { Op: Opc.BrIf }) return false;
        // (M's code: pure nodes over the phi and constants, then the branch; nothing else uses them or the phi)
        var pure = new HashSet<Node> { p };
        foreach (var n in m.Code)
        {
            if (n == term) break;
            if (n.Op is not (Opc.Const or Opc.Cmp or Opc.Un or Opc.Bin) || n.Kind != VK.I32 || n.Ovf || n.A.Any(a => !pure.Contains(a) && a.Op != Opc.Const)) return false;
            pure.Add(n);
        }
        if (term.A.Length != 1 || !pure.Contains(term.A[0])) return false;
        foreach (var b in body.Blocks)
        {
            if (gone.Contains(b)) continue;
            if (b != m && (b.Phis.Concat(b.Code).Any(n => n.A.Any(pure.Contains)))) return false;
            if (b == m) foreach (var n in b.Code) if (!pure.Contains(n) && n != term && n.A.Any(pure.Contains)) return false;
        }
        for (int k = 0; k < m.Preds.Count; k++)
        {
            var q = m.Preds[k];
            if (p.A[k] is not { Op: Opc.Const, Kind: VK.I32 } c || q.Succs.Count(s => s == m) != 1 || q == m) continue;
            if (Eval(term.A[0], p, c.I) is not { } taken) continue;
            var t = m.Succs[taken != 0 ? 0 : 1];
            if (t == m || t.Preds.Contains(q) || q.Region != t.Region || q.Region != m.Region) continue;
            // (the edge Q → M becomes Q → T; T's phis get Q's input: what they have from M)
            int im = t.Preds.IndexOf(m);
            if (im < 0 || t.Phis.Any(ph => ph.A.Length != t.Preds.Count)) continue;
            if (t.Phis.Any(ph => pure.Contains(ph.A[im]))) continue;
            m.NoBranchFact = true;
            int qi = q.Succs.IndexOf(m);
            q.Succs[qi] = t;
            t.Preds.Add(q);
            foreach (var ph in t.Phis) ph.A = [.. ph.A, ph.A[im]];
            m.Preds.RemoveAt(k);
            p.A = p.A.Where((_, i) => i != k).ToArray();
            // (the phi of one input is that input; of none, M is no more)
            if (m.Preds.Count == 1)
            {
                var only = p.A[0];
                m.Phis.Clear();
                foreach (var n in m.Code) for (int i = 0; i < n.A.Length; i++) if (n.A[i] == p) n.A[i] = only;
            }
            else if (m.Preds.Count == 0)
            {
                gone.Add(m);
                foreach (var s in m.Succs)
                {
                    int ix = s.Preds.IndexOf(m);
                    if (ix < 0) continue;
                    s.Preds.RemoveAt(ix);
                    foreach (var ph in s.Phis) ph.A = ph.A.Where((_, i) => i != ix).ToArray();
                }
            }
            return true;
        }
        return false;
    }

    /// <summary>The value of a pure test with the phi as c: null when it is not made of what this evaluates.</summary>
    static long? Eval(Node n, Node? phi, long c)
    {
        if (n == phi) return c;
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
