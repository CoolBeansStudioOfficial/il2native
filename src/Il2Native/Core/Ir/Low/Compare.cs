#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>Whether two bodies of the low stage are the same code: the same blocks in the same order, the same
/// operations with the same constants, symbols (by reference), variables, positions and inlined calls, and the same
/// operands and successors by their places. Functions whose bodies are the same may stand for one another; code built
/// twice that comes out the same is built once.</summary>
public static class LowCompare
{
    /// <summary>A code to bucket bodies by before comparing them.</summary>
    public static long Hash(Body b)
    {
        long h = b.Blocks.Count * 31 + b.Vars.Count;
        foreach (var blk in b.Blocks)
        {
            h = h * 31 + blk.Phis.Count;
            foreach (var n in blk.Code) h = h * 31 + (int)n.Op * 7 + (int)n.L * 13 + n.I;
        }
        return h;
    }

    public static bool Same(Body a, Body b)
    {
        if (a.Blocks.Count != b.Blocks.Count || a.Vars.Count != b.Vars.Count || a.Args.Length != b.Args.Length || a.Regions.Count != b.Regions.Count) return false;
        for (int i = 0; i < a.Vars.Count; i++) if (a.Vars[i].Kind != b.Vars[i].Kind) return false;
        // (by arrays indexed by the blocks' and nodes' ids when those are dense and each body's own; the answer is then
        // the dictionaries' below, which give it otherwise)
        var pa = Places.Of(a, 0); var pb = Places.Of(b, 1);
        if (pa != null && pb != null)
        {
            try { if (SameByIds(a, b, pa, pb) is { } same) return same; }
            finally { pa.Clear(a); pb.Clear(b); }
        }
        else { pa?.Clear(a); pb?.Clear(b); }
        return SameByDictionaries(a, b);
    }

    /// <summary>A body's blocks numbered by their index and its nodes by their places (arguments, then each block's phis
    /// and code in order), in arrays indexed by their ids: the thread's own, two per thread (one per body compared),
    /// cleared after each use.</summary>
    sealed class Places
    {
        int[] _place = new int[64], _blockAt = new int[16];
        Node?[] _node = new Node?[64];
        Block?[] _block = new Block?[16];
        [ThreadStatic] static Places?[]? t_places;

        /// <summary>Null when the ids are out of range or not each one's own (the dictionaries then).</summary>
        public static Places? Of(Body body, int which)
        {
            var p = (t_places ??= new Places?[2])[which] ??= new Places();
            int n = body.ValueCount, nb = body.Blocks.Count * 2 + 16;
            if (n < 0 || n > (1 << 26)) return null;
            if (p._node.Length < n) { int len = Math.Max(n, p._node.Length * 2); p._place = new int[len]; p._node = new Node?[len]; }
            if (p._block.Length < nb) { int len = Math.Max(nb, p._block.Length * 2); p._blockAt = new int[len]; p._block = new Block?[len]; }
            int k = 0;
            for (int i = 0; i < body.Blocks.Count; i++)
            {
                var blk = body.Blocks[i];
                if ((uint)blk.Id >= (uint)p._block.Length || p._block[blk.Id] != null) { p.Clear(body); return null; }
                p._block[blk.Id] = blk; p._blockAt[blk.Id] = i;
            }
            foreach (var x in body.Args) if (!p.Put(x, k++)) { p.Clear(body); return null; }
            foreach (var blk in body.Blocks)
            {
                foreach (var x in blk.Phis) if (!p.Put(x, k++)) { p.Clear(body); return null; }
                foreach (var x in blk.Code) if (!p.Put(x, k++)) { p.Clear(body); return null; }
            }
            return p;
        }

        bool Put(Node x, int k)
        {
            if ((uint)x.Id >= (uint)_node.Length || _node[x.Id] != null) return false;
            _node[x.Id] = x; _place[x.Id] = k;
            return true;
        }

        /// <summary>The node's place, or -1: not a node of the body.</summary>
        public int Of(Node x) => (uint)x.Id < (uint)_node.Length && _node[x.Id] == x ? _place[x.Id] : -1;

        /// <summary>The block's index, or -1: not a block of the body.</summary>
        public int Of(Block x) => (uint)x.Id < (uint)_block.Length && _block[x.Id] == x ? _blockAt[x.Id] : -1;

        public void Clear(Body body)
        {
            foreach (var blk in body.Blocks) if ((uint)blk.Id < (uint)_block.Length && _block[blk.Id] == blk) _block[blk.Id] = null;
            foreach (var x in body.Args) Unput(x);
            foreach (var blk in body.Blocks) { foreach (var x in blk.Phis) Unput(x); foreach (var x in blk.Code) Unput(x); }
        }

        void Unput(Node x) { if ((uint)x.Id < (uint)_node.Length && _node[x.Id] == x) _node[x.Id] = null; }
    }

    /// <summary>Same by the arrays: null when an answer needs what they do not hold (a block or node of neither body, many
    /// regions).</summary>
    static bool? SameByIds(Body a, Body b, Places pa, Places pb)
    {
        // (the dictionaries' index of a region listed twice is its last)
        int RegionA(Region r) => a.Regions.LastIndexOf(r);
        int RegionB(Region r) => b.Regions.LastIndexOf(r);
        if (a.Regions.Count > 8) return null;
        for (int i = 0; i < a.Regions.Count; i++)
        {
            var x = a.Regions[i]; var y = b.Regions[i];
            if (x.Kind != y.Kind || x.Tag != y.Tag || x.CatchRef != y.CatchRef) return false;
            if ((x.Parent == null) != (y.Parent == null)) return false;
            if (x.Parent != null) { int ra = RegionA(x.Parent), rb = RegionB(y.Parent!); if (ra < 0 || rb < 0) return null; if (ra != rb) return false; }
            if ((x.Try == null) != (y.Try == null)) return false;
            if (x.Try != null) { int ra = RegionA(x.Try), rb = RegionB(y.Try!); if (ra < 0 || rb < 0) return null; if (ra != rb) return false; }
        }
        for (int i = 0; i < a.Blocks.Count; i++)
        {
            var x = a.Blocks[i]; var y = b.Blocks[i];
            if (x.Phis.Count != y.Phis.Count || x.Code.Count != y.Code.Count || x.Succs.Count != y.Succs.Count || x.Preds.Count != y.Preds.Count) return false;
            int ra = RegionA(x.Region), rb = RegionB(y.Region);
            if (ra < 0 || rb < 0) return null;
            if (ra != rb) return false;
        }
        for (int i = 0; i < a.Blocks.Count; i++)
        {
            var x = a.Blocks[i]; var y = b.Blocks[i];
            for (int s = 0; s < x.Succs.Count; s++) { int sa = pa.Of(x.Succs[s]), sb = pb.Of(y.Succs[s]); if (sa < 0 || sb < 0) return null; if (sa != sb) return false; }
            for (int s = 0; s < x.Preds.Count; s++) { int sa = pa.Of(x.Preds[s]), sb = pb.Of(y.Preds[s]); if (sa < 0 || sb < 0) return null; if (sa != sb) return false; }
            for (int p = 0; p < x.Phis.Count; p++) if (SameNode(x.Phis[p], y.Phis[p], pa, pb) is var r && r != true) return r;
            for (int p = 0; p < x.Code.Count; p++) if (SameNode(x.Code[p], y.Code[p], pa, pb) is var r && r != true) return r;
        }
        return true;
    }

    static bool? SameNode(Node x, Node y, Places pa, Places pb)
    {
        if (x.Op != y.Op || x.L != y.L || x.Kind != y.Kind || x.I != y.I || BitConverter.DoubleToInt64Bits(x.D) != BitConverter.DoubleToInt64Bits(y.D)
            || x.Sub != y.Sub || x.Pos != y.Pos || x.Scope != y.Scope || x.A.Length != y.A.Length) return false;
        if (!SameSymbol(x.X, y.X)) return false;
        for (int i = 0; i < x.A.Length; i++)
        {
            int ka = pa.Of(x.A[i]), kb = pb.Of(y.A[i]);
            if (ka < 0 || kb < 0) return null;
            if (ka != kb) return false;
        }
        return true;
    }

    static bool SameByDictionaries(Body a, Body b)
    {
        var bi = new Dictionary<Block, int>();
        for (int i = 0; i < a.Blocks.Count; i++) bi[a.Blocks[i]] = i;
        var bj = new Dictionary<Block, int>();
        for (int i = 0; i < b.Blocks.Count; i++) bj[b.Blocks[i]] = i;
        var ri = new Dictionary<Region, int>();
        for (int i = 0; i < a.Regions.Count; i++) ri[a.Regions[i]] = i;
        var rj = new Dictionary<Region, int>();
        for (int i = 0; i < b.Regions.Count; i++) rj[b.Regions[i]] = i;
        for (int i = 0; i < a.Regions.Count; i++)
        {
            var x = a.Regions[i]; var y = b.Regions[i];
            if (x.Kind != y.Kind || x.Tag != y.Tag || x.CatchRef != y.CatchRef) return false;
            if ((x.Parent == null) != (y.Parent == null) || x.Parent != null && ri[x.Parent] != rj[y.Parent!]) return false;
            if ((x.Try == null) != (y.Try == null) || x.Try != null && ri[x.Try] != rj[y.Try!]) return false;
        }
        // nodes numbered by their place: arguments, then each block's phis and code in order
        var ni = new Dictionary<Node, int>();
        var nj = new Dictionary<Node, int>();
        for (int i = 0; i < a.Args.Length; i++) { ni[a.Args[i]] = i; nj[b.Args[i]] = i; }
        int k = a.Args.Length;
        for (int i = 0; i < a.Blocks.Count; i++)
        {
            var x = a.Blocks[i]; var y = b.Blocks[i];
            if (x.Phis.Count != y.Phis.Count || x.Code.Count != y.Code.Count || x.Succs.Count != y.Succs.Count || x.Preds.Count != y.Preds.Count) return false;
            if (ri[x.Region] != rj[y.Region]) return false;
            for (int p = 0; p < x.Phis.Count; p++, k++) { ni[x.Phis[p]] = k; nj[y.Phis[p]] = k; }
            for (int p = 0; p < x.Code.Count; p++, k++) { ni[x.Code[p]] = k; nj[y.Code[p]] = k; }
        }
        for (int i = 0; i < a.Blocks.Count; i++)
        {
            var x = a.Blocks[i]; var y = b.Blocks[i];
            for (int s = 0; s < x.Succs.Count; s++) if (bi[x.Succs[s]] != bj[y.Succs[s]]) return false;
            for (int s = 0; s < x.Preds.Count; s++) if (bi[x.Preds[s]] != bj[y.Preds[s]]) return false;
            for (int p = 0; p < x.Phis.Count; p++) if (!SameNode(x.Phis[p], y.Phis[p], ni, nj)) return false;
            for (int p = 0; p < x.Code.Count; p++) if (!SameNode(x.Code[p], y.Code[p], ni, nj)) return false;
        }
        return true;
    }

    static bool SameNode(Node x, Node y, Dictionary<Node, int> ni, Dictionary<Node, int> nj)
    {
        if (x.Op != y.Op || x.L != y.L || x.Kind != y.Kind || x.I != y.I || BitConverter.DoubleToInt64Bits(x.D) != BitConverter.DoubleToInt64Bits(y.D)
            || x.Sub != y.Sub || x.Pos != y.Pos || x.Scope != y.Scope || x.A.Length != y.A.Length) return false;
        if (!SameSymbol(x.X, y.X)) return false;
        for (int i = 0; i < x.A.Length; i++) if (ni[x.A[i]] != nj[y.A[i]]) return false;
        return true;
    }

    public static bool SameSymbol(object? x, object? y)
    {
        if (ReferenceEquals(x, y)) return true;
        if (x is int[] xa && y is int[] ya) return xa.AsSpan().SequenceEqual(ya);
        return x != null && x.Equals(y);
    }
}

/// <summary>Code a builder built and took back (LowBuilder.Trial): its operations by their places, to compare with
/// other such code.</summary>
public sealed class LowTrial : IEquatable<LowTrial>
{
    internal readonly List<(Opc Op, LOp L, VK Kind, long I, long D, byte Sub, int Pos, int Scope, object? X, object[] A)> Nodes = [];
    internal readonly List<VK> Vars = [];
    long _hash;
    /// <summary>The hash of everything Equals compares, each part as Equals compares it (a symbol as SameSymbol: an int array by its
    /// content, else its own hash; an operand's place by value, an outside node or block by identity), so equal trials hash alike. It
    /// hashed the operations, kinds and ints only, and the destroy switch's cases, which differ mostly in the functions they call and the
    /// offsets they read, met in a handful of buckets: each new case was compared with most of those before it.</summary>
    internal void Seal()
    {
        var h = new HashCode();
        h.Add(Nodes.Count);
        foreach (var k in Vars) h.Add((int)k);
        foreach (var n in Nodes)
        {
            h.Add((int)n.Op); h.Add((int)n.L); h.Add((int)n.Kind); h.Add(n.I); h.Add(n.D); h.Add(n.Sub); h.Add(n.Pos); h.Add(n.Scope);
            h.Add(SymbolHash(n.X));
            h.Add(n.A.Length);
            foreach (var a in n.A) h.Add(a is int ai ? ai : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(a));
        }
        _hash = h.ToHashCode();
    }

    static int SymbolHash(object? x)
    {
        if (x == null) return 0;
        if (x is int[] xa) { var h = new HashCode(); foreach (int v in xa) h.Add(v); return h.ToHashCode(); }
        return x.GetHashCode();
    }
    public bool Equals(LowTrial? o)
    {
        if (o == null || o._hash != _hash || o.Nodes.Count != Nodes.Count || !o.Vars.SequenceEqual(Vars)) return false;
        for (int i = 0; i < Nodes.Count; i++)
        {
            var x = Nodes[i]; var y = o.Nodes[i];
            if (x.Op != y.Op || x.L != y.L || x.Kind != y.Kind || x.I != y.I || x.D != y.D || x.Sub != y.Sub || x.Pos != y.Pos || x.Scope != y.Scope || x.A.Length != y.A.Length) return false;
            if (!LowCompare.SameSymbol(x.X, y.X)) return false;
            // (an operand is a boxed place or a node or block of the body outside the trial, which compare by reference:
            // object.Equals of them)
            for (int k = 0; k < x.A.Length; k++)
            {
                object p = x.A[k], q = y.A[k];
                if (!ReferenceEquals(p, q) && !(p is int pi && q is int qi && pi == qi)) return false;
            }
        }
        return true;
    }
    public override bool Equals(object? obj) => Equals(obj as LowTrial);
    public override int GetHashCode() => _hash.GetHashCode();
}

static class ListExtensions
{
    public static bool SequenceEqual<T>(this List<T> a, List<T> b) where T : struct, Enum
    {
        if (a.Count != b.Count) return false;
        for (int i = 0; i < a.Count; i++) if (!EqualityComparer<T>.Default.Equals(a[i], b[i])) return false;
        return true;
    }
}
