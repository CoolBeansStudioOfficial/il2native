#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>Functions that stand for others: a forwarder's calls go to its target (ResolveForwards), a function that
/// only passes its arguments on to another becomes a forwarder (ForwardPureForwarders), and of functions whose bodies
/// are the same code all but one become forwarders to it (MergeIdenticalBodies). A forwarder has no body of its own:
/// a back end gives it one that calls its target, for the uses that are no calls (none, as only functions outside the
/// table and without exports become forwarders here).</summary>
public static class Forwards
{
    /// <summary>IL2NATIVE_NO_MERGE=1: identical bodies stay apart (measurement: each site keeps its own name).</summary>
    public static readonly bool NoMerge = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MERGE") == "1";
    /// <summary>IL2NATIVE_NO_FORWARD_PURE=1: a function that only passes its arguments on stays a function of its own.</summary>
    public static readonly bool NoForwardPure = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FORWARD_PURE") == "1";
    /// <summary>IL2NATIVE_MERGE_BREAK=1 (SPEC 7 twin, f1004, the rule broken): a body's key leaves its constants out, so
    /// bodies that differ only in a constant merge.</summary>
    public static readonly bool MergeBreak = Environment.GetEnvironmentVariable("IL2NATIVE_MERGE_BREAK") == "1";

    /// <summary>Every call of a forwarder names the function at the end of its chain of forwarders.</summary>
    public static void ResolveForwards(LowModule m)
    {
        foreach (var f in m.Functions) if (f.Body != null) ResolveForwards(f.Body);
    }

    public static void ResolveForwards(Body body)
    {
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is LowFunction { ForwardTo: not null } g)
                {
                    for (int guard = 0; g.ForwardTo != null && guard < 64; guard++) g = g.ForwardTo;
                    n.X = g;
                }
    }

    static void Forward(LowFunction f, LowFunction to)
    {
        f.ForwardTo = to;
        // (its body is no longer the function's: the back end makes the forwarder's, a call of the target)
        f.ResetBody();
    }

    /// <summary>A function that only passes its own arguments, in order, to another of the same signature and returns
    /// what that returns, and is no frame of a trace: every call of it is a call of the other.</summary>
    public static int ForwardPureForwarders(LowModule m)
    {
        if (NoForwardPure) return 0;
        int n = 0;
        foreach (var f in m.Functions)
        {
            if (f.IsImport || f.Body == null || f.ForwardTo != null || f.FrameName != null || f.Exports.Count > 0 || f.InTable || f.TableRoot) continue;
            if (PureForwardTarget(f) is { } g) { Forward(f, g); n++; }
        }
        return n;
    }

    /// <summary>The function f's body only calls with its own arguments in order and returns the result of, or null.
    /// The body may store its parameters to their variables and read them back, and branch from block to block on
    /// one path, as lowering writes it.</summary>
    public static LowFunction? PureForwardTarget(LowFunction f)
    {
        var body = f.Body!;
        if (body.Regions.Count != 1) return null;
        int np = f.Sig.Params.Length;
        Node? call = null;
        var seen = new HashSet<Block>();
        for (var b = body.Blocks[0]; ;)
        {
            if (!seen.Add(b) || b.Phis.Count > 0) return null;
            for (int i = 0; i < b.Code.Count; i++)
            {
                var x = b.Code[i];
                switch (x.Op)
                {
                    case Opc.VarSt when x.I < np && x.A[0] is { Op: Opc.Arg } a && a.I == x.I: continue;
                    case Opc.VarLd when x.I < np: continue;
                    case Opc.Call when call == null && x.X is LowFunction: call = x; continue;
                    case Opc.Br: continue;
                    case Opc.Ret:
                    {
                        if (call == null || call.X is not LowFunction g || g == f || g.ForwardTo == f || !g.Sig.Equals(f.Sig)) return null;
                        if (f.Sig.Results.Length != 0 && (x.A.Length != 1 || x.A[0] != call)) return null;
                        for (int k = 0; k < np; k++)
                            if (!(call.A[k] is { Op: Opc.Arg } a && a.I == k || call.A[k] is { Op: Opc.VarLd } l && l.I == k && ParamOnlyFromArg(body, k))) return null;
                        return g;
                    }
                    default: return null;
                }
            }
            if (b.Term is not { Op: Opc.Br }) return null;
            b = b.Succs[0];
        }
    }

    /// <summary>The parameter's variable holds the argument wherever it is read: its only store is the entry's.</summary>
    static bool ParamOnlyFromArg(Body body, int k)
    {
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.VarSt && n.I == k && !(n.A[0] is { Op: Opc.Arg } a && a.I == k)) return false;
        return true;
    }

    /// <summary>Two functions merge when their keys (BodyKey, with the frame's name and positions for a function that is a
    /// frame of a trace) are equal: the first function with a key is the one the others forward to. A function that is a
    /// frame of a trace, and can be on the stack when one is taken, keeps its own name and lines: two methods with the
    /// same code are two frames in .NET. Again while it merges (up to four rounds): the callers of merged functions may
    /// be the same now. Returns the number of functions merged.</summary>
    public static int MergeIdenticalBodies(LowModule m)
    {
        if (NoMerge) return 0;
        int total = 0;
        for (int round = 0; round < 4; round++)
        {
            var may = Graph.MayThrow(m);
            var symbols = new BodyKey.Symbols();
            var seen = new Dictionary<(ulong, ulong), List<(LowFunction fn, List<long>? key)>>();
            int merged = 0;
            // (the keys' hashes first, on every core: a merge in this round forwards a function, and names no callee
            // differently (a callee is named by its creation order), so no later key changes)
            var cands = m.Functions.Where(f => !(f.IsImport || f.Body == null || f.ForwardTo != null || f.Exports.Count > 0 || f.InTable)).ToList();
            var hashes = new (ulong, ulong)[cands.Count];
            BodyKey.Each(cands.Count, i => hashes[i] = BodyKey.Hash(cands[i], cands[i].FrameName != null && may.Contains(cands[i]), symbols));
            for (int fi = 0; fi < cands.Count; fi++)
            {
                var f = cands[fi];
                bool framed = f.FrameName != null && may.Contains(f);
                var h = hashes[fi];
                if (!seen.TryGetValue(h, out var bucket)) { seen[h] = [(f, null)]; continue; }
                var key = BodyKey.Stream(f, framed, symbols);
                LowFunction? other = null;
                for (int i = 0; i < bucket.Count; i++)
                {
                    var (cf, ck) = bucket[i];
                    if (ck == null) bucket[i] = (cf, ck = BodyKey.Stream(cf, cf.FrameName != null && may.Contains(cf), symbols));
                    if (ck.SequenceEqual(key)) { other = cf; break; }
                }
                if (other != null) { Forward(f, other); merged++; }
                else bucket.Add((f, key));
            }
            total += merged;
            if (merged == 0) break;
            ResolveForwards(m);
        }
        return total;
    }
}

/// <summary>A body's code as a sequence of numbers, for telling bodies that are the same code apart from others: its
/// signature, variables, regions, blocks with their edges, and each node's operation, constants, symbol and operands by
/// their places, and the inlined call it came with (two bodies that differ in what was inlined where show different
/// frames in a trace). Positions only for a frame of a trace (framed): with the frame's name. A callee is named by its
/// creation order, another symbol by its identity (a signature by its value).</summary>
public static class BodyKey
{
    /// <summary>The numbers that stand for symbols, one table for every body compared.</summary>
    /// <summary>(Safe on several threads, for the keys made in parallel (Each): a symbol's number is only ever compared for
    /// equality, so which thread numbers it first changes nothing.)</summary>
    public sealed class Symbols
    {
        readonly System.Collections.Concurrent.ConcurrentDictionary<object, long> _ids = new();
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _names = new(StringComparer.Ordinal);
        int _nextId, _nextName;
        public long Of(object x)
        {
            switch (x)
            {
                case LowFunction g when g.Order != 0: return 1L << 40 | (uint)g.Order;
                case LowFunction g: return Name(g.Name);
                case TypeIdRef t: return 2L << 40 | (uint)t.Id;
            }
            if (_ids.TryGetValue(x, out long id)) return id;
            return _ids.GetOrAdd(x, _ => 3L << 40 | (uint)System.Threading.Interlocked.Increment(ref _nextId));
        }
        public long Name(string s)
        {
            if (_names.TryGetValue(s, out long id)) return id;
            return _names.GetOrAdd(s, _ => 4L << 40 | (uint)System.Threading.Interlocked.Increment(ref _nextName));
        }
    }

    [ThreadStatic] static Dictionary<Node, int>? t_places;

    /// <summary>A key's table of node places, one per thread and cleared for each key (as Roslyn pools its builders): a new
    /// table per body per round was most of the merge's and the sharing's garbage (f449: 2.7 GB). A table grown far past
    /// what this body needs is made again, so that clearing it stays cheap.</summary>
    public static Dictionary<Node, int> RentPlaces(int n)
    {
        var d = t_places;
        if (d == null || NoPool || d.EnsureCapacity(0) > Math.Max(256, n * 8)) return t_places = new Dictionary<Node, int>(n);
        d.Clear();
        return d;
    }

    /// <summary>IL2NATIVE_NO_KEY_POOL=1: a new table per key.</summary>
    public static readonly bool NoPool = Environment.GetEnvironmentVariable("IL2NATIVE_NO_KEY_POOL") == "1";

    /// <summary>IL2NATIVE_NO_PARALLEL_KEYS=1: the bodies' keys made on one thread (for measuring; the module is the same).</summary>
    public static readonly bool NoParallel = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PARALLEL_KEYS") == "1";

    /// <summary>body(i) for i below n, on every core when n is large (as LLVM's and lld's passes hash functions: ICF's
    /// parallelForEach). Each i writes only its own result; the callers then read the results in order.</summary>
    public static void Each(int n, Action<int> body)
    {
        if (NoParallel || n < 256 || Environment.ProcessorCount < 2) { for (int i = 0; i < n; i++) body(i); return; }
        System.Threading.Tasks.Parallel.For(0, n, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Min(Environment.ProcessorCount, 16) }, body);
    }

    public static List<long> Stream(LowFunction f, bool framed, Symbols symbols)
    {
        var l = new List<long>();
        Walk(f, framed, symbols, l.Add);
        return l;
    }

    public static (ulong, ulong) Hash(LowFunction f, bool framed, Symbols symbols)
    {
        ulong a = 14695981039346656037UL, b = 0x9E3779B97F4A7C15UL;
        Walk(f, framed, symbols, v =>
        {
            a = (a ^ (ulong)v) * 1099511628211UL;
            b = (b + (ulong)v) * 0xC2B2AE3D27D4EB4FUL; b ^= b >> 29;
        });
        return (a, b);
    }

    public static void Walk(LowFunction f, bool framed, Symbols symbols, Action<long> o)
    {
        var body = f.Body!;
        o(-1); foreach (var p in f.Sig.Params) o((long)p);
        o(-2); foreach (var r in f.Sig.Results) o((long)r);
        o(-3); foreach (var v in body.Vars) o((long)v.Kind);
        if (framed) { o(-4); o(symbols.Name(f.FrameName!)); }
        var ri = new Dictionary<Region, int>();
        foreach (var r in body.Regions) ri[r] = ri.Count;
        var bi = new Dictionary<Block, int>();
        foreach (var b in body.Blocks) bi[b] = bi.Count;
        o(-5);
        foreach (var r in body.Regions)
        {
            o((long)r.Kind); o(r.Parent == null ? -1 : ri[r.Parent]); o(r.Try == null ? -1 : ri[r.Try]);
            o(r.Tag == null ? -1 : symbols.Of(r.Tag)); o(r.CatchRef ? 1 : 0);
            o(r.Kind == RegionKind.Root ? -1 : bi.GetValueOrDefault(r.Entry, -2));
        }
        var ni = RentPlaces(body.Args.Length + body.Blocks.Sum(b => b.Phis.Count + b.Code.Count));
        foreach (var a in body.Args) ni[a] = ni.Count;
        foreach (var b in body.Blocks) { foreach (var n in b.Phis) ni[n] = ni.Count; foreach (var n in b.Code) ni[n] = ni.Count; }
        foreach (var b in body.Blocks)
        {
            o(-6); o(ri[b.Region]);
            foreach (var p in b.Preds) o(bi[p]);
            o(-7);
            foreach (var s in b.Succs) o(bi[s]);
            foreach (var n in b.Phis) Node(n);
            foreach (var n in b.Code) Node(n);
        }

        void Node(Node n)
        {
            o(-8); o((long)n.Op | (long)n.L << 8 | (long)n.Kind << 24 | (long)n.Sub << 32);
            if (!(Forwards.MergeBreak && n.Op == Opc.Const)) { o(n.I); o(BitConverter.DoubleToInt64Bits(n.D)); }
            o(n.X == null ? 0 : symbols.Of(n.X));
            if (n.Scope != 0) { o(-9); o(n.Scope); }
            if (framed && n.Pos >= 0) { o(-10); o(n.Pos); }
            foreach (var a in n.A) o(ni.TryGetValue(a, out int k) ? k : -11);
        }
    }
}
