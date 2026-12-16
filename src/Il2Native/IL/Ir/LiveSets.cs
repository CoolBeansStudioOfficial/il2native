#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>The backward liveness Ownership.Liveness and the memory plan's Planner.Liveness compute, over bit sets: the same
/// least fixed point (a block's live-in is what its code uses before defining it, with what is live out of it less what it
/// defines; its live-out the live-in of its successors, its finally ends and its exception successors, with what a phi of a
/// successor copies from it), solved without a set made per block per pass. The sets handed back hold their nodes in the
/// order the nodes were first met (the users ask membership, or sort).</summary>
internal static class LiveSets
{
    /// <summary>Fills liveIn and liveOut for every block of the body. kept(a): the values a use of a keeps live; skip(k, n):
    /// whether the use of k at n does not keep it (null: every use does). flow: the body's blocks and each one's successors with its
    /// finally ends and exception successors (BlockFlow, made once per plan for every solve over the body's shape).</summary>
    internal static void Solve(FBody body, BlockFlow flow,
        Func<FNode, IReadOnlyList<FNode>> kept, Func<FNode, FNode, bool>? skip,
        LiveMap liveIn, LiveMap liveOut)
    {
        S4Probe.Solves++;
        var blocks = flow.Blocks;
        int nb = blocks.Length;
        var succs = flow.Succs;
        // (the values: every one a use or a phi's copy keeps, numbered in the order met)
        var idx = new Dictionary<FNode, int>();
        var nodes = new List<FNode>();
        int Id(FNode k)
        {
            if (!idx.TryGetValue(k, out int x)) { x = nodes.Count; idx[k] = x; nodes.Add(k); }
            return x;
        }
        for (int bx = 0; bx < nb; bx++)
        {
            var b = blocks[bx];
            // (the kept lists by index: an IReadOnlyList's foreach boxes its enumerator)
            foreach (var n in b.Code) foreach (var a in n.A) { var ks = kept(a); for (int q = 0; q < ks.Count; q++) Id(ks[q]); }
            foreach (var phi in b.Phis) foreach (var a in phi.A) { var ks = kept(a); for (int q = 0; q < ks.Count; q++) Id(ks[q]); }
        }
        int w = (nodes.Count + 63) >> 6;
        // (the scratch sets: the thread's, cleared; the answers' own arrays are new, LiveMap keeps them)
        var scratch = t_scratch ??= new Scratch();
        var gen = scratch.Take(ref scratch.Gen, nb * w);
        var def = scratch.Take(ref scratch.Def, nb * w);
        var phiOut = scratch.Take(ref scratch.PhiOut, nb * w);
        var tmp = scratch.Take(ref scratch.Tmp, w);
        var inS = new ulong[nb * w];
        var outS = new ulong[nb * w];
        for (int i = 0; i < nb; i++)
        {
            var b = blocks[i];
            int o = i * w;
            // (gen: the backward scan from nothing; a value is used before it is defined only across blocks, so what the
            // scan removes at a definition is only ever its own later uses)
            Array.Clear(tmp);
            for (int c = b.Code.Count - 1; c >= 0; c--)
            {
                var n = b.Code[c];
                if (idx.TryGetValue(n, out int d)) tmp[d >> 6] &= ~(1UL << d);
                foreach (var a in n.A)
                {
                    var ks = kept(a);
                    for (int q = 0; q < ks.Count; q++)
                    {
                        var k = ks[q];
                        if (skip == null || !skip(k, n)) { int x = idx[k]; tmp[x >> 6] |= 1UL << x; }
                    }
                }
            }
            foreach (var phi in b.Phis) if (idx.TryGetValue(phi, out int d)) tmp[d >> 6] &= ~(1UL << d);
            Array.Copy(tmp, 0, gen, o, w);
            foreach (var n in b.Code) if (idx.TryGetValue(n, out int d)) def[o + (d >> 6)] |= 1UL << d;
            foreach (var phi in b.Phis) if (idx.TryGetValue(phi, out int d)) def[o + (d >> 6)] |= 1UL << d;
            foreach (var s in b.Succs)
            {
                // (a successor's phis copy this block's operand: each copy keeps what the operand keeps)
                if (s.Phis.Count == 0) continue;
                int pi = s.Preds.IndexOf(b);
                if (pi >= 0) foreach (var phi in s.Phis) { var ks = kept(phi.A[pi]); for (int q = 0; q < ks.Count; q++) { int x = idx[ks[q]]; phiOut[o + (x >> 6)] |= 1UL << x; } }
            }
            // (live-in starts at gen: the solution only grows)
            Array.Copy(gen, o, inS, o, w);
        }
        for (bool changed = true; changed;)
        {
            changed = false;
            for (int i = nb - 1; i >= 0; i--)
            {
                int o = i * w;
                for (int j = 0; j < w; j++)
                {
                    ulong v = phiOut[o + j];
                    foreach (int s in succs[i]) v |= inS[s * w + j];
                    outS[o + j] = v;
                    ulong nv = gen[o + j] | (v & ~def[o + j]);
                    if (nv != inS[o + j]) { inS[o + j] = nv; changed = true; }
                }
            }
        }
        // (the bit sets themselves are the answer: no set made per block, LiveMap)
        liveIn.Fill(body, flow.Pos, inS, w, nodes, idx);
        liveOut.Fill(body, flow.Pos, outS, w, nodes, idx);
    }

    /// <summary>A thread's scratch bit sets for Solve (gen, def, the phis' copies, the scan): grown as needed, cleared per solve.</summary>
    sealed class Scratch
    {
        public ulong[] Gen = [], Def = [], PhiOut = [], Tmp = [];
        public ulong[] Take(ref ulong[] a, int n)
        {
            if (a.Length < n) a = new ulong[Math.Max(n, a.Length * 2)];
            else Array.Clear(a, 0, n);
            return a;
        }
    }
    [ThreadStatic] static Scratch? t_scratch;
}

/// <summary>A body's control flow as its liveness solves and reach questions walk it, made once for the body's shape (ME-S4: one per plan,
/// where Ownership.Liveness, Planner.Liveness and Planner.Reaches each made their own): the blocks in the body's order, each block's
/// position by its index, and each one's successors (its own, a finally end's leave targets: Ownership.FinallyEnds, and its exception
/// successors: Ownership.ExceptionSuccs) as positions; the predecessors along those when asked.</summary>
internal sealed class BlockFlow
{
    readonly FBody _body;
    readonly int _shape;
    public readonly FBlock[] Blocks;
    /// <summary>By block index: the block's position in Blocks (-1: not in the body's list).</summary>
    public readonly int[] Pos;
    /// <summary>By position: the successors, then the finally end's targets, then the exception successors (positions; an edge twice
    /// as often as it is there).</summary>
    public readonly int[][] Succs;
    /// <summary>By position: the exception successors (Ownership.ExceptionSuccs' order).</summary>
    readonly FBlock[][] _exc;
    int[][]? _preds;

    BlockFlow(FBody body)
    {
        _body = body;
        _shape = body.ShapeVersion;
        var list = body.Blocks;
        int nb = list.Count;
        Blocks = new FBlock[nb];
        int maxIx = -1;
        for (int i = 0; i < nb; i++) { var b = list[i]; Blocks[i] = b; if (b.Ix > maxIx) maxIx = b.Ix; }
        Pos = new int[maxIx + 1];
        Array.Fill(Pos, -1);
        for (int i = 0; i < nb; i++) Pos[Blocks[i].Ix] = i;
        var ends = Ownership.FinallyEnds(body);
        // (a block's exception successors are its region's: one array per region)
        var byRegion = new Dictionary<int, FBlock[]>();
        _exc = new FBlock[nb][];
        Succs = new int[nb][];
        var tmp = new List<int>();
        for (int i = 0; i < nb; i++)
        {
            var b = Blocks[i];
            var r = b.Region;
            int rk = r.IsNull ? -1 : r.Ix;
            if (!byRegion.TryGetValue(rk, out var exc)) byRegion[rk] = exc = r.IsNull ? [] : [.. Ownership.ExceptionSuccs(b)];
            _exc[i] = exc;
            tmp.Clear();
            foreach (var s in b.Succs) tmp.Add(PosOf(s));
            if (ends.TryGetValue(b, out var e)) foreach (var s in e) tmp.Add(PosOf(s));
            foreach (var s in exc) tmp.Add(PosOf(s));
            Succs[i] = tmp.ToArray();
        }
    }

    int PosOf(FBlock b) => (uint)b.Ix < (uint)Pos.Length ? Pos[b.Ix] : -1;

    /// <summary>The flow of the body as it is: <paramref name="had"/> when it was made for this body's shape, else a new one.</summary>
    public static BlockFlow Of(FBody body, BlockFlow? had) =>
        had != null && ReferenceEquals(had._body, body) && had._shape == body.ShapeVersion && had.Blocks.Length == body.Blocks.Count ? had : new BlockFlow(body);

    /// <summary>The block's exception successors (Ownership.ExceptionSuccs).</summary>
    public FBlock[] ExceptionSuccs(FBlock b) => _exc[Pos[b.Ix]];

    /// <summary>By position: the blocks with an edge (as Succs has them) into it, positions, in block order.</summary>
    public int[][] Preds
    {
        get
        {
            if (_preds != null) return _preds;
            int nb = Blocks.Length;
            var count = new int[nb];
            foreach (var ss in Succs) foreach (int s in ss) if (s >= 0) count[s]++;
            var p = new int[nb][];
            for (int i = 0; i < nb; i++) { p[i] = count[i] == 0 ? [] : new int[count[i]]; count[i] = 0; }
            for (int i = 0; i < nb; i++) foreach (int s in Succs[i]) if (s >= 0) p[s][count[s]++] = i;
            return _preds = p;
        }
    }
}

/// <summary>Per block of a body, the values live at its entry (or its exit), as LiveSets.Solve left them: one bit set per block over the
/// values it numbered, read in place. A block's set enumerates its values in the order they were first met (the order its HashSet held
/// them in when the solve made one per block).</summary>
public sealed class LiveMap
{
    FBody? _body;
    int[] _pos = [];
    ulong[] _bits = [];
    int _w;
    List<FNode> _nodes = [];
    Dictionary<FNode, int> _idx = [];

    internal void Fill(FBody body, int[] pos, ulong[] bits, int w, List<FNode> nodes, Dictionary<FNode, int> idx)
    {
        _body = body; _pos = pos; _bits = bits; _w = w; _nodes = nodes; _idx = idx;
    }

    public bool TryGetValue(FBlock b, out LiveSet set)
    {
        if (b.IsNull || !ReferenceEquals(b.Body, _body) || (uint)b.Ix >= (uint)_pos.Length || _pos[b.Ix] < 0) { set = default; return false; }
        set = new LiveSet(this, _pos[b.Ix] * _w);
        return true;
    }

    public LiveSet this[FBlock b] => TryGetValue(b, out var s) ? s : throw new KeyNotFoundException("no live set for block " + b);

    /// <summary>The values live at one block's entry or exit (LiveMap).</summary>
    public readonly struct LiveSet
    {
        readonly LiveMap _m;
        readonly int _o;
        internal LiveSet(LiveMap m, int o) { _m = m; _o = o; }

        public bool Contains(FNode n) => _m != null && _m._idx.TryGetValue(n, out int x) && (_m._bits[_o + (x >> 6)] & (1UL << x)) != 0;

        public bool Overlaps(IEnumerable<FNode> other)
        {
            foreach (var n in other) if (Contains(n)) return true;
            return false;
        }

        public int Count
        {
            get
            {
                int c = 0;
                if (_m != null) for (int j = 0; j < _m._w; j++) c += System.Numerics.BitOperations.PopCount(_m._bits[_o + j]);
                return c;
            }
        }

        /// <summary>A set of its own holding these values (added in this set's order).</summary>
        public HashSet<FNode> ToHashSet()
        {
            var r = new HashSet<FNode>(Count);
            foreach (var n in this) r.Add(n);
            return r;
        }

        public Enumerator GetEnumerator() => new(_m, _o);

        public struct Enumerator
        {
            readonly LiveMap? _m;
            readonly int _o;
            int _j;
            ulong _v;
            FNode _cur;
            internal Enumerator(LiveMap? m, int o) { _m = m; _o = o; _j = -1; _v = 0; _cur = default; }
            public readonly FNode Current => _cur;
            public bool MoveNext()
            {
                if (_m == null) return false;
                while (_v == 0)
                {
                    if (++_j >= _m._w) return false;
                    _v = _m._bits[_o + _j];
                }
                _cur = _m._nodes[(_j << 6) + System.Numerics.BitOperations.TrailingZeroCount(_v)];
                _v &= _v - 1;
                return true;
            }
        }
    }
}
