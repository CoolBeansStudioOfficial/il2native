#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>The edits and facts every pass of the low stage (LowPasses) shares: blocks split, merged and cut off,
/// uses counted, code no one needs taken out, dominators and loops. Each edit keeps the body one the verifier takes
/// (Low/Verifier.cs): predecessors mirror successors, phis keep one operand per predecessor.</summary>
public static class Graph
{
    // ------------------------------------------------------------------ edges

    public static void Link(FBlock from, FBlock to) { from.Succs.Add(to); to.Preds.Add(from); }

    /// <summary>The edge from its source's successor at index i taken away (the target's phis lose that operand).</summary>
    public static void UnlinkAt(FBlock from, int i)
    {
        var to = from.Succs[i];
        from.Succs.RemoveAt(i);
        int pi = to.Preds.IndexOf(from);
        to.Preds.RemoveAt(pi);
        foreach (var p in to.Phis) p.A.RemoveAt(pi);
    }

    /// <summary>The block's terminator and its edges replaced.</summary>
    public static void SetTerminator(FBlock b, FNode t, params FBlock[] succs)
    {
        while (b.Succs.Count > 0) UnlinkAt(b, b.Succs.Count - 1);
        if (!b.Term.IsNull) b.Code.RemoveAt(b.Code.Count - 1);
        t.Block = b;
        b.Code.Add(t);
        foreach (var s in succs) Link(b, s);
    }

    /// <summary>A new block in the region, at the end of the body's list.</summary>
    public static FBlock NewBlock(FBody body, FRegion region)
    {
        var b = body.LowBlock(id: body.Blocks.Count, region: region);
        body.Blocks.Add(b);
        region.Blocks.Add(b);
        return b;
    }

    /// <summary>The block split after the node at index i: the code after it, the terminator and the successors move to a
    /// new block (in the same region), which the first falls into. Returns the new block.</summary>
    public static FBlock SplitAfter(FBody body, FBlock b, int i)
    {
        var nb = NewBlock(body, b.Region);
        for (int k = i + 1; k < b.Code.Count; k++) { var x = b.Code[k]; x.Block = nb; nb.Code.Add(x); }
        b.Code.RemoveRange(i + 1, b.Code.Count - i - 1);
        foreach (var s in b.Succs)
        {
            nb.Succs.Add(s);
            for (int k = 0; k < s.Preds.Count; k++) if (s.Preds[k] == b) { s.Preds.Set(k, nb); break; }
        }
        b.Succs.Clear();
        b.Code.Add(body.Low(Opc.Br, VK.Void, block: b, id: body.NextId()));
        Link(b, nb);
        return nb;
    }

    // ------------------------------------------------------------------ tidying

    /// <summary>Blocks no path reaches taken out, then each block that only falls into a block nothing else reaches
    /// merged with it (in one region, no phis). Returns whether anything changed.</summary>
    public static bool Simplify(FBody body)
    {
        int before = body.Blocks.Count;
        LowBuilder.Prune(body);
        // (each block takes in the chain of blocks it falls into, one pass over the list: a block taken in is not
        // visited again)
        var gone = new HashSet<FBlock>();
        foreach (var b in body.Blocks)
        {
            if (gone.Contains(b)) continue;
            while (b.Succs.Count == 1 && b.TermOrNull is { Op: Opc.Br })
            {
                var s = b.Succs[0];
                if (s == b || s.Preds.Count != 1 || s.Region != b.Region || s.Phis.Count > 0 || s == body.Blocks[0]) break;
                if (s.Region.Entry == s && s.Region.Kind != RegionKind.Root) break;
                b.Code.RemoveAt(b.Code.Count - 1);
                foreach (var n in s.Code) { n.Block = b; b.Code.Add(n); }
                s.Code.Clear();
                b.Succs.Clear();
                foreach (var x in s.Succs)
                {
                    b.Succs.Add(x);
                    for (int k = 0; k < x.Preds.Count; k++) if (x.Preds[k] == s) { x.Preds.Set(k, b); break; }
                }
                s.Succs.Clear(); s.Preds.Clear();
                gone.Add(s);
            }
        }
        if (gone.Count > 0)
        {
            body.Blocks.RemoveAll(gone.Contains);
            foreach (var r in body.Regions) r.Blocks.RemoveAll(gone.Contains);
        }
        Renumber(body);
        return gone.Count > 0 || body.Blocks.Count != before;
    }

    /// <summary>Each block's number its place in the body's list.</summary>
    public static void Renumber(FBody body)
    {
        var bl = body.Blocks;
        for (int i = 0; i < bl.Count; i++) { var b = bl[i]; if (b.Id != i) b.Id = i; }
    }

    /// <summary>The variables no node names taken out (not the parameters'), the others renumbered in order. Returns
    /// whether anything changed.</summary>
    public static bool CompactVars(FBody body)
    {
        int np = body.Args.Count;
        var used = new bool[body.Vars.Count];
        for (int i = 0; i < np && i < used.Length; i++) used[i] = true;
        foreach (var n in body.Nodes()) if (n.Op is Opc.VarLd or Opc.VarSt) used[n.I] = true;
        if (Array.IndexOf(used, false) < 0) return false;
        var map = new int[used.Length];
        body.KeepVars(used, map);
        foreach (var n in body.Nodes()) if (n.Op is Opc.VarLd or Opc.VarSt) n.I = map[n.I];
        return true;
    }

    // ------------------------------------------------------------------ values

    /// <summary>How many operands name each node.</summary>
    public static UseCounts Uses(FBody body) => UseCounts.Of(body);

    /// <summary>How many operands name each node: by the nodes' rows (FNode.Ix; ME-S2), in arrays the body's node rows long when
    /// counted (a node made later has none, and no count can be set for it).</summary>
    public sealed class UseCounts
    {
        readonly FBody _body;
        readonly int[] _count;
        /// <summary>Some operand names the node, or a count was set for it.</summary>
        readonly bool[] _has;
        readonly int _n;

        UseCounts(FBody body, int[] count, bool[] has, int n) { _body = body; _count = count; _has = has; _n = n; }

        public static UseCounts Of(FBody body) => Of(body, new int[body.NodeCount], new bool[body.NodeCount]);

        /// <summary>The thread's arrays for counts read and dropped before the thread counts again (RemoveDead), all false and zero
        /// between uses (Release).</summary>
        [ThreadStatic] static int[]? t_count;
        [ThreadStatic] static bool[]? t_has;
        internal static UseCounts Scratch(FBody body)
        {
            int n = body.NodeCount;
            if (t_has == null || t_has.Length < n) { t_count = new int[Math.Max(n, 1024)]; t_has = new bool[Math.Max(n, 1024)]; }
            var (count, has) = (t_count!, t_has);
            // (taken while in use: a nested count makes its own)
            t_count = null; t_has = null;
            return Of(body, count, has);
        }

        /// <summary>Scratch's arrays cleared and given back to the thread.</summary>
        internal void Release(FBody body)
        {
            Array.Clear(_has, 0, _n); Array.Clear(_count, 0, _n);
            if (t_has == null || t_has.Length < _has.Length) { t_has = _has; t_count = _count; }
        }

        static UseCounts Of(FBody body, int[] count, bool[] has)
        {
            int n = body.NodeCount;
            foreach (var b in body.Blocks)
            {
                foreach (var x in b.Phis) foreach (var a in x.A) { count[a.Ix]++; has[a.Ix] = true; }
                foreach (var x in b.Code) foreach (var a in x.A) { count[a.Ix]++; has[a.Ix] = true; }
            }
            return new UseCounts(body, count, has, n);
        }

        bool In(FNode a) => (uint)a.Ix < (uint)_n && ReferenceEquals(a.Body, _body);

        public int GetValueOrDefault(FNode a) => In(a) ? _count[a.Ix] : 0;

        /// <summary>Some operand names the node, or a count was set for it.</summary>
        public bool ContainsKey(FNode a) => In(a) && _has[a.Ix];

        public int this[FNode a]
        {
            get => GetValueOrDefault(a);
            set
            {
                if (!In(a)) throw new InvalidOperationException("a use count set for a node made after the counting or of another body");
                _has[a.Ix] = true; _count[a.Ix] = value;
            }
        }
    }

    /// <summary>The node has no effect but its value: taking it out when no one uses the value changes nothing (it
    /// cannot trap, write, call or branch).</summary>
    public static bool IsPure(FNode n)
    {
        switch (n.Op)
        {
            case Opc.Const: case Opc.VarLd: case Opc.Select: case Opc.Phi: return true;
            case Opc.Lo:
                if (n.L == LOp.GlobalGet) return true;
                var e = LOps.Info(n.L).Effect;
                return e == LOpEffect.None;
            default: return false;
        }
    }

    /// <summary>The pure nodes no one uses taken out, and the stores of variables nothing loads, until none is left.
    /// Returns whether anything changed.</summary>
    /// <summary>(The rounds' result made in one count and one cut: a node dead in a body stays dead once others go (they only take uses and
    /// loads away), so whatever order the dead go in, the same set goes. The uses and the variables' loads counted once, each node that
    /// goes takes its operands' uses (and a load its variable's) away, and what reaches nothing then goes too. A body whose nodes do not
    /// have ids of their own (two share one, or one is out of range) runs the rounds.)</summary>
    [ThreadStatic] static HashSet<long>? t_loaded;
    [ThreadStatic] static int[]? t_rdCount, t_rdLoads;
    [ThreadStatic] static FNode?[]? t_rdNode;
    [ThreadStatic] static bool[]? t_rdCode, t_rdDead;
    [ThreadStatic] static Stack<FNode>? t_rdWork;
    public static bool RemoveDead(FBody body)
    {
        int n = body.ValueCount, nv = body.Vars.Count;
        if (t_rdNode == null || t_rdNode.Length < n)
        {
            int k = Math.Max(n, 1024);
            t_rdCount = new int[k]; t_rdNode = new FNode?[k]; t_rdCode = new bool[k]; t_rdDead = new bool[k];
        }
        if (t_rdLoads == null || t_rdLoads.Length < nv) t_rdLoads = new int[Math.Max(nv, 256)];
        var count = t_rdCount!; var node = t_rdNode; var code = t_rdCode!; var dead = t_rdDead!; var loads = t_rdLoads;
        var work = t_rdWork ??= new Stack<FNode>();
        bool ok = true;
        try
        {
            // (one walk: the uses of each node, which nodes are code (not phis), and each variable's loads)
            bool Use(FNode x)
            {
                foreach (var a in x.A)
                {
                    int id = a.Id;
                    if ((uint)id >= (uint)n) return false;
                    var at = node[id];
                    if (at == null) { node[id] = a; count[id] = 1; }
                    else if (at == a) count[id]++;
                    else return false;
                }
                return true;
            }
            foreach (var b in body.Blocks)
            {
                foreach (var x in b.Phis) if (!Use(x) || x.Op == Opc.VarLd) { ok = false; break; }
                if (!ok) break;
                foreach (var x in b.Code)
                {
                    int id = x.Id;
                    if (!Use(x) || (uint)id >= (uint)n || code[id] || node[id] != null && node[id] != x) { ok = false; break; }
                    node[id] = x; code[id] = true;
                    if (x.Op == Opc.VarLd) { if ((ulong)x.I >= (ulong)nv) { ok = false; break; } loads[x.I]++; }
                    else if (x.Op == Opc.VarSt && (ulong)x.I >= (ulong)nv) { ok = false; break; }
                }
                if (!ok) break;
            }
            if (ok)
            {
                bool Dead(FNode x) => !x.IsTerminator && (IsPure(x) && x.Op != Opc.Phi && count[x.Id] == 0 || x.Op == Opc.VarSt && loads[x.I] == 0);
                int gone = 0;
                foreach (var b in body.Blocks)
                    foreach (var x in b.Code)
                        if (Dead(x)) { dead[x.Id] = true; work.Push(x); }
                List<FNode>?[]? storesOf = null;
                while (work.Count > 0)
                {
                    var x = work.Pop();
                    gone++;
                    foreach (var a in x.A)
                    {
                        int id = a.Id;
                        if (--count[id] == 0 && code[id] && !dead[id] && Dead(a)) { dead[id] = true; work.Push(a); }
                    }
                    if (x.Op == Opc.VarLd && --loads[x.I] == 0)
                    {
                        // (the variable read nowhere now: its stores go; found by one more walk, the first time)
                        if (storesOf == null)
                        {
                            storesOf = new List<FNode>?[nv];
                            foreach (var b in body.Blocks)
                                foreach (var y in b.Code) if (y.Op == Opc.VarSt) (storesOf[y.I] ??= []).Add(y);
                        }
                        if (storesOf[x.I] is { } ss) foreach (var s in ss) if (!dead[s.Id] && !s.IsTerminator) { dead[s.Id] = true; work.Push(s); }
                    }
                }
                if (gone == 0) return false;
                foreach (var b in body.Blocks)
                {
                    var c = b.Code;
                    int w = 0;
                    for (int i = 0; i < c.Count; i++) if (!dead[c[i].Id]) c[w++] = c[i];
                    c.RemoveRange(w, c.Count - w);
                }
                return true;
            }
        }
        finally
        {
            int m = Math.Min(n, node.Length);
            Array.Clear(node, 0, m); Array.Clear(count, 0, m); Array.Clear(code, 0, m); Array.Clear(dead, 0, m);
            Array.Clear(loads, 0, Math.Min(nv, loads.Length));
            work.Clear();
        }
        return RemoveDeadRounds(body);
    }

    static bool RemoveDeadRounds(FBody body)
    {
        bool any = false;
        var loaded = t_loaded ??= new HashSet<long>();
        for (bool again = true; again;)
        {
            again = false;
            // (the counts in the thread's arrays, cleared after: nothing keeps them past this round)
            var uses = UseCounts.Scratch(body);
            loaded.Clear();
            foreach (var b in body.Blocks)
            {
                foreach (var n in b.Phis) if (n.Op == Opc.VarLd) loaded.Add(n.I);
                foreach (var n in b.Code) if (n.Op == Opc.VarLd) loaded.Add(n.I);
            }
            try
            {
                foreach (var b in body.Blocks)
                {
                    int w = 0;
                    for (int i = 0; i < b.Code.Count; i++)
                    {
                        var n = b.Code[i];
                        bool dead = !n.IsTerminator && (IsPure(n) && n.Op != Opc.Phi && !uses.ContainsKey(n) || n.Op == Opc.VarSt && !loaded.Contains(n.I));
                        if (dead) { again = any = true; continue; }
                        b.Code.Set(w++, n);
                    }
                    b.Code.RemoveRange(w, b.Code.Count - w);
                }
            }
            finally { uses.Release(body); }
        }
        loaded.Clear();
        return any;
    }

    /// <summary>Within each block, a variable's read after a store of it is the value stored (a variable is the
    /// function's own: nothing between can change it but another store). Returns whether anything changed; the stores no
    /// read is left for are RemoveDead's.</summary>
    public static bool ForwardStores(FBody body)
    {
        using var repl = FNodeMap.Rent(body);
        // (each variable's last store in the block, by its index: the row of the value stored, stamped with the block's turn so that the
        // table needs no clearing between blocks; a variable out of the body's range keeps the dictionary)
        int nv = body.VarCount;
        var last = t_fsLast is { } l && l.Length >= nv ? l : t_fsLast = new int[Math.Max(nv, 64)];
        var turn = t_fsTurn is { } t && t.Length >= nv ? t : t_fsTurn = new int[Math.Max(nv, 64)];
        Dictionary<long, FNode>? far = null;
        int stamp = 0;
        try
        {
            foreach (var b in body.Blocks)
            {
                stamp++;
                far?.Clear();
                int w = 0;
                for (int i = 0; i < b.Code.Count; i++)
                {
                    var n = b.Code[i];
                    if (n.Op == Opc.VarSt)
                    {
                        if ((ulong)n.I < (ulong)nv) { last[n.I] = n.A[0].Ix; turn[n.I] = stamp; }
                        else (far ??= [])[n.I] = n.A[0];
                    }
                    else if (n.Op == Opc.VarLd)
                    {
                        if ((ulong)n.I < (ulong)nv) { if (turn[n.I] == stamp) { repl[n] = body.Node(last[n.I]); continue; } }
                        else if (far != null && far.TryGetValue(n.I, out var v)) { repl[n] = v; continue; }
                    }
                    b.Code.Set(w++, n);
                }
                b.Code.RemoveRange(w, b.Code.Count - w);
            }
        }
        finally { Array.Clear(turn, 0, nv); }
        ReplaceUses(body, repl);
        return repl.Count > 0;
    }
    [ThreadStatic] static int[]? t_fsLast, t_fsTurn;

    /// <summary>A variable stored once, where that store comes before every read of it (it dominates them): each read is
    /// the value stored (the value's node dominates the store, so it dominates the read too, and no other store can
    /// come between). A read in a catch that the store is not in keeps the variable: the exception may have left the
    /// try between the value and its store, where the variable still held what it held before. The passes that follow
    /// an address or an object through the variables lowering writes (FrameSlots, Fresh, the loops' loads) see the
    /// value itself. Returns whether anything changed; the stores no read is left for are RemoveDead's.</summary>
    public static bool SingleStores(FBody body, Dominance? idom = null)
    {
        // (each variable's one store by its index: the store's row + 1, -1 for several, 0 for none; a variable out of the body's range in a
        // dictionary as before. A store's place in its block by its row: the thread's arrays, cleared after)
        int nv = body.VarCount, nn = body.NodeCount;
        var store = t_ssStore is { } st0 && st0.Length >= nv ? st0 : t_ssStore = new int[Math.Max(nv, 64)];
        var at = t_ssAt is { } at0 && at0.Length >= nn ? at0 : t_ssAt = new int[Math.Max(nn, 256)];
        Dictionary<long, FNode?>? far = null;
        bool any = false;
        try
        {
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
                if (b.Code[i] is { Op: Opc.VarSt } n)
                {
                    if ((ulong)n.I < (ulong)nv) store[n.I] = store[n.I] == 0 ? n.Ix + 1 : -1;
                    else { far ??= []; far[n.I] = far.ContainsKey(n.I) ? null : n; }
                    at[n.Ix] = i;
                }
        for (int v = 0; v < nv && !any; v++) any = store[v] > 0;
        if (!any && far != null) foreach (var x in far.Values) if (x != null) { any = true; break; }
        if (!any) return false;
        FNode? StoreOf(long v) => (ulong)v < (ulong)nv ? store[v] > 0 ? body.Node(store[v] - 1) : null : far?.GetValueOrDefault(v);
        idom ??= Dominators(body);
        using var repl = FNodeMap.Rent(body);
        foreach (var b in body.Blocks)
        {
            if (!idom.ContainsKey(b)) continue;
            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.VarLd || StoreOf(n.I) is not { } s || !idom.ContainsKey(s.Block)) continue;
                if (s.Block == b ? at[s.Ix] > i : !idom.Dominates(s.Block, b)) continue;
                bool caught = false;
                for (var r = b.Region; !r.IsNull && !caught; r = r.Parent) caught = r.Kind == RegionKind.Catch && !r.Contains(s.Block.Region);
                if (caught) continue;
                repl[n] = s.A[0];
            }
        }
        if (repl.Count == 0) return false;
        foreach (var b in body.Blocks) b.Code.RemoveAll(repl.ContainsKey);
        ReplaceUses(body, repl);
        return true;
        }
        finally { Array.Clear(store, 0, nv); }
    }
    [ThreadStatic] static int[]? t_ssStore, t_ssAt;

    /// <summary>Every operand that names from names to instead.</summary>
    public static void ReplaceUses(FBody body, FNode from, FNode to)
    {
        foreach (var n in body.Nodes())
            for (int i = 0; i < n.A.Count; i++)
                if (n.A[i] == from) n.A.Set(i, to);
    }

    /// <summary>Every operand that names a key of the map names its value instead (a value that is a key itself in turn),
    /// in one pass over the body: for a pass that replaces many nodes.</summary>
    public static void ReplaceUses(FBody body, FNodeMap map)
    {
        if (map.Count == 0) return;
        foreach (var n in body.Nodes())
        {
            var a = n.A;
            for (int i = 0; i < a.Count; i++)
                if (map.TryGetValue(a[i], out var to))
                {
                    for (int guard = 0; map.TryGetValue(to, out var next) && guard < 1 << 20; guard++) to = next;
                    a.Set(i, to);
                }
        }
    }

    public static void ReplaceUses(FBody body, Dictionary<FNode, FNode> map)
    {
        if (map.Count == 0) return;
        foreach (var n in body.Nodes())
            for (int i = 0; i < n.A.Count; i++)
                if (map.TryGetValue(n.A[i], out var to))
                {
                    for (int guard = 0; map.TryGetValue(to, out var next) && guard < 1 << 20; guard++) to = next;
                    n.A.Set(i, to);
                }
    }

    // ------------------------------------------------------------------ dominators and loops

    /// <summary>The immediate dominators (exception edges included: Low/Verifier.cs); the entry is its own.</summary>
    /// <summary>Values that leave a try through its handlers or past its end go through variables: a node defined in a
    /// block of a try and used in a block outside it (a phi's operand: at the end of its predecessor) is stored to a new
    /// variable right after it and loaded before each such use. An exception may leave the try before the node runs, so
    /// such a use is never dominated by it (LowVerifier.Dominators: a catch's entry is reached from the start of every
    /// block of its try); the middle end's lowering of a high stage whose values crossed a leave makes them. Returns
    /// whether anything changed.</summary>
    public static bool SpillTryExits(FBody body)
    {
        // (the uses that leave a try, by their node, in the order found)
        var leaving = new Dictionary<FNode, List<(FNode User, int Arg, FBlock At)>>();
        void Use(FNode user, int a, FBlock at)
        {
            var n = user.A[a];
            if (n.Block.IsNull || n.Block == at || !InTry(n.Block.Region) || !Leaves(n.Block.Region, at.Region)) return;
            if (!leaving.TryGetValue(n, out var l)) leaving[n] = l = [];
            l.Add((user, a, at));
        }
        foreach (var u in body.Blocks)
        {
            foreach (var x in u.Phis) for (int a = 0; a < x.A.Count; a++) Use(x, a, u.Preds[a]);
            foreach (var x in u.Code) for (int a = 0; a < x.A.Count; a++) Use(x, a, u);
        }
        if (leaving.Count == 0) return false;
        foreach (var (n, uses) in leaving)
        {
            var d = n.Block;
            int v = body.NewVar(n.Kind).Ix;
            var st = body.Low(Opc.VarSt, VK.Void, i: v, a: [n], id: body.NextId(), block: d, pos: n.Pos, scope: n.Scope);
            int at = n.IsPhi ? 0 : d.Code.IndexOf(n) + 1;
            while (at < d.Code.Count && d.Code[at].Op == Opc.CatchVal) at++;
            d.Code.Insert(at, st);
            foreach (var (user, a, blk) in uses)
            {
                var ld = body.Low(Opc.VarLd, n.Kind, i: v, a: [], id: body.NextId(), block: blk, pos: user.Pos, scope: user.Scope);
                int i = user.IsPhi ? blk.Code.Count - (!blk.Term.IsNull ? 1 : 0) : blk.Code.IndexOf(user);
                blk.Code.Insert(i, ld);
                user.A.Set(a, ld);
            }
        }
        return true;
    }

    static bool InTry(FRegion r)
    {
        for (var x = r; !x.IsNull; x = x.Parent) if (x.Kind == RegionKind.Try) return true;
        return false;
    }

    /// <summary>Whether code in region u is outside one of the tries the region d is in.</summary>
    static bool Leaves(FRegion d, FRegion u)
    {
        for (var x = d; !x.IsNull; x = x.Parent) if (x.Kind == RegionKind.Try && !x.Contains(u)) return true;
        return false;
    }

    /// <summary>The body's dominators (LowVerifier.Dominators' rule), made once per shape of the body (FBody.LowDominance: what they are
    /// made of moves the shape version).</summary>
    public static Dominance Dominators(FBody body) => body.LowDominance;

    public static bool Dominates(Dominance idom, FBlock a, FBlock b) => idom.Dominates(a, b);

    /// <summary>A natural loop: its header and its blocks (the header's, and every block that reaches a back edge's
    /// source without passing the header).</summary>
    public sealed class Loop
    {
        public required FBlock Header;
        public readonly HashSet<FBlock> Blocks = [];
        public Loop? Parent;
        public override string ToString() => $"loop {Header} ({Blocks.Count} blocks)";
    }

    /// <summary>The natural loops (one per header, its back edges' bodies merged), innermost last. Kept on the body's shape version
    /// (FBody.LowLoops, ME-S2c): the list, the loops and their sets are read only.</summary>
    public static List<Loop> Loops(FBody body, Dominance? idom = null) => body.LowLoops(s_loopsOf).List;

    /// <summary>A body's loops as kept: the list, and the union of their blocks once asked for (LoopBlocks).</summary>
    sealed class KeptLoops(List<Loop> list) { public readonly List<Loop> List = list; public HashSet<FBlock>? Blocks; }
    static readonly Func<FBody, KeptLoops> s_loopsOf = static b => new KeptLoops(LoopsOf(b));

    static List<Loop> LoopsOf(FBody body)
    {
        WalkCount.Extra("[loops]");
        var idom = Dominators(body);
        var byHeader = new Dictionary<FBlock, Loop>();
        foreach (var b in body.Blocks)
            foreach (var s in b.Succs)
            {
                if (!idom.ContainsKey(b) || !idom.Dominates(s, b)) continue;
                if (!byHeader.TryGetValue(s, out var l)) byHeader[s] = l = new Loop { Header = s };
                l.Blocks.Add(s);
                var work = new Stack<FBlock>();
                if (l.Blocks.Add(b)) work.Push(b);
                while (work.Count > 0)
                {
                    var x = work.Pop();
                    foreach (var p in x.Preds) if (idom.ContainsKey(p) && l.Blocks.Add(p)) work.Push(p);
                }
            }
        var loops = byHeader.Values.OrderByDescending(l => l.Blocks.Count).ToList();
        for (int i = 0; i < loops.Count; i++)
            for (int j = i - 1; j >= 0; j--)
                if (loops[j].Blocks.Contains(loops[i].Header) && loops[j].Blocks.Count > loops[i].Blocks.Count) { loops[i].Parent = loops[j]; break; }
        return loops;
    }

    /// <summary>The block code goes into to run once before the loop: the one block from outside that enters it, when it
    /// goes nowhere else, or a new block (in the header's region) that the entries from outside now go through. Null when
    /// neither can be had: the header has phis, or is the entry of its region or of the body.</summary>
    public static FBlock Preheader(FBody body, Loop loop)
    {
        var h = loop.Header;
        var outside = h.Preds.Where(p => !loop.Blocks.Contains(p)).Distinct().ToList();
        if (outside.Count == 0) return default;
        if (outside.Count == 1 && outside[0].Succs.Count == 1 && outside[0].Region == h.Region && h.Preds.Count(p => p == outside[0]) == 1) return outside[0];
        if (h.Phis.Count > 0 || h == body.Blocks[0] || h.Region.Kind != RegionKind.Root && h.Region.Entry == h) return default;
        var pre = NewBlock(body, h.Region);
        pre.Code.Add(body.Low(Opc.Br, VK.Void, block: pre, id: body.NextId()));
        foreach (var p in outside)
        {
            for (int k = 0; k < p.Succs.Count; k++) if (p.Succs[k] == h) { p.Succs.Set(k, pre); pre.Preds.Add(p); }
            h.Preds.RemoveAll(x => x == p);
        }
        h.Preds.Add(pre);
        pre.Succs.Add(h);
        return pre;
    }

    /// <summary>A node put at the end of a block, before its terminator.</summary>
    public static void Append(FBlock b, FNode n)
    {
        n.Block = b;
        b.Code.Insert(!b.Term.IsNull ? b.Code.Count - 1 : b.Code.Count, n);
    }

    /// <summary>Whether node a's definition comes before node b on every path to b: an earlier node of b's block, or a
    /// node of a block that dominates b's.</summary>
    public static bool NodeDominates(Dominance idom, FNode a, FNode b)
    {
        if (a.Block == b.Block) return a.Block.Code.IndexOf(a) < b.Block.Code.IndexOf(b);
        return idom.Dominates(a.Block, b.Block);
    }

    /// <summary>The blocks reached from the block by one edge or more (exception edges included).</summary>
    public static HashSet<FBlock> ReachedFrom(FBlock from)
    {
        var seen = new HashSet<FBlock>();
        var work = new Stack<FBlock>();
        void Push(FBlock s) { if (seen.Add(s)) work.Push(s); }
        void Next(FBlock b)
        {
            foreach (var s in b.Succs) Push(s);
            for (var r = b.Region; !r.IsNull; r = r.Parent)
                if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) Push(h.Entry);
        }
        Next(from);
        while (work.Count > 0) Next(work.Pop());
        return seen;
    }

    // ------------------------------------------------------------------ constants

    /// <summary>A constant of the kind (no symbol), or null for a kind no constant has (v128, an exception's handle).</summary>
    public static FNode? Zero(FBody body, VK kind, FBlock block, int pos = -1, int scope = 0) => kind switch
    {
        VK.I32 or VK.I64 or VK.F32 or VK.F64 => body.Low(Opc.Const, kind, block: block, id: body.NextId(), pos: pos, scope: scope),
        _ => null,
    };

    /// <summary>A two-way branch or a switch on a constant (no symbol) made a branch to the one block it takes. Returns
    /// whether anything changed (the blocks no path reaches are left for Simplify).</summary>
    public static bool FoldConstBranches(FBody body)
    {
        // (no branch on a constant: nothing to fold, when the body's census for its version is kept)
        if (LowCensus.Kept(body) is { ConstBranch: false }) return false;
        bool any = false;
        foreach (var b in body.Blocks)
        {
            var t = b.Term;
            if (t is not { Op: Opc.BrIf or Opc.Switch } || t.A[0] is not { Op: Opc.Const, X: null } c) continue;
            int take = t.Op == Opc.BrIf ? (c.I != 0 ? 0 : 1) : (c.I >= 0 && c.I < b.Succs.Count - 1 ? (int)c.I : b.Succs.Count - 1);
            var target = b.Succs[take];
            SetTerminator(b, body.Low(Opc.Br, VK.Void, id: body.NextId(), pos: t.Pos, scope: t.Scope), target);
            any = true;
        }
        return any;
    }

    /// <summary>Variables (not parameters) that hold one constant wherever they are read: every store of one is a
    /// constant without a symbol, one store comes before every load (it dominates them) and no other store can follow it
    /// (none is reached from it, so it is not in a loop with another), and the loads read that store's constant. The
    /// constants a generic method's locals hold once its type arguments are known, and the zero an inlined callee's
    /// variables start with before the value it is given (ConstBranches.ConstLocals' idea). Returns whether anything
    /// changed.</summary>
    [ThreadStatic] static byte[]? t_constState;

    public static bool ConstLocals(FBody body)
    {
        int np = body.Args.Count;
        // (no store of a constant to a variable that is not a parameter: nothing, read off the body's census (made when its version has
        // none: the walk the first step below made)
        if (!LowCensus.Of(body).ConstStore) return false;
        // (first the variables every store of which is a constant without a symbol: only theirs are gathered, most variables have
        // another store and none of their lists was ever read)
        // (per variable: 0 no store, 1 every store a constant, 2 another store)
        var state = t_constState is { } ts && ts.Length >= body.Vars.Count ? ts : t_constState = new byte[Math.Max(body.Vars.Count, 256)];
        Array.Clear(state, 0, body.Vars.Count);
        bool anyConst = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.VarSt && n.I >= np)
                {
                    bool c = n.A[0] is { Op: Opc.Const, X: null };
                    ref byte st = ref state[n.I];
                    st = st == 2 || !c ? (byte)2 : (byte)1;
                    anyConst |= c;
                }
        bool Candidate(long v) => state[v] == 1;
        if (!anyConst) return false;
        var stores = new Dictionary<long, List<FNode>>();
        var loads = new Dictionary<long, List<FNode>>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.VarSt && n.I >= np && Candidate(n.I)) { if (!stores.TryGetValue(n.I, out var l)) stores[n.I] = l = []; l.Add(n); }
                else if (n.Op == Opc.VarLd && n.I >= np && Candidate(n.I)) { if (!loads.TryGetValue(n.I, out var l)) loads[n.I] = l = []; l.Add(n); }
        Dominance? idom = null;
        using var repl = FNodeMap.Rent(body);
        bool any = false;
        foreach (var (v, ls) in loads)
        {
            if (!stores.TryGetValue(v, out var ss) || ss.Any(s => s.A[0] is not { Op: Opc.Const, X: null })) continue;
            idom ??= Dominators(body);
            FNode? last = null;
            foreach (var s in ss)
            {
                if (!idom.ContainsKey(s.Block) || !ls.All(l => NodeDominates(idom, s, l))) continue;
                var reach = ReachedFrom(s.Block);
                int at = s.Block.Code.IndexOf(s);
                if (ss.All(o => o == s || !reach.Contains(o.Block) && (o.Block != s.Block || o.Block.Code.IndexOf(o) < at))) { last = s; break; }
            }
            if (last is not { } kept) continue;
            var k = kept.A[0];
            foreach (var l in ls)
            {
                var c = body.Low(Opc.Const, k.Kind, i: k.I, d: k.D, block: l.Block, id: body.NextId(), pos: l.Pos, scope: l.Scope);
                l.Block.Code.Set(l.Block.Code.IndexOf(l), c);
                repl[l] = c;
            }
            any = true;
        }
        ReplaceUses(body, repl);
        return any;
    }

    /// <summary>A copy of a body for another function (its regions, blocks, variables and nodes; the arguments the
    /// function's own, which may be more than the source's), and the source's nodes and blocks with their copies.</summary>
    public static FBody CloneBody(FBody src, LowFunction to, out Dictionary<FNode, FNode> nodes, out Dictionary<FBlock, FBlock> blocks)
    {
        var body = new FBody(to, src);
        var regions = new Dictionary<FRegion, FRegion>();
        foreach (var r in src.Regions)
        {
            var nr = body.LowRegion(r.Kind, tag: r.Tag, catchRef: r.CatchRef);
            nr.Start = r.Start; nr.End = r.End;
            regions[r] = nr;
            body.Regions.Add(nr);
        }
        body.Root = regions[src.Root];
        foreach (var r in src.Regions)
        {
            var nr = regions[r];
            if (!r.Parent.IsNull) { nr.Parent = regions[r.Parent]; nr.Parent.Children.Add(nr); }
            if (!r.Try.IsNull) nr.Try = regions[r.Try];
            foreach (var h in r.Handlers) nr.Handlers.Add(regions[h]);
        }
        blocks = [];
        foreach (var b in src.Blocks) blocks[b] = NewBlock(body, regions[b.Region]);
        foreach (var (r, nr) in regions) if (r.Kind != RegionKind.Root) nr.Entry = blocks[r.Entry];
        foreach (var v in src.Vars) { var nv = body.NewVar(v.Kind); nv.ArgIndex = v.ArgIndex; nv.InFrame = v.InFrame; nv.Offset = v.Offset; }
        var map = new Dictionary<FNode, FNode>();
        nodes = map;
        var entry = body.Blocks[0];
        for (int i = 0; i < to.Sig.Params.Length; i++)
        {
            var a = body.Low(Opc.Arg, to.Sig.Params[i], i: i, id: body.NextId(), block: entry);
            body.Args.Add(a);
            if (i < src.Args.Count) map[src.Args[i]] = a;
        }
        var made = new List<(FNode, FNode)>();
        foreach (var b in src.Blocks)
        {
            var nb = blocks[b];
            foreach (var x in b.PhisThenCode())
            {
                var c = body.Low(x.Op, x.Kind, l: x.L, x: x.X, i: x.I, d: x.D, sub: x.Sub, small: x.Small, unsigned: x.Unsigned, ovf: x.Ovf, @volatile: x.Volatile,
                    pos: x.Pos, scope: x.Scope, cause: x.Cause, probes: x.Probes, moves: x.Moves, block: nb, id: body.NextId());
                (x.Op == Opc.Phi ? nb.Phis : nb.Code).Add(c);
                map[x] = c;
                made.Add((x, c));
            }
            foreach (var t in b.Succs) nb.Succs.Add(blocks[t]);
            foreach (var p in b.Preds) nb.Preds.Add(blocks[p]);
        }
        foreach (var (x, c) in made) c.SetArgs([.. x.A.Select(a => map[a])]);
        return body;
    }

    // ------------------------------------------------------------------ the module

    /// <summary>The functions an exception can leave: those that throw (or rethrow), call indirectly, are imports (the
    /// host may throw), or call one that can (a forwarder: its target).</summary>
    public static HashSet<LowFunction> MayThrow(LowModule m)
    {
        // (the bodies' own facts kept on the functions (Scan), read again only for the bodies changed since (Touch); the
        // propagation over the callers, linear, each time: a fact may also go away when a body changes)
        var fns = Scans(m);
        var may = new HashSet<LowFunction>();
        // (the callers of each function as one array of caller indices by callee, each callee's in the order the calls were met: counted,
        // then placed, no list per callee)
        Number(fns);
        int n = fns.Count;
        int Ix(LowFunction g) => g.Place is int x && (uint)x < (uint)n && fns[x] == g ? x : -1;
        var start = new int[fns.Count + 1];
        for (int i = 0; i < fns.Count; i++)
        {
            var f = fns[i];
            if (f.Dead) continue;
            foreach (var g in f.CallScan!.Calls) if (Ix(g) is int x and >= 0) start[x + 1]++;
            if (f.ForwardTo != null && Ix(f.ForwardTo) is int y and >= 0) start[y + 1]++;
        }
        for (int i = 0; i < fns.Count; i++) start[i + 1] += start[i];
        var callers = new int[start[fns.Count]];
        var fill = new int[fns.Count];
        var work = new Stack<int>();
        for (int i = 0; i < fns.Count; i++)
        {
            var f = fns[i];
            if (f.Dead) continue;
            var s = f.CallScan!;
            foreach (var g in s.Calls) if (Ix(g) is int x and >= 0) callers[start[x] + fill[x]++] = i;
            if (f.ForwardTo != null && Ix(f.ForwardTo) is int y and >= 0) callers[start[y] + fill[y]++] = i;
            if (s.Throws && may.Add(f)) work.Push(Ix(f));
        }
        while (work.Count > 0)
        {
            int x = work.Pop();
            for (int k = start[x]; k < start[x + 1]; k++) { var c = fns[callers[k]]; if (may.Add(c)) work.Push(Ix(c)); }
        }
        return may;
    }

    /// <summary>Each function's place in the list (LowFunction.Place), the first where one is in it twice. A place is read only
    /// where it holds the function (Ix above): a function of another list, or numbered before the list changed, has none.
    /// (The call graph's walks over the module looked every callee up in a table of the module's functions, 45,000 in f449,
    /// a few hundred thousand times each: f449 spent 230-410 ms of the low passes' wall in them on the compile thread.)</summary>
    static void Number(List<LowFunction> fns)
    {
        for (int i = fns.Count - 1; i >= 0; i--) fns[i].Place = i;
    }

    /// <summary>How many calls name each function (in the order the calls are first met, as one count at a time made it).</summary>
    public static Dictionary<LowFunction, int> CallCounts(LowModule m)
    {
        var fns = Scans(m);
        Number(fns);
        int n = fns.Count;
        var count = new int[n];
        int distinct = 0;
        foreach (var f in fns)
            if (!f.Dead)
                foreach (var g in f.CallScan!.Calls)
                    if (g.Place is int x && (uint)x < (uint)n && fns[x] == g) { if (count[x]++ == 0) distinct++; }
                    else distinct++;
        var calls = new Dictionary<LowFunction, int>(distinct);
        // (each callee put in when its first call is met, with its count; one outside the list counted as it comes)
        foreach (var f in fns)
            if (!f.Dead)
                foreach (var g in f.CallScan!.Calls)
                    if (g.Place is int x && (uint)x < (uint)n && fns[x] == g) { if (count[x] != 0) { calls[g] = count[x]; count[x] = 0; } }
                    else calls[g] = calls.GetValueOrDefault(g) + 1;
        return calls;
    }

    static readonly LowFunction[] s_noCalls = [];

    /// <summary>The module's functions, each but the dead with its scan (LowFunction.CallScan) made for its body as it is now: the ones
    /// missing or made of another body read on every core, each body on its own.</summary>
    public static List<LowFunction> Scans(LowModule m)
    {
        var fns = m.Functions;
        List<int>? stale = null;
        for (int i = 0; i < fns.Count; i++)
            if (!fns[i].Dead && (fns[i].CallScan is not { } s || s.Body != fns[i].Body)) (stale ??= []).Add(i);
        if (stale != null) BodyKey.Each(stale.Count, k => { var f = fns[stale[k]]; f.CallScan = Scan(f); });
        return fns;
    }

    /// <summary>One body's scan: whether it throws itself and whom it calls, in its order (read off the body's census, LowCensus: made in
    /// one walk with the other facts the passes start from, and kept on the body's version).</summary>
    public static LowCallScan Scan(LowFunction f)
    {
        if (f.Body == null) return new LowCallScan(null, f.IsImport, s_noCalls);
        var c = LowCensus.Of(f.Body);
        return new LowCallScan(f.Body, f.IsImport || c.Throws, c.Calls, c.Others);
    }

    /// <summary>(IL2NATIVE_VALIDATE) The scan made by walking the body, as before the census: Graph.CheckKept compares the kept scan with it.</summary>
    static LowCallScan ScanByWalk(LowFunction f)
    {
        bool t = f.IsImport;
        if (f.Body == null) return new LowCallScan(null, t, s_noCalls);
        var l = new List<LowFunction>();
        foreach (var b in f.Body.Blocks)
            foreach (var n in b.Code)
                if (n.Op is Opc.Throw or Opc.Rethrow or Opc.CallI) t = true;
                else if (n.Op == Opc.Call && n.X is LowFunction g) l.Add(g);
        return new LowCallScan(f.Body, t, l.Count == 0 ? s_noCalls : l.ToArray());
    }

    /// <summary>(IL2NATIVE_VALIDATE) Whether the function's kept scan and the facts kept on it are what its body gives now: a pass
    /// that changed the body without letting the scan go (Touch) is found here. Null when they are, or nothing is kept.</summary>
    public static string? CheckKept(LowFunction f)
    {
        if (Current(f) is not { } s) return null;
        var now = ScanByWalk(f);
        if (now.Throws != s.Throws || !now.Calls.AsSpan().SequenceEqual(s.Calls)) return $"{f.Name}: its kept scan is not its body's (a pass changed the body and kept the scan)";
        var c = LowCensus.Of(f.Body!);
        if (c.LoopCallsMade && LoopCallsOf(f.Body!) is var l && !(l == null ? c.LoopCalls == null : c.LoopCalls is List<LowFunction> kl && l.SequenceEqual(kl)))
            return $"{f.Name}: its kept loop calls are not its body's";
        if (LowCensus.Check(f.Body!) is { } wrong) return $"{f.Name}: its kept census is not its body's ({wrong})";
        return Forwards.CheckMergeKey(f, s) ?? Inliner.CheckMeasures(f, s);
    }

    /// <summary>A body changed in place: its scan is made again when next asked.</summary>
    public static void Touch(LowFunction f) { f.CallScan = null; f.Edits++; }
    public static void Touch(IEnumerable<LowFunction> fs) { foreach (var f in fs) Touch(f); }
    public static void TouchAll(LowModule m) { foreach (var f in m.Functions) Touch(f); }

    /// <summary>A schedule for a pass that reads its callees' bodies as the pass leaves them (the inliner's rounds, the frames'
    /// promotion): the functions by levels of the call graph's components, callees first. Every function of a level has every
    /// callee it depends on in an earlier level, so the level's functions run on every core and none reads a body being
    /// changed; a component of several functions (a recursion) is one unit, its functions in list order on one thread.
    /// Levels and units are in list order, so the schedule does not depend on the workers. deps(i): the indices i depends on.</summary>
    public static List<List<int[]>> Levels(int count, Func<int, IEnumerable<int>> deps)
    {
        // (Tarjan's components, iteratively: the call graph is deep; a component is found after every component it reaches)
        var index = new int[count]; var low = new int[count]; var comp = new int[count];
        Array.Fill(index, -1);
        var stack = new Stack<int>(); var onStack = new bool[count];
        var comps = new List<List<int>>();
        int next = 0;
        var frames = new Stack<(int v, IEnumerator<int> e)>();
        for (int r = 0; r < count; r++)
        {
            if (index[r] >= 0) continue;
            index[r] = low[r] = next++; stack.Push(r); onStack[r] = true;
            frames.Push((r, deps(r).GetEnumerator()));
            while (frames.Count > 0)
            {
                var (v, e) = frames.Peek();
                if (e.MoveNext())
                {
                    int w = e.Current;
                    if (w == v) continue;
                    if (index[w] < 0) { index[w] = low[w] = next++; stack.Push(w); onStack[w] = true; frames.Push((w, deps(w).GetEnumerator())); }
                    else if (onStack[w]) low[v] = Math.Min(low[v], index[w]);
                    continue;
                }
                frames.Pop();
                if (frames.Count > 0) { int u = frames.Peek().v; low[u] = Math.Min(low[u], low[v]); }
                if (low[v] != index[v]) continue;
                var c = new List<int>();
                int x;
                do { x = stack.Pop(); onStack[x] = false; comp[x] = comps.Count; c.Add(x); } while (x != v);
                comps.Add(c);
            }
        }
        // (a component's level: one above the highest of the components it depends on; components come out callees first)
        var level = new int[comps.Count];
        int top = 0;
        for (int c = 0; c < comps.Count; c++)
        {
            int l = 0;
            foreach (int v in comps[c])
                foreach (int w in deps(v))
                    if (comp[w] != c) l = Math.Max(l, level[comp[w]] + 1);
            level[c] = l; top = Math.Max(top, l);
        }
        var levels = new List<List<int[]>>(top + 1);
        for (int l = 0; l <= top; l++) levels.Add([]);
        // (units in list order of their first function, a unit's functions in list order)
        var units = new int[comps.Count][];
        for (int c = 0; c < comps.Count; c++) { var u = comps[c].ToArray(); Array.Sort(u); units[c] = u; }
        var byFirst = Enumerable.Range(0, comps.Count).OrderBy(c => units[c][0]).ToArray();
        foreach (int c in byFirst) levels[level[c]].Add(units[c]);
        return levels;
    }

    /// <summary>The blocks inside a loop (a natural loop's).</summary>
    /// <summary>For each function of the list, the functions its loops' blocks call, in the body's order (null: none). Each
    /// body is read on its own, on every core.</summary>
    public static List<LowFunction>?[] LoopCalls(IReadOnlyList<LowFunction> fns)
    {
        var r = new List<LowFunction>?[fns.Count];
        BodyKey.Each(fns.Count, i =>
        {
            if (fns[i].Body is not { } body || fns[i].Dead) return;
            // (the body's answer kept on its census while the body's version is the same (LowCensus); a body that calls no function
            // calls none in a loop either)
            var c = LowCensus.Of(body);
            if (c.LoopCallsMade) { r[i] = (List<LowFunction>?)c.LoopCalls; return; }
            var l = c.Calls.Length == 0 ? null : LoopCallsOf(body);
            c.LoopCalls = l; c.LoopCallsMade = true;
            r[i] = l;
        });
        return r;
    }

    /// <summary>The functions the body's loops' blocks call, in the body's order (null: none).</summary>
    public static List<LowFunction>? LoopCallsOf(FBody body)
    {
        HashSet<FBlock>? loops = null;
        List<LowFunction>? l = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is LowFunction g && (loops ??= LoopBlocks(body)).Contains(b)) (l ??= []).Add(g);
        return l;
    }

    /// <summary>The function's scan when it is the one of its body as the body is now (not let go since it was made, nor made of
    /// another body), else null.</summary>
    public static LowCallScan? Current(LowFunction f) => f.CallScan is { } s && s.Body == f.Body && f.Body != null ? s : null;

    /// <summary>The function's scan for its body as it is now: the kept one when it is current, else made (and kept). For any
    /// function with a body, dead or not (a dead one's is never read by the module's facts, which skip the dead).</summary>
    public static LowCallScan ScanOf(LowFunction f) => Current(f) ?? (f.CallScan = Scan(f));

    /// <summary>The blocks of the body's loops (kept with the loops, FBody.LowLoops: read only; a pass that adds to it copies it).</summary>
    public static HashSet<FBlock> LoopBlocks(FBody body)
    {
        var k = body.LowLoops(s_loopsOf);
        if (k.Blocks != null) return k.Blocks;
        var r = new HashSet<FBlock>();
        foreach (var l in k.List) r.UnionWith(l.Blocks);
        return k.Blocks = r;
    }

    /// <summary>The innermost loop each block is in.</summary>
    public static Dictionary<FBlock, Loop> LoopOf(List<Loop> loops)
    {
        var of = new Dictionary<FBlock, Loop>();
        foreach (var l in loops) foreach (var b in l.Blocks) of[b] = l; // (innermost last: it wins)
        return of;
    }
}
