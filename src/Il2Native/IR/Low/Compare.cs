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
    internal void Seal()
    {
        long h = Nodes.Count;
        foreach (var n in Nodes) h = h * 31 + (int)n.Op * 7 + (int)n.L * 13 + n.I;
        _hash = h;
    }
    public bool Equals(LowTrial? o)
    {
        if (o == null || o._hash != _hash || o.Nodes.Count != Nodes.Count || !o.Vars.SequenceEqual(Vars)) return false;
        for (int i = 0; i < Nodes.Count; i++)
        {
            var x = Nodes[i]; var y = o.Nodes[i];
            if (x.Op != y.Op || x.L != y.L || x.Kind != y.Kind || x.I != y.I || x.D != y.D || x.Sub != y.Sub || x.Pos != y.Pos || x.Scope != y.Scope || x.A.Length != y.A.Length) return false;
            if (!LowCompare.SameSymbol(x.X, y.X)) return false;
            for (int k = 0; k < x.A.Length; k++) if (!Equals(x.A[k], y.A[k])) return false;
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
