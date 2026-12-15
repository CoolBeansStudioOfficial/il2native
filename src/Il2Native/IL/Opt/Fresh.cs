#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Stores into a freshly allocated object (section 4: ownership). The allocator returns zeroed memory, so a counted
/// store into a field nothing has written since the allocation has no old value to release: the load of the old value
/// and its release go (and an exchange of the field, rt.store_ref, is a plain store). Followed through the allocation's
/// block from the allocation, through the variables the object is stored in, while the object goes nowhere else (a call
/// that gets it as its first argument may write the fields that function's summary names: the field offsets it can
/// store through its first parameter, or any when it lets the parameter go elsewhere).
/// </summary>
public static class Fresh
{
    /// <summary>Returns the functions it changed.</summary>
    public static HashSet<LowFunction> Run(LowModule m)
    {
        var changed = new HashSet<LowFunction>();
        var alloc = m.Functions.FirstOrDefault(f => Inliner.RuntimeNamed(f.Name, "Il2Native.Runtime.Rt.AllocObject("));
        if (alloc == null) return changed;
        // summaries to a fixpoint (optimistic: start from nothing written, grow; null: may write anything)
        var writes = new Dictionary<LowFunction, HashSet<int>?>();
        var defined = m.Functions.Where(f => f.Body != null && f.ForwardTo == null && !f.Dead && f.Sig.Params.Length > 0 && f.Sig.Params[0] == VK.I32).ToList();
        foreach (var f in defined) writes[f] = [];
        // (what each body says by itself, read once on every core: the fixpoint below reads no body)
        var locals = new Local[defined.Count];
        BodyKey.Each(defined.Count, i => locals[i] = LocalOf(defined[i].Body!));
        HashSet<int>? WritesOf(LowFunction g)
        {
            while (g.ForwardTo != null) g = g.ForwardTo;
            return writes.TryGetValue(g, out var w) ? w : null;
        }
        bool grew = true;
        for (int iter = 0; grew && iter < 20; iter++)
        {
            grew = false;
            for (int i = 0; i < defined.Count; i++)
            {
                var f = defined[i];
                var cur = writes[f];
                if (cur == null) continue;
                var w = Summary(locals[i], WritesOf);
                if (w == null) { writes[f] = null; grew = true; }
                else if (!w.IsSubsetOf(cur)) { cur.UnionWith(w); grew = true; }
            }
        }
        if (grew) return changed; // (no fixpoint: leave everything as it is)
        // (the summaries are final: each body is rewritten from them alone, on every core)
        var bodies = m.Functions.Where(f => f.Body != null && f.ForwardTo == null && !f.Dead).ToList();
        var did = new bool[bodies.Count];
        // (a body whose scan names no allocation has nothing to rewrite: the scan kept, or made and kept for the steps after)
        BodyKey.Each(bodies.Count, i => did[i] = Allocates(Graph.ScanOf(bodies[i]), alloc) && Rewrite(bodies[i].Body!, alloc, WritesOf));
        for (int i = 0; i < bodies.Count; i++) if (did[i]) changed.Add(bodies[i]);
        return changed;
    }

    static bool Allocates(LowCallScan s, LowFunction alloc)
    {
        foreach (var g in s.Calls) if (g == alloc || g.IsObjectAlloc) return true;
        return false;
    }

    static int Width(LOp op) => LOps.AccessSize(op);
    static bool IsNonNull(Node n) => n.Op == Opc.Call && n.X is LowFunction { Name: "rt.nonnull" } && n.A.Length == 1;
    static bool IsRelease(Node n) => n.Op == Opc.Call && n.X is LowFunction g && (g.Name is "rt.release" or "rt.release_plain" || g.Name.StartsWith("count Release ", StringComparison.Ordinal));

    /// <summary>What a body says by itself of its first parameter: the field offsets it stores through it, the functions it
    /// passes it to first (whose writes it adds), the functions a null check's value of it goes to first (which must have a
    /// summary), or that it can do anything with it (Bail).</summary>
    sealed class Local
    {
        public bool Bail;
        public readonly HashSet<int> W = [];
        public readonly List<LowFunction> Calls = [], Checked = [];
    }

    /// <summary>The field offsets the body can store through its first parameter; null when it can do anything with it.</summary>
    static HashSet<int>? Summary(Local l, Func<LowFunction, HashSet<int>?> writesOf)
    {
        if (l.Bail) return null;
        foreach (var g in l.Calls) if (writesOf(g) == null) return null;
        foreach (var g in l.Checked) if (writesOf(g) == null) return null;
        var w = new HashSet<int>(l.W);
        foreach (var g in l.Calls) w.UnionWith(writesOf(g)!);
        return w;
    }

    static Local LocalOf(Body body)
    {
        var l = new Local();
        // the first parameter's values: its argument, the reads of its variable (stored only from the argument), what
        // the null check hands on
        // (one walk for both: a store of another value bails whatever was read; the reads are only kept)
        var p = new HashSet<Node> { body.Args[0] };
        foreach (var n in body.Nodes())
            if (n.Op == Opc.VarSt && n.I == 0 && n.A[0] != body.Args[0]) { l.Bail = true; return l; }
            else if (n.Op == Opc.VarLd && n.I == 0) p.Add(n);
        bool checks = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Phis.Concat(b.Code))
                for (int i = 0; i < n.A.Length; i++)
                {
                    if (!p.Contains(n.A[i])) continue;
                    if (n.Op == Opc.VarSt && n.I == 0) continue;
                    if (n.Op == Opc.Lo && LOps.IsLoad(n.L) && i == 0) continue;
                    if (n.Op == Opc.Lo && LOps.IsStore(n.L) && i == 0) { for (int k = 0; k < Width(n.L); k++) l.W.Add((int)n.I + k); continue; }
                    if (n is { Op: Opc.Lo, L: LOp.I32Eqz }) continue;
                    if (IsNonNull(n)) { p.Add(n); checks = true; continue; }
                    if (n.Op == Opc.Call && n.X is LowFunction g && i == 0) { l.Calls.Add(g); continue; }
                    l.Bail = true; return l;
                }
        // (a check's value found after its uses were looked at: they are looked at again; none found, nothing to look at)
        if (!checks) return l;
        foreach (var b in body.Blocks)
            foreach (var n in b.Phis.Concat(b.Code))
                for (int i = 0; i < n.A.Length; i++)
                {
                    if (!(p.Contains(n.A[i]) && IsNonNull(n.A[i]))) continue;
                    if (n.Op == Opc.Lo && (LOps.IsLoad(n.L) || LOps.IsStore(n.L)) && i == 0 || IsNonNull(n) || n is { Op: Opc.Lo, L: LOp.I32Eqz }) continue;
                    if (n.Op == Opc.Call && i == 0 && n.X is LowFunction g2) { l.Checked.Add(g2); continue; }
                    l.Bail = true; return l;
                }
        return l;
    }

    static bool Rewrite(Body body, LowFunction alloc, Func<LowFunction, HashSet<int>?> writesOf)
    {
        // (the uses counted once an allocation is found: most bodies make none)
        Graph.UseCounts? uses0 = null;
        var drop = new HashSet<Node>();
        var replace = new Dictionary<Node, Node>();
        foreach (var b in body.Blocks)
        {
            var code = b.Code;
            for (int i = 0; i < code.Count; i++)
            {
                var x = code[i];
                if (x.Op != Opc.Call || x.X != alloc && x.X is not LowFunction { IsObjectAlloc: true }) continue;
                var uses = uses0 ??= Graph.Uses(body);
                // the values that are the object, the variables that hold it, and its bytes that may have been written
                var obj = new HashSet<Node> { x };
                var vars = new HashSet<long>();
                var written = new HashSet<int>();
                // (an address in the object: the object itself, or it plus a constant; its offset)
                int OffsetOf(Node a) => obj.Contains(a) ? 0 : a is { Op: Opc.Lo, L: LOp.I32Add } && obj.Contains(a.A[0]) && a.A[1] is { Op: Opc.Const, X: null } c ? (int)c.I : -1;
                bool Free(int off, int width) { for (int k = off; k < off + width; k++) if (written.Contains(k)) return false; return true; }
                for (int j = i + 1; j < code.Count; j++)
                {
                    var y = code[j];
                    if (y.Op == Opc.VarLd && vars.Contains(y.I)) { obj.Add(y); continue; }
                    if (y.Op == Opc.VarSt) { if (obj.Contains(y.A[0])) vars.Add(y.I); else vars.Remove(y.I); continue; }
                    if (y is { Op: Opc.Lo, L: LOp.I32Add } && obj.Contains(y.A[0]) && y.A[1] is { Op: Opc.Const, X: null }) continue;
                    if (y.Op == Opc.Lo && LOps.IsLoad(y.L) && OffsetOf(y.A[0]) is int lo && lo >= 0)
                    {
                        // the counted store's old value: old = load o+off; store o+off, v; release old (nothing else between that
                        // touches the object or calls)
                        int off = lo + (int)y.I;
                        if (y.L == LOp.I32Load && Free(off, 4) && uses.GetValueOrDefault(y) == 1 && CountedStore(code, j, y, obj, vars, off) is var (st, rel) && st >= 0)
                        {
                            drop.Add(y); drop.Add(code[rel]);
                            for (int k = off; k < off + 4; k++) written.Add(k);
                            j = st;
                        }
                        continue;
                    }
                    if (y.Op == Opc.Lo && LOps.IsStore(y.L) && OffsetOf(y.A[0]) is int so && so >= 0 && !obj.Contains(y.A[1]))
                    {
                        for (int k = 0; k < Width(y.L); k++) written.Add(so + (int)y.I + k);
                        continue;
                    }
                    // the same as an exchange: old = rt.store_ref(o+off, v); release old. The old value it returns is null:
                    // a plain store, and nothing to release
                    if (y.Op == Opc.Call && y.X is LowFunction { Name: "rt.store_ref" or "rt.store_ref_plain" } && y.A.Length == 2 && OffsetOf(y.A[0]) is int xo && xo >= 0 && !obj.Contains(y.A[1]))
                    {
                        if (Free(xo, 4) && j + 1 < code.Count && IsRelease(code[j + 1]) && code[j + 1].A[0] == y && uses.GetValueOrDefault(y) == 1)
                        {
                            replace[y] = new Node { Op = Opc.Lo, L = LOp.I32Store, Kind = VK.Void, A = [y.A[0], y.A[1]], Sub = 2, Block = b, Id = body.NextId(), Pos = y.Pos, Scope = y.Scope };
                            drop.Add(code[j + 1]);
                            for (int k = xo; k < xo + 4; k++) written.Add(k);
                            j++;
                            continue;
                        }
                        break;
                    }
                    if (IsNonNull(y) && obj.Contains(y.A[0])) { obj.Add(y); continue; }
                    if (y.Op == Opc.Call && y.X is LowFunction g && y.A.Length > 0 && obj.Contains(y.A[0]) && !y.A.Skip(1).Any(obj.Contains) && writesOf(g) is { } gw) { written.UnionWith(gw); continue; }
                    // (anything else the object goes into: it leaves what is followed)
                    if (y.A.Any(a => obj.Contains(a) || OffsetOf(a) >= 0)) break;
                }
            }
        }
        if (drop.Count == 0 && replace.Count == 0) return false;
        foreach (var b in body.Blocks)
            for (int i = b.Code.Count - 1; i >= 0; i--)
            {
                var n = b.Code[i];
                if (replace.TryGetValue(n, out var r)) b.Code[i] = r;
                else if (drop.Contains(n))
                {
                    // (a dropped node's position goes to the next node that has none: a trace's line stays)
                    if (n.Pos >= 0 && i + 1 < b.Code.Count && b.Code[i + 1].Pos < 0) b.Code[i + 1].Pos = n.Pos;
                    b.Code.RemoveAt(i);
                }
            }
        return true;
    }

    /// <summary>After the load at j: one store of a word to the same field of the object, then the release of the loaded
    /// value, with nothing between that refers to the object (but the store) or calls. Returns the store's and the
    /// release's indices, or -1; on a match the object's values and variables are those after the store.</summary>
    static (int st, int rel) CountedStore(List<Node> code, int j, Node load, HashSet<Node> obj, HashSet<long> vars, int off)
    {
        var o2 = new HashSet<Node>(obj);
        var v2 = new HashSet<long>(vars);
        int OffsetOf(Node a) => o2.Contains(a) ? 0 : a is { Op: Opc.Lo, L: LOp.I32Add } && o2.Contains(a.A[0]) && a.A[1] is { Op: Opc.Const, X: null } c ? (int)c.I : -1;
        int st = -1;
        for (int k = j + 1; k < code.Count; k++)
        {
            var z = code[k];
            if (IsRelease(z) && z.A[0] == load)
            {
                if (st < 0) return (-1, -1);
                obj.UnionWith(o2); vars.Clear(); vars.UnionWith(v2);
                return (st, k);
            }
            if (z.Op is Opc.Call or Opc.CallI || z.IsTerminator) return (-1, -1);
            if (z.Op == Opc.VarLd) { if (v2.Contains(z.I)) o2.Add(z); continue; }
            if (z.Op == Opc.VarSt) { if (z.A[0] == load) return (-1, -1); if (o2.Contains(z.A[0])) v2.Add(z.I); else v2.Remove(z.I); continue; }
            if (z is { Op: Opc.Lo, L: LOp.I32Add } && o2.Contains(z.A[0]) && z.A[1] is { Op: Opc.Const, X: null }) continue;
            if (z is { Op: Opc.Lo, L: LOp.I32Store } && st < 0 && OffsetOf(z.A[0]) is int b && b >= 0 && b + (int)z.I == off && !o2.Contains(z.A[1]) && z.A[1] != load) { st = k; continue; }
            if (z.A.Any(a => a == load || o2.Contains(a) || OffsetOf(a) >= 0)) return (-1, -1);
        }
        return (-1, -1);
    }
}
