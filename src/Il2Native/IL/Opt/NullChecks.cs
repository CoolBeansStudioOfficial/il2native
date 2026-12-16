#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Section 5: a null check (call rt.nonnull v) of a value that is already known not to be null is taken out, its uses
/// given v itself. A value is known after a check of it, on the edge of a branch that tested it (`brif v`, `v != 0`
/// taken, `v == 0` or `eqz v` not taken: `if (x != null)`, `while (x != null)`, a check written out as `eqz v; brif;
/// call ThrowHelpers.NullReference()`), and when it is a new object, array or string. The low stage keeps the IL's
/// locals in variables: a variable is known while the value it holds is (a store of a known value makes it known,
/// a store of anything else unknown; within a block a variable's read is the value last stored to it, so a check of
/// that read makes the variable known, and every other variable that holds the same value). The facts flow forward
/// over the blocks and hold where they hold on every path that reaches a block (the intersection over its
/// predecessors, to a fixed point); a handler's entry starts with none, as the exception may have left its try
/// anywhere. Nothing else changes: the check that stays is the first one on every path, so the exception is thrown
/// where it was.
/// </summary>
public static class NullChecks
{
    /// <summary>IL2NATIVE_NONNULL_DEPTH: how many calls deep from a loop a function counts as run as often as the loop.</summary>
    public static readonly int Depth = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_NONNULL_DEPTH"), out var d) ? d : 2;

    public static bool IsCheck(FNode n) => n.Op == Opc.Call && n.X is LowFunction { Name: "rt.nonnull" } && n.A.Count == 1;

    static bool IsThrowNull(LowFunction g) => Roles.Is(g, Roles.ThrowNull);

    /// <summary>A call whose result is a new object, array or string: never null (an allocation that fails throws).</summary>
    static bool IsAlloc(LowFunction g) => g.IsObjectAlloc || g.Sig.Results.Length == 1 && Roles.Is(g, Roles.AllocName);

    /// <summary>The facts at a point: the variables and the values known not to be null.</summary>
    sealed class Facts
    {
        public HashSet<int> Vars = [];
        public HashSet<FNode> Values = [];
        public void Meet(Facts o) { Vars.IntersectWith(o.Vars); Values.IntersectWith(o.Values); }
        public bool Same(Facts o) => Vars.SetEquals(o.Vars) && Values.SetEquals(o.Values);
    }

    /// <summary>Returns whether the function changed.</summary>
    public static bool Run(LowFunction f)
    {
        if (f.Body is not { } body || f.ForwardTo != null) return false;
        // (no check and no throw of one: nothing to do; the body's scan says so, kept or made and kept)
        bool any = false;
        foreach (var g in Graph.ScanOf(f).Calls) if (Roles.Is(g, Roles.NonNull | Roles.ThrowNull)) { any = true; break; }
        if (!any) return false;

        // Each value's canonical value: a variable's read is the value last stored to it in its block (or the block's first
        // read of it, which stands for what the variable held at the block's start), a check's result is the value checked.
        // These hold in SSA wherever the node is defined, whatever the flow, so they are found once.
        using var canon = FNodeMap.Rent(body);
        FNode Canon(FNode n) => canon.TryGetValue(n, out var c) ? c : n;
        // each block's variables at its end, by the value they hold (only those its code reads or stores)
        // (by the block's row: ME-S2b)
        var holdsAtEnd = new Dictionary<int, FNode>[body.BlockCount];
        // each block's first read of each variable (the value the variable held at its start)
        var entryRead = new Dictionary<int, FNode>[body.BlockCount];
        // (the per-block tables from the thread's pool, given back when the facts are found)
        var tables = t_tables ??= new Stack<Dictionary<int, FNode>>();
        Dictionary<int, FNode> NewTable() => tables.Count > 0 ? tables.Pop() : new();
        foreach (var b in body.Blocks)
        {
            // (a block that reads and stores no variable shares one empty table, never written)
            Dictionary<int, FNode>? holds = null, first = null;
            foreach (var n in b.Code)
            {
                if (n.Op == Opc.VarLd)
                {
                    int x = (int)n.I;
                    if (holds != null && holds.TryGetValue(x, out var h)) canon[n] = h;
                    else { (holds ??= NewTable())[x] = n; (first ??= NewTable())[x] = n; }
                }
                else if (n.Op == Opc.VarSt) (holds ??= NewTable())[(int)n.I] = Canon(n.A[0]);
                else if (IsCheck(n)) canon[n] = Canon(n.A[0]);
            }
            holdsAtEnd[b.Ix] = holds ?? s_none;
            entryRead[b.Ix] = first ?? s_none;
        }

        var order = ReversePostOrder(body);
        // (null: not reached yet, every fact; the fixed point from there is the facts that hold on every path)
        var outs = new Facts?[body.BlockCount];
        var dead = new bool[body.BlockCount];

        var edge = new Facts();
        // (the facts no block holds any more, cleared, made again into another's: a block's facts are new each time it is visited,
        // and kept only when they changed)
        // (the thread's, for every function it runs: cleared when given back, so nothing of one function is seen by the next)
        var pool = t_pool ??= new Stack<Facts>();
        Facts Rent() => pool.Count > 0 ? pool.Pop() : new Facts();
        void Return(Facts f) { f.Vars.Clear(); f.Values.Clear(); if (pool.Count < 1024) pool.Push(f); }
        var spareVars = new HashSet<int>();
        var dropVars = new List<int>(); var dropValues = new List<FNode>();
        Facts In(FBlock b)
        {
            if (b == body.Blocks[0] || b.Preds.Count == 0 || b.Region.IsHandler && b.Region.Entry == b) return Rent();
            Facts? r = null;
            foreach (var p in b.Preds)
            {
                if (outs[p.Ix] is not { } po || dead[p.Ix]) continue;
                if (r == null) { r = Rent(); r.Vars.AddAll(po.Vars); r.Values.AddAll(po.Values); EdgeFact(p, b, r); continue; }
                // (met in place: what the edge adds to p's facts, in a scratch of its own, and r kept where p's facts or the edge's
                // have it; no copy of p's facts per edge)
                edge.Vars.Clear(); edge.Values.Clear();
                EdgeFact(p, b, edge);
                // (r.Vars.RemoveWhere / r.Values.RemoveWhere of what neither has, written out: no closure per edge)
                dropVars.Clear(); foreach (int x in r.Vars) if (!po.Vars.Contains(x) && !edge.Vars.Contains(x)) dropVars.Add(x);
                foreach (int x in dropVars) r.Vars.Remove(x);
                dropValues.Clear(); foreach (var x in r.Values) if (!po.Values.Contains(x) && !edge.Values.Contains(x)) dropValues.Add(x);
                foreach (var x in dropValues) r.Values.Remove(x);
            }
            return r ?? Rent();
        }

        // what the branch at the end of p says on the edge to s: the value it tested is not null there
        void EdgeFact(FBlock p, FBlock s, Facts e)
        {
            if (p.TermOrNull is not { Op: Opc.BrIf } t || p.Succs.Count != 2 || p.Succs[0] == p.Succs[1]) return;
            bool taken = p.Succs[0] == s;
            EdgeKnown(p, t, taken, e);
        }

        void EdgeKnown(FBlock p, FNode t, bool taken, Facts e)
        {
            var c = Canon(t.A[0]);
            FNode known = default;
            if (taken) known = c;
            if (c is { Op: Opc.Lo, L: LOp.I32Eqz } && !taken) known = Canon(c.A[0]);
            else if (c is { Op: Opc.Lo, L: LOp.I32Ne } && taken) known = Zero(Canon(c.A[1])) ? Canon(c.A[0]) : Zero(Canon(c.A[0])) ? Canon(c.A[1]) : default;
            else if (c is { Op: Opc.Lo, L: LOp.I32Eq } && !taken) known = Zero(Canon(c.A[1])) ? Canon(c.A[0]) : Zero(Canon(c.A[0])) ? Canon(c.A[1]) : default;
            if (known.IsNull) return;
            if (known.Op != Opc.VarLd) e.Values.Add(known);
            foreach (var (x, v) in holdsAtEnd[p.Ix]) if (v == known) e.Vars.Add(x);
        }

        // the block's code over the facts at its start; check: each check met, and whether its value was known
        Facts Transfer(FBlock b, Facts facts, Action<FNode, bool>? check, Action<bool>? written, out bool noReturn)
        {
            noReturn = false;
            var known = facts.Values;
            foreach (var (x, n) in entryRead[b.Ix]) if (facts.Vars.Contains(x)) known.Add(n);
            foreach (var n in b.Code)
            {
                if (IsCheck(n))
                {
                    var c = Canon(n.A[0]);
                    bool k = known.Contains(c) || c is { Op: Opc.Const, X: null } && c.I != 0;
                    check?.Invoke(n, k);
                    known.Add(c);
                }
                else if (n.Op == Opc.Call && n.X is LowFunction g)
                {
                    if (IsAlloc(g)) known.Add(n);
                    else if (IsThrowNull(g)) noReturn = true;
                }
            }
            // (a check written out, `eqz v; brif` to a block that throws NullReferenceException: whether v is known)
            if (written != null && b.TermOrNull is { Op: Opc.BrIf } t && b.Succs.Count == 2 && b.Succs[0] != b.Succs[1]
                && Canon(t.A[0]) is { Op: Opc.Lo, L: LOp.I32Eqz } z && ThrowsNull(b.Succs[0]))
            {
                var v = Canon(z.A[0]);
                written(known.Contains(v) || v is { Op: Opc.Const, X: null } && v.I != 0);
            }
            // a variable is known at the end when the value it holds is; one the block does not touch keeps its fact
            // (the facts at the start become the facts at the end: their variables replaced by the spare set, which their old set becomes)
            var vars = spareVars;
            vars.Clear();
            var holds = holdsAtEnd[b.Ix];
            foreach (int x in facts.Vars) if (!holds.ContainsKey(x)) vars.Add(x);
            foreach (var (x, v) in holds) if (known.Contains(v)) vars.Add(x);
            // (a variable's read stands for the variable in its own block only: after it, the variable's fact does)
            known.RemoveWhere(s_isVarLd);
            spareVars = facts.Vars;
            facts.Vars = vars;
            return facts;
        }

        for (bool changed = true; changed;)
        {
            changed = false;
            foreach (var b in order)
            {
                var o = Transfer(b, In(b), null, null, out bool noReturn);
                if (noReturn && !dead[b.Ix]) { dead[b.Ix] = true; changed = true; }
                if (outs[b.Ix] is not { } old || !old.Same(o)) { var was = outs[b.Ix]; outs[b.Ix] = o; if (was != null) Return(was); changed = true; }
                else Return(o);
            }
        }

        using var remove = FNodeMap.Rent(body);
        var folds = new List<FBlock>();
        // (the two actions made once, the block they speak of in a variable they share: not two delegates per block)
        FBlock at = default;
        Action<FNode, bool> onCheck = (n, k) => { if (k) remove[n] = n.A[0]; };
        Action<bool> onWritten = k => { if (k) folds.Add(at!); };
        foreach (var b in order)
        {
            // (a check written out of a value known here: the branch goes)
            at = b;
            Return(Transfer(b, In(b), onCheck, onWritten, out _));
        }
        foreach (var fo in outs) if (fo != null) Return(fo);
        // (the tables are read no more: back to the thread's pool, cleared; a large one let go)
        foreach (var d in holdsAtEnd) if (d != null) GiveBack(d);
        foreach (var d in entryRead) if (d != null) GiveBack(d);
        void GiveBack(Dictionary<int, FNode> d)
        {
            if (ReferenceEquals(d, s_none) || tables.Count >= 4096 || d.Count > 256) return;
            d.Clear();
            tables.Push(d);
        }
        if (remove.Count == 0 && folds.Count == 0) return false;
        foreach (var b in body.Blocks) b.Code.RemoveAll(remove.ContainsKey);
        Graph.ReplaceUses(body, remove);
        foreach (var b in folds)
        {
            var t = b.Term;
            Graph.SetTerminator(b, body.Low(Opc.Br, VK.Void, id: body.NextId(), pos: t.Pos, scope: t.Scope), b.Succs[1]);
        }
        if (folds.Count > 0) Graph.Simplify(body);
        Graph.RemoveDead(body);
        return true;
    }

    static readonly Dictionary<int, FNode> s_none = new();
    [ThreadStatic] static Stack<Facts>? t_pool;
    [ThreadStatic] static Stack<Dictionary<int, FNode>>? t_tables;
    static readonly Predicate<FNode> s_isVarLd = n => n.Op == Opc.VarLd;

    static bool Zero(FNode n) => n is { Op: Opc.Const, X: null, I: 0 };

    /// <summary>A block that throws NullReferenceException: it calls the helper first (its other code comes after, never
    /// run).</summary>
    static bool ThrowsNull(FBlock b) => b.Preds.Count == 1 && b.Code.Count > 0 && b.Code[0] is { Op: Opc.Call, X: LowFunction g } && IsThrowNull(g);

    /// <summary>The blocks in reverse post-order from the entry, then from each handler's entry.</summary>
    internal static List<FBlock> ReversePostOrder(FBody body)
    {
        var post = new List<FBlock>();
        var seen = new bool[body.BlockCount];
        bool See(FBlock b) { if (seen[b.Ix]) return false; seen[b.Ix] = true; return true; }
        var stack = new Stack<(FBlock, int)>();
        void Walk(FBlock root)
        {
            if (!See(root)) return;
            stack.Push((root, 0));
            while (stack.Count > 0)
            {
                var (b, i) = stack.Pop();
                if (i < b.Succs.Count)
                {
                    stack.Push((b, i + 1));
                    if (See(b.Succs[i])) stack.Push((b.Succs[i], 0));
                }
                else post.Add(b);
            }
        }
        // (handlers are entered by exceptions, not edges: each handler's entry is a root of its own, after the code
        // that can reach it)
        var roots = new List<FBlock> { body.Blocks[0] };
        foreach (var r in body.Regions) if (r.IsHandler && !r.Entry.IsNull) roots.Add(r.Entry);
        var order = new List<FBlock>();
        foreach (var root in roots)
        {
            post.Clear();
            Walk(root);
            post.Reverse();
            order.AddRange(post);
        }
        return order;
    }

    // ------------------------------------------------------------------ the checks written out

    /// <summary>Each remaining check by call (rt.nonnull) written out: `eqz v; brif` to a block that calls
    /// ThrowHelpers.NullReference(), the check's uses given v, inside loops (whole: everywhere). The engine's tier that
    /// runs the module as written makes every call a call; a branch on a value already in a register is far cheaper. The
    /// exception is thrown in the same frame as before (rt.nonnull's own frame is hidden in traces), so the trace is the
    /// same. Only inside loops, where the time is: a check run once is a call of three bytes instead of nine, and
    /// Console.WriteLine(42) has a size to keep. Returns whether the function changed.</summary>
    public static bool Expand(LowFunction f, LowFunction throwNull, bool whole = false)
    {
        if (f.Body is not { } body || f.ForwardTo != null || f.Name == "rt.nonnull") return false;
        // (no check called: nothing to write out, in a loop or anywhere; the body's scan says so, kept or made and kept)
        bool has = false;
        foreach (var g in Graph.ScanOf(f).Calls) if (Roles.Is(g, Roles.NonNull)) { has = true; break; }
        if (!has) return false;
        HashSet<FBlock>? inLoop = null;
        if (!whole)
        {
            has = false;
            foreach (var b in body.Blocks) { foreach (var n in b.Code) if (IsCheck(n)) { has = true; break; } if (has) break; }
            if (!has) return false;
            // (a copy: the blocks split off below join it, and the kept set is read only)
            inLoop = new HashSet<FBlock>(Graph.LoopBlocks(body));
        }
        bool changed = false;
        var repl = new Dictionary<FNode, FNode>();
        // (the list grows as blocks split: the new blocks are visited in turn, for the checks after the first)
        for (int bi = 0; bi < body.Blocks.Count; bi++)
        {
            var b = body.Blocks[bi];
            if (inLoop != null && !inLoop.Contains(b)) continue;
            int i = b.Code.FindIndex(IsCheck);
            if (i < 0) continue;
            var n = b.Code[i];
            var v = n.A[0];
            var rest = Graph.SplitAfter(body, b, i);
            if (inLoop != null) inLoop.Add(rest);
            b.Code.RemoveAt(b.Code.Count - 1); // (the fall into the rest)
            b.Code.RemoveAt(i);                // (the call)
            b.Succs.Clear();
            rest.Preds.Remove(b);
            var thrower = Graph.NewBlock(body, b.Region);
            thrower.Code.Add(body.Low(Opc.Call, VK.Void, x: throwNull, block: thrower, id: body.NextId(), pos: n.Pos, scope: n.Scope));
            thrower.Code.Add(body.Low(Opc.Unreachable, VK.Void, block: thrower, id: body.NextId(), pos: n.Pos, scope: n.Scope));
            var eqz = body.Low(Opc.Lo, VK.I32, l: LOp.I32Eqz, a: [v], block: b, id: body.NextId(), pos: n.Pos, scope: n.Scope);
            b.Code.Add(eqz);
            Graph.SetTerminator(b, body.Low(Opc.BrIf, VK.Void, a: [eqz], id: body.NextId(), pos: n.Pos, scope: n.Scope), thrower, rest);
            repl[n] = v;
            changed = true;
        }
        Graph.ReplaceUses(body, repl);
        return changed;
    }

    /// <summary>The functions a loop calls, and the functions they call, to the depth given (each call in a loop's body:
    /// what runs as often as the loop does).</summary>
    public static HashSet<LowFunction> CalledFromLoops(IReadOnlyList<LowFunction> fns, int depth)
    {
        var hot = new HashSet<LowFunction>();
        var frontier = new List<LowFunction>();
        var loopCalls = Graph.LoopCalls(fns);
        for (int i = 0; i < fns.Count; i++)
        {
            if (fns[i].ForwardTo != null || loopCalls[i] is not { } l) continue;
            foreach (var g in l) if (Target(g) is { } t && hot.Add(t)) frontier.Add(t);
        }
        for (int d = 1; d < depth && frontier.Count > 0; d++)
        {
            var next = new List<LowFunction>();
            foreach (var f in frontier)
                foreach (var n in f.Body!.Nodes())
                    if (n.Op == Opc.Call && n.X is LowFunction g && Target(g) is { } t && hot.Add(t)) next.Add(t);
            frontier = next;
        }
        return hot;
    }

    /// <summary>The function a call runs (a forwarder's target), or null for an import.</summary>
    static LowFunction? Target(LowFunction g)
    {
        for (int guard = 0; g.ForwardTo != null && guard < 64; guard++) g = g.ForwardTo;
        return g.Body != null ? g : null;
    }

    /// <summary>Every function's checks written out where they run often: in loops, and in all of a function that loops
    /// call (to IL2NATIVE_NONNULL_DEPTH calls deep), a generic family's members alike (one hot, all, so that they stay one
    /// body: ShareConstants).</summary>
    public static void ExpandAll(LowModule m)
    {
        if (m.Functions.FirstOrDefault(f => f.Name.EndsWith("Il2Native.Runtime.ThrowHelpers.NullReference()", StringComparison.Ordinal) && f.Sig.Params.Length == 0) is not { } thr) return;
        var hot = CalledFromLoops(m.Functions, Depth);
        var families = hot.Where(f => f.Family != null).Select(f => f.Family!).ToHashSet();
        if (families.Count > 0) foreach (var f in m.Functions) if (f.Family != null && families.Contains(f.Family) && f.Body != null) hot.Add(f);
        // (each body alone, on every core: a check's expansion splits its own blocks and names only the helper)
        var fns = m.Functions.Where(f => f.Body != null && f.ForwardTo == null && !f.Dead).ToList();
        var did = new bool[fns.Count];
        BodyKey.Each(fns.Count, i => did[i] = Expand(fns[i], thr, hot.Contains(fns[i])));
        // (the bodies changed let their scans go)
        for (int i = 0; i < fns.Count; i++) if (did[i]) Graph.Touch(fns[i]);
    }
}
