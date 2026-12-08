#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// A release whose call says what class the object is of exactly (the call's I: the class's type id plus one, set by
/// lowering where it knows the class), where destroying such an object only frees it (LowModule.LeafDestroy): the
/// count's test and the class's own destruction, in place of the call that would find the class by the object's type. A
/// count below zero is an object that is never freed. In a loop the test is written out; elsewhere it is a call of the
/// one function that does it for the class ("rt.release of ..."), no larger than the call it replaces. A flat class
/// (not a leaf, LowModule.FlatDestroy): only in a loop or a small function, and only with its destruction written out
/// in place: a class's own destruction is a function of a few nodes with few callers, which the engine's baseline code
/// runs for its first several hundred thousand calls, slower than the shared rt.release, which every release of the
/// program has made hot (tools/kernels/colstr-parts.cs "(100 objects alone)": 568 ns to 757 with the call). Runs when
/// the module names its release function and leaf destructions (a program without threads); IL2NATIVE_NO_LEAF_RELEASES=1
/// turns it off.
/// </summary>
public static class LeafReleases
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LEAF_RELEASES") == "1";
    /// <summary>A flat class's destruction is written in place outside loops too in a function of no more than this
    /// many nodes (IL2NATIVE_IN_PLACE_SMALL=n, 0 for none): an accessor the engine puts into its callers' loops,
    /// List&lt;T&gt;'s indexer compiled for a sealed class above all (tools/kernels/alloc-parts.cs through a List: made
    /// over old ones 600 ns to 400, let go 700 to 570-600; modules 0.3% larger).</summary>
    static readonly int s_inPlaceSmall = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_IN_PLACE_SMALL"), out var ips) ? ips : 60;
    /// <summary>IL2NATIVE_NO_DESTROY_IN_PLACE=1: in a loop a release that names its class calls the class's destruction,
    /// and a flat class's goes through rt.release.</summary>
    static readonly bool s_noDestroyInPlace = Environment.GetEnvironmentVariable("IL2NATIVE_NO_DESTROY_IN_PLACE") == "1";
    /// <summary>IL2NATIVE_DESTROY_IN_PLACE_BREAK=1 (the proof that the copy written in place is the destruction): the copy
    /// leaves out the releases of the object's fields.</summary>
    static readonly bool s_destroyInPlaceBreak = Environment.GetEnvironmentVariable("IL2NATIVE_DESTROY_IN_PLACE_BREAK") == "1";
    /// <summary>IL2NATIVE_COUNT_RC: a call in loops too, where the site counters see it.</summary>
    static readonly bool s_countRc = Environment.GetEnvironmentVariable("IL2NATIVE_COUNT_RC") == "1";
    /// <summary>IL2NATIVE_NO_HINT_CLEAR=1: the class's name stays on the releases left (without it the bodies that differ
    /// by nothing else are the same again for the merge).</summary>
    static readonly bool s_noHintClear = Environment.GetEnvironmentVariable("IL2NATIVE_NO_HINT_CLEAR") == "1";

    sealed class State
    {
        public required LowModule M;
        public readonly Dictionary<long, LowFunction?> DestroyOf = [], FlatOf = [];
        public readonly Dictionary<LowFunction, bool> InPlace = [];
        public readonly Dictionary<LowFunction, LowFunction> ReleaseOf = [];
        public readonly Dictionary<LowFunction, LowFunction> LeafOfRelease = [];
    }

    /// <summary>Returns the functions it changed.</summary>
    public static HashSet<LowFunction> Run(LowModule m)
    {
        var changed = new HashSet<LowFunction>();
        if (Off || m.ReleaseFn == null || m.LeafDestroy == null) return changed;
        var st = new State { M = m };
        foreach (var f in m.Functions.ToList())
        {
            if (f.Body == null || f.ForwardTo != null) continue;
            List<Node>? sites = null;
            foreach (var b in f.Body.Blocks)
                foreach (var n in b.Code)
                    if (IsHinted(m, n) && (DestroyOf(st, n.I) != null || FlatOf(st, n.I) != null)) (sites ??= []).Add(n);
            if (sites == null) continue;
            var loops = Graph.LoopBlocks(f.Body);
            int size = Inliner.Size(f.Body);
            bool any = false;
            foreach (var call in sites)
            {
                bool inLoop = loops.Contains(call.Block);
                var destroy = DestroyOf(st, call.I);
                if (destroy == null)
                {
                    // (a flat class: in a loop or a small function, written out; elsewhere the release it was)
                    if (!inLoop && size > s_inPlaceSmall || s_countRc || FlatOf(st, call.I) is not { } flat || !InPlace(st, flat)) continue;
                    destroy = flat;
                }
                else if (!inLoop || s_countRc) { call.X = ReleaseOf(st, destroy); call.I = 0; any = true; continue; }
                var site = call.Block;
                int at = site.Code.IndexOf(call);
                var cont = Graph.SplitAfter(f.Body, site, at);
                site.Code.RemoveAt(at);
                Graph.UnlinkAt(site, 0);
                site.Code.RemoveAt(site.Code.Count - 1);
                var end = Sequence(st, f.Body, site, call.A[0], destroy, call.Pos, call.Scope, true, false);
                Graph.SetTerminator(end, new Node { Op = Opc.Br, Kind = VK.Void, Id = f.Body.NextId(), Pos = call.Pos, Scope = call.Scope }, cont);
                any = true;
            }
            if (any) { Graph.Simplify(f.Body); changed.Add(f); }
        }
        if (!s_noHintClear)
            foreach (var f in m.Functions)
                if (f.Body != null)
                    foreach (var n in f.Body.Nodes())
                        if (IsHinted(m, n)) n.I = 0;
        return changed;
    }

    static bool IsHinted(LowModule m, Node n) => n.Op == Opc.Call && n.I != 0 && n.X == m.ReleaseFn;

    static LowFunction? DestroyOf(State st, long hint)
    {
        if (!st.DestroyOf.TryGetValue(hint, out var d)) st.DestroyOf[hint] = d = st.M.LeafDestroy!((int)hint - 1);
        return d;
    }

    static LowFunction? FlatOf(State st, long hint)
    {
        if (s_noDestroyInPlace || st.M.FlatDestroy == null) return null;
        if (!st.FlatOf.TryGetValue(hint, out var d)) st.FlatOf[hint] = d = st.M.FlatDestroy((int)hint - 1);
        return d;
    }

    /// <summary>A destruction that can be written out where it is called: straight-line code over its one parameter, a
    /// few nodes (loads, constants, adds and multiplies of addresses, calls).</summary>
    static bool InPlace(State st, LowFunction destroy)
    {
        if (s_noDestroyInPlace) return false;
        if (st.InPlace.TryGetValue(destroy, out bool ok)) return ok;
        var b = destroy.Body;
        ok = b != null && destroy.Sig.Params.Length == 1 && destroy.Sig.Results.Length == 0 && b.Vars.Count <= 1 && b.Regions.Count == 1;
        if (ok) { Graph.Simplify(b!); ok = b!.Blocks.Count == 1 && Inliner.Size(b) <= 40; }
        if (ok)
            foreach (var x in b!.Blocks[0].Code)
            {
                ok = x.Op switch
                {
                    Opc.VarSt => x.I == 0 && x.A[0].Op == Opc.Arg,
                    Opc.VarLd => x.I == 0,
                    Opc.Const or Opc.Call or Opc.Ret => true,
                    Opc.Lo => x.L is LOp.I32Load or LOp.I32Add or LOp.I32Mul or LOp.I32Shl,
                    _ => false,
                };
                if (!ok) break;
            }
        return st.InPlace[destroy] = ok;
    }

    /// <summary>The function that releases an object of the class whose destruction is given: the count's test and the
    /// destruction's call.</summary>
    static LowFunction ReleaseOf(State st, LowFunction destroy)
    {
        if (st.ReleaseOf.TryGetValue(destroy, out var r)) return r;
        r = st.M.AddFunction("rt.release of " + destroy.Name, new LowSig([VK.I32], []));
        // (its own code stores a count, no field: what its call can store is what the destruction it calls can)
        r.FieldStoreSet = 1;
        var body = new Body { Stage = Stage.Low, Function = r };
        r.Body = body;
        body.Root = new Region { Kind = RegionKind.Root };
        body.Regions.Add(body.Root);
        var entry = Graph.NewBlock(body, body.Root);
        body.Args = [new Node { Op = Opc.Arg, Kind = VK.I32, I = 0, Id = body.NextId(), Block = entry }];
        body.Vars.Add(new Var { Kind = VK.I32 });
        var end = Sequence(st, body, entry, body.Args[0], destroy, -1, 0, false, false);
        Graph.SetTerminator(end, new Node { Op = Opc.Ret, Kind = VK.Void, Id = body.NextId() });
        st.LeafOfRelease[r] = destroy;
        return st.ReleaseOf[destroy] = r;
    }

    /// <summary>The release of p written out from the end of block cur (which has no terminator yet): a count above one
    /// taken down by one, a count of one cleared and the object destroyed (in a loop, the destruction itself written
    /// out when it can be, with the releases of a leaf's class it makes written out in their turn, one level), anything
    /// else left. Returns the block where the code goes on (no terminator yet).</summary>
    static Block Sequence(State st, Body body, Block cur, Node p, LowFunction destroy, int pos, int scope, bool inLoop, bool nested)
    {
        Node N(Block b, Opc op, VK kind, params Node[] a)
        {
            var n = new Node { Op = op, Kind = kind, A = a, Block = b, Id = body.NextId(), Pos = pos, Scope = scope };
            b.Code.Add(n);
            return n;
        }
        Node Lo(Block b, LOp op, VK kind, params Node[] a) { var n = N(b, Opc.Lo, kind, a); n.L = op; if (LOps.HasOffset(op)) n.Sub = (byte)LOps.NaturalAlign(op); return n; }
        Node K(Block b, long v) { var n = N(b, Opc.Const, VK.I32); n.I = v; return n; }
        void Br(Block b, Block to) => Graph.SetTerminator(b, new Node { Op = Opc.Br, Kind = VK.Void, Id = body.NextId(), Pos = pos, Scope = scope }, to);
        void BrIf(Block b, Node c, Block yes, Block no) => Graph.SetTerminator(b, new Node { Op = Opc.BrIf, Kind = VK.Void, A = [c], Id = body.NextId(), Pos = pos, Scope = scope }, yes, no);
        Block New() => Graph.NewBlock(body, cur.Region);

        var join = New();
        var obj = New();
        BrIf(cur, p, obj, join);
        var c = Lo(obj, LOp.I32Load, VK.I32, p);
        var dec = New();
        var other = New();
        BrIf(obj, Lo(obj, LOp.I32GtS, VK.I32, c, K(obj, 1)), dec, other);
        Lo(dec, LOp.I32Store, VK.Void, p, Lo(dec, LOp.I32Sub, VK.I32, c, K(dec, 1)));
        Br(dec, join);
        var last = New();
        BrIf(other, Lo(other, LOp.I32Eq, VK.I32, c, K(other, 1)), last, join);
        Lo(last, LOp.I32Store, VK.Void, p, K(last, 0));
        if (inLoop && InPlace(st, destroy))
        {
            // (the destruction itself: its parameter is p. A release in it that names a leaf's class is written out in its
            // turn, one level: a string field that is shared or a literal costs a test, no call. The free of a known
            // small size is Rt.FreeFixed, which the inliner puts here: a few nodes, the block kept aside for the next
            // allocation of its size)
            var m = st.M;
            var map = new Dictionary<Node, Node> { [destroy.Body!.Args[0]] = p };
            var at = last;
            foreach (var x in destroy.Body.Blocks[0].Code)
            {
                if (x.Op is Opc.Ret or Opc.VarSt) continue;
                if (x.Op == Opc.VarLd) { map[x] = p; continue; }
                var a = x.A.Select(o => map[o]).ToArray();
                if (x.Op == Opc.Call && x.X is LowFunction callee)
                {
                    bool hinted = callee == m.ReleaseFn && x.I != 0;
                    st.LeafOfRelease.TryGetValue(callee, out var leafDone);
                    if (s_destroyInPlaceBreak && !nested && (hinted || leafDone != null)) continue;
                    if (hinted && DestroyOf(st, x.I) is { } leaf)
                    {
                        if (!nested) at = Sequence(st, body, at, a[0], leaf, pos, scope, true, true);
                        else { var rc = N(at, Opc.Call, VK.Void, a); rc.X = ReleaseOf(st, leaf); }
                        continue;
                    }
                    // (the same release where this pass has been over the destruction already)
                    if (leafDone != null && !nested) { at = Sequence(st, body, at, a[0], leafDone, pos, scope, true, true); continue; }
                    if (callee == m.FreeFn && m.FreeFixedFn is { Body: not null } fixedFn && a.Length == 2 && a[1] is { Op: Opc.Const, X: null } size
                        && ((size.I + 3) & ~3L) is var fs && fs is >= 8 and <= 128)
                    {
                        var call = N(at, Opc.Call, VK.Void, a[0], K(at, fs));
                        call.X = fixedFn;
                        continue;
                    }
                }
                var copy = N(at, x.Op, x.Kind, a);
                copy.L = x.L; copy.X = x.X; copy.I = x.I; copy.D = x.D; copy.Sub = x.Sub;
                map[x] = copy;
            }
            Br(at, join);
        }
        else
        {
            var dc = N(last, Opc.Call, VK.Void, p);
            dc.X = destroy;
            Br(last, join);
        }
        return join;
    }
}
