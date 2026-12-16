#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Count traffic lowering leaves that has no effect (section 4: ownership):
/// - `r = retain(x); release(x)` (a return of an owned variable) is x;
/// - a release of a variable that is still zero (its first assignment releases the "previous" value; a cleanup handler
///   releases a variable no throwing node can see set) goes: a forward dataflow over the blocks, exception edges
///   included, of the variables that may be non-zero;
/// - a borrow: a value retained into a variable and released again before anything could drop the owner's reference
///   (no call, store or other block in between, nothing else reads the variable), without threads (another thread may
///   drop the owner's reference meanwhile: the count keeps the value alive);
/// - a try whose one handler is left with nothing to do but throw the exception again (catch everything, rethrow) goes,
///   its code in the region around.
/// </summary>
public static class CountPairs
{

    static bool IsRetain(FNode n) => n.Op == Opc.Call && n.X is LowFunction g && Roles.Is(g, Roles.Retain) && n.A.Count == 1 && n.Kind == VK.I32;
    static bool IsRelease(FNode n) => n.Op == Opc.Call && n.X is LowFunction g && Roles.Is(g, Roles.Release) && n.A.Count == 1;

    /// <summary>Whether the body calls a retain, and a release (its scan's calls: every call the rewrites below look at).</summary>
    static (bool Retains, bool Releases) Counts(LowCallScan s)
    {
        bool retains = false, releases = false;
        foreach (var g in s.Calls) { if (Roles.Is(g, Roles.Retain)) retains = true; if (Roles.Is(g, Roles.Release)) releases = true; }
        return (retains, releases);
    }

    /// <summary>Returns whether the function changed. (In a group, a pass before it that changed the body has let the scan go: Graph.Touch.)</summary>
    public static bool Run(LowFunction f, bool threads)
    {
        if (f.Body == null || f.ForwardTo != null) return false;
        var body = f.Body;
        // (a body that calls no count function has no pair, transfer, zero release or borrow: its scan says so, kept or made and kept)
        bool any = false;
        // (a pair, a transfer and a borrow each take out a retain and a release: none without both; a zero release, a release. Each
        // rewrite of these that has nothing to start from changes nothing, so it is not run: the same body after)
        var (retains, releases) = Counts(Graph.ScanOf(f));
        if (retains && releases)
        {
            any = Pairs(body);
            any |= Transfers(body);
        }
        if (releases) any |= ZeroReleases(body);
        if (retains && releases && !threads) any |= Borrows(body);
        // (the reads the releases that went leave are taken out first: a handler is empty only without them)
        if (any) Graph.RemoveDead(body);
        if (EmptyCleanups(body)) any = true;
        if (any) { Graph.Simplify(body); Graph.RemoveDead(body); }
        return any;
    }

    /// <summary>A value read from a variable, or the node itself: the variable's index, or -1.</summary>
    static long VarOf(FNode n) => n.Op == Opc.VarLd ? n.I : -1;

    /// <summary>`r = retain(x); release(x)` with nothing between but reads of variables and constants (and no store of x):
    /// r is x.</summary>
    static bool Pairs(FBody body)
    {
        using var repl = FNodeMap.Rent(body);
        using var gone = FRowSet.Rent(body);
        foreach (var b in body.Blocks)
        {
            var code = b.Code;
            for (int i = 0; i < code.Count; i++)
            {
                var r = code[i];
                if (!IsRetain(r)) continue;
                var x = r.A[0];
                for (int j = i + 1; j < code.Count; j++)
                {
                    var y = code[j];
                    if (IsRelease(y))
                    {
                        var z = y.A[0];
                        if (z == x || VarOf(z) >= 0 && VarOf(z) == VarOf(x)) { repl[r] = x; gone.Add(r); gone.Add(y); }
                        break;
                    }
                    if (y.Op is Opc.VarLd or Opc.Const) continue;
                    break;
                }
            }
        }
        if (gone.Count == 0) return false;
        foreach (var b in body.Blocks) b.Code.RemoveAll(gone.Contains);
        Graph.ReplaceUses(body, repl);
        return true;
    }

    /// <summary>`p = n; ...; n = something else` (a list walked with the node before it kept, a rotation of variables):
    /// p's new count and the release of n's old one cancel, n's count becomes p's. From `r = retain(n); [release(p);]
    /// p = r; ...; release(n); n = x` to `p = n; ...; n = x`, with nothing in between that reads n, writes p or n or
    /// releases p's value (p holds the object all the way, so it is destroyed no earlier than before), nothing that can
    /// throw (the handler would release n) and no other block.</summary>
    static bool Transfers(FBody body)
    {
        using var repl = FNodeMap.Rent(body);
        using var gone = FRowSet.Rent(body);
        foreach (var b in body.Blocks)
        {
            var code = b.Code;
            for (int i = 0; i < code.Count; i++)
            {
                var r = code[i];
                if (!IsRetain(r) || r.A[0].Op != Opc.VarLd || gone.Contains(r)) continue;
                long n = r.A[0].I;
                int k = i + 1;
                // (the release of p's old value, read from p, between)
                FNode? set = null;
                for (; k < code.Count; k++)
                {
                    var y = code[k];
                    if (y.Op == Opc.VarSt) { if (y.A[0] == r && y.I != n) set = y; break; }
                    if (y.Op is Opc.VarLd or Opc.Const) continue;
                    if (IsRelease(y) && k + 1 < code.Count) continue;
                    break;
                }
                if (set is not { } setter) continue;
                long p = setter.I;
                bool other = false;
                for (int q = i + 1; q < k && !other; q++) { var y = code[q]; other = IsRelease(y) && !(y.A[0].Op == Opc.VarLd && y.A[0].I == p); }
                if (other) continue;
                // (the reads of n after the store: only whether each is the release's own operand is asked)
                FNode? read1 = null; bool manyReads = false;
                for (int q = k + 1; q < code.Count; q++)
                {
                    var y = code[q];
                    if (y.Op == Opc.VarLd) { if (y.I == n) { if (read1 == null) read1 = y; else if (read1 != y) manyReads = true; } continue; }
                    if (y.Op == Opc.VarSt) { if (y.I == n || y.I == p) break; continue; }
                    if (IsRelease(y))
                    {
                        var a = y.A[0];
                        if (a.Op == Opc.VarLd && a.I == n)
                        {
                            // (n written right after: its old value's count is p's now)
                            int w = q + 1;
                            while (w < code.Count && code[w].Op == Opc.Const) w++;
                            if (w < code.Count && code[w] is { Op: Opc.VarSt } st && st.I == n && !manyReads && (read1 == null || read1 == a) && !gone.Contains(y))
                            {
                                repl[r] = r.A[0]; gone.Add(r); gone.Add(y);
                            }
                            break;
                        }
                        if (a.Op == Opc.VarLd && a.I == p) break;
                        continue;
                    }
                    if (IsRetain(y)) continue;
                    if (y.Op is Opc.Call or Opc.CallI || y.IsTerminator) break;
                }
            }
        }
        if (gone.Count == 0) return false;
        foreach (var b in body.Blocks) b.Code.RemoveAll(gone.Contains);
        Graph.ReplaceUses(body, repl);
        return true;
    }

    [ThreadStatic] static ulong[]? t_st, t_ever;
    [ThreadStatic] static HashSet<FNode>? t_zero;
    static ulong[] Scratch(ref ulong[]? a, int n) => a is { } x && x.Length >= n ? x : a = new ulong[Math.Max(n, 16)];

    /// <summary>The releases of a variable that is zero wherever they are reached.</summary>
    static bool ZeroReleases(FBody body)
    {
        int nv = body.Vars.Count, np = body.Args.Count;
        if (nv == 0) return false;
        // may-be-non-zero variables at each block's start (none: not reached), a bit per variable; the parameters hold their arguments
        // (the states are words throughout: a merge, a load and the every-state's copy are a word at a time, not a variable at a time;
        // a body of a thousand variables and thousands of blocks paid nv per block visit)
        int words = (nv + 63) >> 6;
        // (each block's start state in one array of the thread's, words per block by the block's row, and whether it has one: a
        // dictionary of blocks and an array per block before, ME-S2b)
        int nb = body.BlockCount;
        var inS = Scratch(ref t_inS, nb * words);
        var has = t_has is { } h0 && h0.Length >= nb ? h0 : t_has = new bool[Math.Max(nb, 64)];
        var queued = t_queued is { } q0 && q0.Length >= nb ? q0 : t_queued = new bool[Math.Max(nb, 64)];
        try
        {
        int e0 = body.Blocks[0].Ix;
        for (int p = 0; p < np && p < nv; p++) inS[e0 * words + (p >> 6)] |= 1UL << p;
        has[e0] = true;
        var work = new Stack<FBlock>();
        work.Push(body.Blocks[0]);
        queued[e0] = true;
        bool Merge(FBlock s, ulong[] v)
        {
            bool ch = !has[s.Ix];
            has[s.Ix] = true;
            int o = s.Ix * words;
            for (int w = 0; w < words; w++) { ulong add = v[w] & ~inS[o + w]; if (add != 0) { inS[o + w] |= add; ch = true; } }
            return ch;
        }
        // (the walk's state and its every-state: the thread's scratch, copied into at each visit; the bits past nv stay zero)
        var st = Scratch(ref t_st, words); var ever = Scratch(ref t_ever, words);
        var zero = t_zero ??= [];
        bool Queue(FBlock s) { if (queued[s.Ix]) return false; queued[s.Ix] = true; return true; }
        while (work.Count > 0)
        {
            var b = work.Pop();
            queued[b.Ix] = false;
            Array.Copy(inS, b.Ix * words, st, 0, words);
            // (a handler is entered from anywhere in its try: every state the block has on the way)
            Array.Copy(st, ever, words);
            Walk(b, st, ever, null, zero);
            foreach (var s in b.Succs) if (Merge(s, st) && Queue(s)) work.Push(s);
            for (var r = b.Region; !r.IsNull; r = r.Parent)
                if (r.Kind == RegionKind.Try) foreach (var h in r.Handlers) if (Merge(h.Entry, ever) && Queue(h.Entry)) work.Push(h.Entry);
        }
        using var gone = FRowSet.Rent(body);
        foreach (var b in body.Blocks)
        {
            if (!has[b.Ix]) continue;
            Array.Copy(inS, b.Ix * words, st, 0, words);
            Walk(b, st, null, gone, zero);
        }
        if (gone.Count == 0) return false;
        foreach (var b in body.Blocks) b.Code.RemoveAll(gone.Contains);
        return true;
        }
        finally { Array.Clear(inS, 0, nb * words); Array.Clear(has, 0, nb); Array.Clear(queued, 0, nb); }
    }
    [ThreadStatic] static ulong[]? t_inS;
    [ThreadStatic] static bool[]? t_has, t_queued;

    /// <summary>A block's nodes in order from a state of the variables that may be non-zero (a bit each): a value is zero when it
    /// is the constant or a read of a variable that is zero there (a copy of one); a store sets its variable's state.
    /// ever: each variable that may be non-zero somewhere in the block; gone: the releases of zero values.</summary>
    static void Walk(FBlock b, ulong[] st, ulong[]? ever, FRowSet? gone, HashSet<FNode> zero)
    {
        zero.Clear();
        bool IsZero(FNode v) => v is { Op: Opc.Const, X: null, I: 0 } || zero.Contains(v);
        foreach (var n in b.Code)
        {
            if (n.Op == Opc.VarLd && (st[n.I >> 6] & (1UL << (int)n.I)) == 0) zero.Add(n);
            else if (n.Op == Opc.VarSt)
            {
                ulong bit = 1UL << (int)n.I;
                if (IsZero(n.A[0])) st[n.I >> 6] &= ~bit;
                else { st[n.I >> 6] |= bit; if (ever != null) ever[n.I >> 6] |= bit; }
            }
            else if (gone != null && IsRelease(n) && IsZero(n.A[0])) gone.Add(n);
        }
    }

    /// <summary>`t = retain(v); ...; release(t)`, all in one block, t read nowhere but between (its other stores are read
    /// by nothing), and nothing between that calls or writes memory: neither count is needed.</summary>
    static bool Borrows(FBody body)
    {
        var reads = new Dictionary<long, List<FNode>>();
        foreach (var n in body.Nodes())
            if (n.Op == Opc.VarLd) { if (!reads.TryGetValue(n.I, out var l)) reads[n.I] = l = []; l.Add(n); }
        var uses = Graph.Uses(body);
        using var repl = FNodeMap.Rent(body);
        using var gone = FRowSet.Rent(body);
        foreach (var b in body.Blocks)
        {
            var code = b.Code;
            for (int i = 0; i + 1 < code.Count; i++)
            {
                var r = code[i];
                if (!IsRetain(r) || code[i + 1] is not { Op: Opc.VarSt } set || set.A[0] != r || uses.GetValueOrDefault(r) != 1) continue;
                long t = set.I;
                if (t < body.Args.Count || !reads.TryGetValue(t, out var rl) || rl.Any(x => x.Block != b || code.IndexOf(x) < i)) continue;
                int last = rl.Max(x => code.IndexOf(x));
                if (last < i) continue;
                var rd = code[last];
                // the release of the last read, right after the reads: nothing between calls or writes
                int relAt = -1;
                for (int j = i + 2; j < code.Count; j++)
                {
                    var y = code[j];
                    if (IsRelease(y)) { if (y.A[0] == rd && j > last) relAt = j; break; }
                    if (y.Op is Opc.Call or Opc.CallI || y.IsTerminator || y.Op == Opc.VarSt && y.I == t) break;
                    if (y.Op == Opc.Lo && LOps.Info(y.L).Effect.HasFlag(LOpEffect.Writes)) break;
                }
                if (relAt < 0 || uses.GetValueOrDefault(rd) < 1) continue;
                repl[r] = r.A[0];
                gone.Add(r); gone.Add(code[relAt]);
            }
        }
        if (gone.Count == 0) return false;
        foreach (var b in body.Blocks) b.Code.RemoveAll(gone.Contains);
        Graph.ReplaceUses(body, repl);
        return true;
    }

    /// <summary>The tries whose one handler catches everything and only throws it again: the try goes (its blocks and
    /// regions into the region around it), and the handler's code, which nothing reaches then, with it.</summary>
    internal static bool EmptyCleanups(FBody body)
    {
        bool any = false;
        foreach (var t in body.Regions.Where(r => r.Kind == RegionKind.Try).ToList())
        {
            if (t.Handlers is not [{ Tag: null, CatchRef: true } h] || h.Children.Count > 0) continue;
            if (!OnlyRethrows(body, h)) continue;
            var outer = t.Parent!;
            foreach (var b in t.Blocks) { b.Region = outer; outer.Blocks.Add(b); }
            t.Blocks.Clear();
            foreach (var c in t.Children.Where(c => c != h)) { c.Parent = outer; outer.Children.Add(c); }
            outer.Children.Remove(t);
            body.Regions.Remove(t);
            // (the handler's blocks are reached by nothing now: they go with the unreached blocks, in the region around)
            var hp = h.Parent!;
            foreach (var b in h.Blocks) { b.Region = hp == t ? outer : hp; b.Region.Blocks.Add(b); }
            h.Blocks.Clear();
            hp.Children.Remove(h);
            body.Regions.Remove(h);
            any = true;
        }
        if (any) LowBuilder.Prune(body);
        return any;
    }

    /// <summary>The handler's code, and the blocks only it reaches, do nothing but keep the exception in variables and
    /// throw it again.</summary>
    static bool OnlyRethrows(FBody body, FRegion h)
    {
        var set = new HashSet<FBlock>();
        var work = new Stack<FBlock>();
        set.Add(h.Entry); work.Push(h.Entry);
        while (work.Count > 0)
        {
            var b = work.Pop();
            foreach (var s in b.Succs) if (set.Add(s)) work.Push(s);
        }
        // (the exception's handle: the caught value, and the variables that only it, or one another, is stored in)
        var exnVars = new HashSet<long>();
        foreach (var b in set)
        {
            if (b != h.Entry && b.Preds.Any(p => !set.Contains(p))) return false;
            if (b != h.Entry && b.Region != h && !(b.Region.Kind == RegionKind.Root || !h.Try.IsNull && b.Region == h.Try.Parent)) return false;
            foreach (var n in b.Code)
                switch (n.Op)
                {
                    case Opc.CatchVal when n.I == -1: break;
                    case Opc.VarSt when n.A[0].Op == Opc.CatchVal || n.A[0].Op == Opc.VarLd && n.A[0].Kind == VK.Exn: exnVars.Add(n.I); break;
                    case Opc.VarLd when n.Kind == VK.Exn: break;
                    case Opc.Br: break;
                    case Opc.Rethrow when n.A[0].Op == Opc.CatchVal || n.A[0].Op == Opc.VarLd: break;
                    default: return false;
                }
        }
        // (no other store of those variables in the body: what they hold is this handler's exception)
        foreach (var b in body.Blocks)
            if (!set.Contains(b))
                foreach (var n in b.Code)
                    if (n.Op is Opc.VarSt or Opc.VarLd && exnVars.Contains(n.I)) return false;
        foreach (var b in set)
            foreach (var n in b.Code)
                if (n.Op == Opc.VarLd && !exnVars.Contains(n.I)) return false;
        return true;
    }
}
