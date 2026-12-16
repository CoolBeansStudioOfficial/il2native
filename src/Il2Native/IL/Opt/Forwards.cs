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
    /// <summary>Every call of a forwarder names the function at the end of its chain of forwarders.</summary>
    public static void ResolveForwards(LowModule m) => ResolveForwards(m, null);

    /// <summary>As above; the functions whose bodies changed go into <paramref name="changed"/> (their scans let go, Graph.Touch).</summary>
    static void ResolveForwards(LowModule m, List<LowFunction>? changed)
    {
        // (each body on its own, on every core: a body's calls are its own, the forwarders' chains are only read; then the
        // changed ones in the functions' order)
        var fns = m.Functions;
        var did = new bool[fns.Count];
        // (a body is walked only when its scan names a forwarder: the scan's calls are the calls this rewrites, Graph.Scan. The scan
        // kept when the body is unchanged since it was made, else made: the next whole-module fact reads it then)
        BodyKey.Each(fns.Count, i =>
        {
            var f = fns[i];
            if (f.Body is not { } b) return;
            bool any = false;
            foreach (var g in Graph.ScanOf(f).Calls) if (g.ForwardTo != null) { any = true; break; }
            if (any) did[i] = ResolveForwards(b);
        });
        for (int i = 0; i < did.Length; i++)
            if (did[i]) { Graph.Touch(fns[i]); changed?.Add(fns[i]); }
    }

    /// <summary>Returns whether a call changed.</summary>
    public static bool ResolveForwards(FBody body)
    {
        bool any = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && n.X is LowFunction { ForwardTo: not null } g)
                {
                    for (int guard = 0; g.ForwardTo != null && guard < 64; guard++) g = g.ForwardTo;
                    n.X = g;
                    any = true;
                }
        return any;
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
        int n = 0;
        foreach (var f in m.Functions)
        {
            if (f.IsImport || f.Body == null || f.ForwardTo != null || f.Dead || f.FrameName != null || f.Exports.Count > 0 || f.InTable || f.TableRoot) continue;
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
        FNode? call = null;
        var seen = new HashSet<FBlock>();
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
                        if (call is not { } c || c.X is not LowFunction g || g == f || g.ForwardTo == f || !g.Sig.Equals(f.Sig)) return null;
                        if (f.Sig.Results.Length != 0 && (x.A.Count != 1 || x.A[0] != c)) return null;
                        for (int k = 0; k < np; k++)
                            if (!(c.A[k] is { Op: Opc.Arg } a && a.I == k || c.A[k] is { Op: Opc.VarLd } l && l.I == k && ParamOnlyFromArg(body, k))) return null;
                        return g;
                    }
                    default: return null;
                }
            }
            if (b.TermOrNull is not { Op: Opc.Br }) return null;
            b = b.Succs[0];
        }
    }

    /// <summary>The parameter's variable holds the argument wherever it is read: its only store is the entry's.</summary>
    static bool ParamOnlyFromArg(FBody body, int k)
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
        int total = 0;
        // (one table of symbols for every round, so that a key made in an earlier round is the key of an unchanged body; a
        // body's hash made once, then again only when a round's forwarding changed its calls or its frame flag changed:
        // a merge forwards a function and names no callee differently but through the calls it resolves)
        // (the table is the module's, for every call of this: a key kept on a body's scan (MergeKey) was made with it)
        var symbols = Symbols(m);
        for (int round = 0; round < 4; round++)
        {
            var may = Graph.MayThrow(m);
            int merged = 0;
            var cands = new List<LowFunction>(m.Functions.Count);
            foreach (var f in m.Functions) if (!(f.IsImport || f.Body == null || f.ForwardTo != null || f.Dead || f.Exports.Count > 0 || f.InTable)) cands.Add(f);
            var framed = new bool[cands.Count];
            var hashes = new (ulong, ulong)[cands.Count];
            var todo = new List<int>();
            // (a body's key made once, then again only when the body changed (its scan let go: a round's forwarding changed its
            // calls, or a pass since the last call of this changed it) or its frame flag or name did; the scans are current here,
            // MayThrow made them)
            var memo = new MergeMemo?[cands.Count];
            for (int i = 0; i < cands.Count; i++)
            {
                var f = cands[i];
                framed[i] = f.FrameName != null && may.Contains(f);
                if (Graph.Current(f)?.MergeKey is MergeMemo c && c.Table == symbols && c.Framed == framed[i] && (object?)c.FrameName == f.FrameName)
                { memo[i] = c; hashes[i] = c.Hash; }
                else todo.Add(i);
            }
            // (the keys' hashes on every core)
            BodyKey.Each(todo.Count, k => { int i = todo[k]; hashes[i] = BodyKey.Hash(cands[i], framed[i], symbols); });
            foreach (int i in todo)
            {
                memo[i] = new MergeMemo(symbols, framed[i], cands[i].FrameName, hashes[i]);
                if (Graph.Current(cands[i]) is { } s) s.MergeKey = memo[i];
            }
            // (the keys themselves of the functions whose hash another shares, on every core: the comparisons below read them;
            // a function alone with its hash needs none)
            var shared = new Dictionary<(ulong, ulong), int>(cands.Count);
            foreach (var h in hashes) shared[h] = shared.GetValueOrDefault(h) + 1;
            var keyed = new List<int>();
            for (int i = 0; i < cands.Count; i++) if (shared[hashes[i]] > 1) keyed.Add(i);
            var keys = new long[]?[cands.Count];
            BodyKey.Each(keyed.Count, k => { int i = keyed[k]; keys[i] = memo[i]!.Stream ??= BodyKey.Stream(cands[i], framed[i], symbols); });
            var firstOf = new Dictionary<(ulong, ulong), List<(LowFunction fn, long[] key)>>();
            for (int fi = 0; fi < cands.Count; fi++)
            {
                var f = cands[fi];
                var key = keys[fi];
                if (key == null) continue;
                if (!firstOf.TryGetValue(hashes[fi], out var bucket)) { firstOf[hashes[fi]] = [(f, key)]; continue; }
                LowFunction? other = null;
                foreach (var (cf, ck) in bucket) if (ck.AsSpan().SequenceEqual(key)) { other = cf; break; }
                if (other != null) { Forward(f, other); merged++; }
                else bucket.Add((f, key));
            }
            total += merged;
            if (merged == 0) break;
            ResolveForwards(m, null);
        }
        return total;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<LowModule, BodyKey.Symbols> s_symbols = new();

    /// <summary>The module's one table of symbols for body keys (the merge's and the sharing's: a key kept on a body's census or scan was
    /// made with it, and is compared only with keys of the same table).</summary>
    public static BodyKey.Symbols Symbols(LowModule m) => s_symbols.GetValue(m, _ => new BodyKey.Symbols());

    /// <summary>(Graph.CheckKept) Whether the merge key kept on the scan is the body's now.</summary>
    internal static string? CheckMergeKey(LowFunction f, LowCallScan s)
    {
        if (s.MergeKey is not MergeMemo c) return null;
        if (BodyKey.Hash(f, c.Framed, c.Table) != c.Hash || c.Stream != null && !BodyKey.StreamIs(f, c.Framed, c.Table, c.Stream))
            return $"{f.Name}: its kept merge key is not its body's";
        return null;
    }

    /// <summary>A body's merge key as made for a table of symbols, a frame flag and a frame name: its hash, and its numbers once a
    /// round compared them.</summary>
    sealed class MergeMemo(BodyKey.Symbols table, bool framed, string? frameName, (ulong, ulong) hash)
    {
        public readonly BodyKey.Symbols Table = table;
        public readonly bool Framed = framed;
        public readonly string? FrameName = frameName;
        public readonly (ulong, ulong) Hash = hash;
        public long[]? Stream;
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

    [ThreadStatic] static Dictionary<FNode, int>? t_places;
    [ThreadStatic] static NodePlaces? t_nodePlaces;
    [ThreadStatic] static RowPlaces? t_blockPlaces, t_regionPlaces;

    /// <summary>A key's numbering of blocks or regions by their rows (a block's place: how many distinct ones were numbered before it, one
    /// numbered again taking the count as it is then, as a table's `t[x] = t.Count` gives), in the thread's arrays: an array's slot is
    /// the row's when its stamp is this key's, so nothing is cleared between keys (a dictionary per thread before, ME-S2c).</summary>
    public sealed class RowPlaces
    {
        int[] _place = new int[64], _stamp = new int[64];
        int _gen;
        public int Count;

        internal void Reset(int rows)
        {
            if (_place.Length < rows) { _place = new int[Math.Max(rows, _place.Length * 2)]; _stamp = new int[_place.Length]; _gen = 0; }
            if (++_gen == int.MaxValue) { Array.Clear(_stamp); _gen = 1; }
            Count = 0;
        }

        /// <summary>The row numbered next.</summary>
        public void Number(int ix)
        {
            if (_stamp[ix] == _gen) { _place[ix] = Count; return; }
            _stamp[ix] = _gen; _place[ix] = Count++;
        }

        public int Get(int ix, int none) => (uint)ix < (uint)_stamp.Length && _stamp[ix] == _gen ? _place[ix] : none;
        public int this[int ix] => Get(ix, -2);
    }

    /// <summary>The thread's node places for a key (a node's place: how many distinct nodes were placed before it), by the nodes'
    /// ids in arrays, the table RentPlaces gives when two placed nodes share an id or one is past the body's ids: the same places
    /// either way. Cleared at each rent: nothing of one key is seen by the next.</summary>
    public sealed class NodePlaces
    {
        FNode?[] _who = new FNode?[256];
        int[] _place = new int[256];
        int[] _used = new int[256];
        int _n, _limit;
        Dictionary<FNode, int>? _dict;
        public int Count => _dict?.Count ?? _n;

        internal void Reset(int ids)
        {
            for (int i = 0; i < _n; i++) _who[_used[i]] = null;
            _n = 0; _dict = null;
            _limit = ids;
            if (_who.Length < ids) { _who = new FNode?[ids]; _place = new int[ids]; }
            if (_used.Length < ids) _used = new int[ids];
        }

        /// <summary>table[n] = Count.</summary>
        public void Place(FNode n)
        {
            if (_dict != null) { _dict[n] = _dict.Count; return; }
            int id = n.Id;
            if ((uint)id < (uint)_limit)
            {
                var w = _who[id];
                if (w == null)
                {
                    _who[id] = n; _place[id] = _n;
                    if (_n == _used.Length) Array.Resize(ref _used, _n * 2);
                    _used[_n++] = id;
                    return;
                }
                if (w == n) { _place[id] = _n; return; }
            }
            // (two nodes share an id, or the id is past the body's: the table, made from what is placed so far)
            var d = RentPlaces(_n + 16);
            // (in placing order: the table's own order is never read, only its places)
            for (int i = 0; i < _n; i++) d[_who[_used[i]]!.Value] = _place[_used[i]];
            _dict = d;
            d[n] = d.Count;
        }

        public int Get(FNode n, int none)
        {
            if (_dict != null) return _dict.TryGetValue(n, out int k) ? k : none;
            int id = n.Id;
            return (uint)id < (uint)_limit && _who[id] == n ? _place[id] : none;
        }
    }

    public static NodePlaces RentNodePlaces(int ids)
    {
        var p = t_nodePlaces ??= new NodePlaces();
        p.Reset(ids);
        return p;
    }

    /// <summary>The thread's block and region numberings, for a body of this many block (region) rows.</summary>
    public static RowPlaces RentBlockPlaces(FBody body) { var p = t_blockPlaces ??= new RowPlaces(); p.Reset(body.BlockCount); return p; }
    public static RowPlaces RentRegionPlaces(FBody body) { var p = t_regionPlaces ??= new RowPlaces(); p.Reset(body.RegionCount); return p; }

    /// <summary>A key's table of node places, one per thread and cleared for each key (as Roslyn pools its builders): a new
    /// table per body per round was most of the merge's and the sharing's garbage (f449: 2.7 GB). A table grown far past
    /// what this body needs is made again, so that clearing it stays cheap.</summary>
    public static Dictionary<FNode, int> RentPlaces(int n)
    {
        var d = t_places;
        if (d == null || d.EnsureCapacity(0) > Math.Max(256, n * 8)) return t_places = new Dictionary<FNode, int>(n);
        d.Clear();
        return d;
    }

    /// <summary>body(i) for i below n, on every core when n is large (as LLVM's and lld's passes hash functions: ICF's
    /// parallelForEach). Each i writes only its own result; the callers then read the results in order.</summary>
    public static void Each(int n, Action<int> body)
    {
        if (n < 256) { for (int i = 0; i < n; i++) body(i); return; }
        Il2Native.IL.Ir.Work.Each(n, body);
    }

    /// <summary>Where a key's numbers go: a value type, so the numbers of a key (a hundred thousand a body and more) are no delegate's
    /// calls (ShareConstants' key alike).</summary>
    public interface ISink { void Add(long v); }

    /// <summary>A key's hash, two words.</summary>
    public struct HashSink : ISink
    {
        public ulong A, B;
        public HashSink() { A = 14695981039346656037UL; B = 0x9E3779B97F4A7C15UL; }
        public void Add(long v)
        {
            A = (A ^ (ulong)v) * 1099511628211UL;
            B = (B + (ulong)v) * 0xC2B2AE3D27D4EB4FUL; B ^= B >> 29;
        }
    }

    /// <summary>A key's numbers in a list.</summary>
    public struct ListSink(List<long> l) : ISink
    {
        public readonly List<long> L = l;
        public readonly void Add(long v) => L.Add(v);
    }

    /// <summary>A key's numbers compared with another key's as they come: no list of them is made. Same: every number equal and as many.</summary>
    public struct CompareSink(long[] against) : ISink
    {
        readonly long[] _with = against;
        int _at;
        bool _differ;
        public void Add(long v) { if (_differ) return; if (_at >= _with.Length || _with[_at] != v) _differ = true; else _at++; }
        public readonly bool Same => !_differ && _at == _with.Length;
    }

    /// <summary>The thread's list a key's numbers are gathered in before they are copied out at their count (ToArray): a key costs its
    /// length once, not the list's doublings.</summary>
    [ThreadStatic] static List<long>? t_keyList;
    public static ListSink RentKeyList() { var l = t_keyList ??= new List<long>(1024); l.Clear(); return new ListSink(l); }
    /// <summary>The numbers gathered, as an array; the thread's list let go when it grew far past this key (a later key is then not paid
    /// for by clearing it).</summary>
    public static long[] KeyArray(ListSink o) { var r = o.L.ToArray(); if (o.L.Capacity > 1 << 20) t_keyList = null; return r; }

    public static long[] Stream(LowFunction f, bool framed, Symbols symbols)
    {
        var o = RentKeyList();
        Walk(f, framed, symbols, ref o);
        return KeyArray(o);
    }

    /// <summary>Whether a body's key is these numbers.</summary>
    public static bool StreamIs(LowFunction f, bool framed, Symbols symbols, long[] key)
    {
        var o = new CompareSink(key);
        Walk(f, framed, symbols, ref o);
        return o.Same;
    }

    public static (ulong, ulong) Hash(LowFunction f, bool framed, Symbols symbols)
    {
        var o = new HashSink();
        Walk(f, framed, symbols, ref o);
        return (o.A, o.B);
    }

    public static void Walk<T>(LowFunction f, bool framed, Symbols symbols, ref T o) where T : struct, ISink
    {
        var body = f.Body!;
        o.Add(-1); foreach (var p in f.Sig.Params) o.Add((long)p);
        o.Add(-2); foreach (var r in f.Sig.Results) o.Add((long)r);
        o.Add(-3); foreach (var v in body.Vars) o.Add((long)v.Kind);
        if (framed) { o.Add(-4); o.Add(symbols.Name(f.FrameName!)); }
        var ri = RentRegionPlaces(body);
        foreach (var r in body.Regions) ri.Number(r.Ix);
        // (the blocks numbered and the nodes placed in one walk: the arguments first, then each block's phis and code)
        var bi = RentBlockPlaces(body);
        var ni = RentNodePlaces(body.ValueCount);
        foreach (var a in body.Args) ni.Place(a);
        foreach (var b in body.Blocks) { bi.Number(b.Ix); foreach (var n in b.Phis) ni.Place(n); foreach (var n in b.Code) ni.Place(n); }
        o.Add(-5);
        foreach (var r in body.Regions)
        {
            o.Add((long)r.Kind); o.Add(r.Parent.IsNull ? -1 : ri[r.Parent.Ix]); o.Add(r.Try.IsNull ? -1 : ri[r.Try.Ix]);
            o.Add(r.Tag == null ? -1 : symbols.Of(r.Tag)); o.Add(r.CatchRef ? 1 : 0);
            o.Add(r.Kind == RegionKind.Root ? -1 : bi.Get(r.Entry.Ix, -2));
        }
        foreach (var b in body.Blocks)
        {
            o.Add(-6); o.Add(ri[b.Region.Ix]);
            foreach (var p in b.Preds) o.Add(bi[p.Ix]);
            o.Add(-7);
            foreach (var s in b.Succs) o.Add(bi[s.Ix]);
            foreach (var n in b.Phis) Node(ref o, n, ni, symbols, framed);
            foreach (var n in b.Code) Node(ref o, n, ni, symbols, framed);
        }

        static void Node(ref T o, FNode n, NodePlaces ni, Symbols symbols, bool framed)
        {
            o.Add(-8); o.Add((long)n.Op | (long)n.L << 8 | (long)n.Kind << 24 | (long)n.Sub << 32);
            o.Add(n.I); o.Add(BitConverter.DoubleToInt64Bits(n.D));
            o.Add(n.X == null ? 0 : symbols.Of(n.X));
            if (n.Scope != 0) { o.Add(-9); o.Add(n.Scope); }
            if (framed && n.Pos >= 0) { o.Add(-10); o.Add(n.Pos); }
            foreach (var a in n.A) o.Add(ni.Get(a, -11));
        }
    }
}
