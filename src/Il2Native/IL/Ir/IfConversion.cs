#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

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
/// the plugins read the program's branches. IL2NATIVE_NO_IF_CONVERSION=1: off.
/// </summary>
static class IfConversion
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_IF_CONVERSION") == "1";
    /// <summary>IL2NATIVE_IF_CONVERSION_BREAK=1 (test switch, the rule broken): a division, which can trap, is moved before
    /// the branch too.</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_IF_CONVERSION_BREAK") == "1";
    const int MaxOps = 4;

    public static void Run(Body body)
    {
        if (s_off) return;
        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var p in body.Blocks.ToList())
                if (body.Blocks.Contains(p) && Convert(body, p)) changed = true;
        }
    }

    static bool IsNumber(VK k) => k is VK.I32 or VK.I64 or VK.F32 or VK.F64;

    /// <summary>A side block: its one predecessor is p, its one successor m, its code only pure numeric operations then the jump.</summary>
    static bool Side(Block s, Block p, Block m, out List<Node> ops)
    {
        ops = [];
        if (s.Preds.Count != 1 || s.Preds[0] != p || s.Succs.Count != 1 || s.Succs[0] != m || s.Phis.Count != 0 || s.Region != p.Region) return false;
        var term = s.Term;
        if (term is not { Op: Opc.Br }) return false;
        foreach (var n in s.Code)
        {
            if (n == term) break;
            if (!IsPure(n)) return false;
            ops.Add(n);
        }
        return true;
    }

    static bool IsPure(Node n) => n.Op switch
    {
        Opc.Const => IsNumber(n.Kind),
        Opc.Bin => IsNumber(n.Kind) && !n.Ovf && ((BinOp)n.Sub is not (BinOp.Div or BinOp.DivUn or BinOp.Rem or BinOp.RemUn) || s_break),
        Opc.Un => IsNumber(n.Kind),
        Opc.Cmp => n.Kind == VK.I32,
        Opc.Conv => IsNumber(n.Kind) && !n.Ovf,
        Opc.Select => IsNumber(n.Kind),
        _ => false,
    };

    static void Drop(Body body, Block s)
    {
        body.Blocks.Remove(s);
        for (var r = s.Region; r != null; r = r.Parent) r.Blocks.Remove(s);
    }

    static bool Convert(Body body, Block p)
    {
        if (p.Term is not { Op: Opc.BrIf } term || p.Succs.Count != 2 || term.A.Length != 1) return false;
        var s0 = p.Succs[0]; var s1 = p.Succs[1];
        if (s0 == s1) return false;
        Block m;
        List<Node> ops0 = [], ops1 = [];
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
        if (m.Preds.Count != expected || m.Phis.Count == 0 || m.Phis.Any(ph => !IsNumber(ph.Kind) || ph.A.Length != m.Preds.Count)) return false;
        // (the values the sides compute are used in the join's phis only)
        var moved = new HashSet<Node>(ops0.Concat(ops1));
        foreach (var b in body.Blocks)
            foreach (var n in b.Phis.Concat(b.Code))
                if (!(moved.Contains(n)) && n.A.Any(moved.Contains) && !(b == m && m.Phis.Contains(n))) return false;
        var sideOf = new Dictionary<Block, bool>();  // pred of m -> is it the "true" way
        if (t0 && t1) { sideOf[s0] = true; sideOf[s1] = false; }
        else if (t0) { sideOf[s0] = true; sideOf[p] = false; }
        else { sideOf[s1] = false; sideOf[p] = true; }
        // (the joint's predecessors are exactly those)
        if (m.Preds.Any(q => !sideOf.ContainsKey(q)) || sideOf.Count != m.Preds.Count) return false;

        int at = p.Code.IndexOf(term);
        // the operations of both sides, in P before the branch
        foreach (var n in ops0.Concat(ops1)) { n.Block = p; p.Code.Insert(at++, n); }
        var selects = new List<(Node phi, Node sel)>();
        foreach (var ph in m.Phis)
        {
            Node? vTrue = null, vFalse = null;
            for (int k = 0; k < m.Preds.Count; k++)
                if (sideOf[m.Preds[k]]) vTrue = ph.A[k]; else vFalse = ph.A[k];
            if (vTrue == null || vFalse == null) return false;
            var sel = new Node { Op = Opc.Select, Kind = ph.Kind, SType = ph.SType, Type = ph.Type, A = [term.A[0], vTrue, vFalse], Block = p, Id = body.NextId() };
            selects.Add((ph, sel));
        }
        foreach (var (_, sel) in selects) p.Code.Insert(at++, sel);
        // the phis' uses are the selects'
        var map = selects.ToDictionary(x => x.phi, x => x.sel);
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) for (int i = 0; i < n.A.Length; i++) if (map.TryGetValue(n.A[i], out var r)) n.A[i] = r;
            foreach (var n in b.Code) for (int i = 0; i < n.A.Length; i++) if (map.TryGetValue(n.A[i], out var r)) n.A[i] = r;
        }
        m.Phis.Clear();
        // the branch becomes a jump to the join; the side blocks are gone
        term.Op = Opc.Br; term.A = [];
        p.Succs.Clear(); p.Succs.Add(m);
        m.Preds.Clear(); m.Preds.Add(p);
        if (t0) Drop(body, s0);
        if (t1) Drop(body, s1);
        return true;
    }
}
