#nullable enable
using System;
using System.Collections.Generic;

namespace Il2Native.IL.Ir;

/// <summary>The backward liveness Ownership.Liveness and the memory plan's Planner.Liveness compute, over bit sets: the same
/// least fixed point (a block's live-in is what its code uses before defining it, with what is live out of it less what it
/// defines; its live-out the live-in of its successors, its finally ends and its exception successors, with what a phi of a
/// successor copies from it), solved without a set made per block per pass. The sets handed back hold the same nodes as
/// the pass-by-pass solution, in the order the nodes were first met (the users ask membership, or sort).
/// IL2NATIVE_NO_FAST_LIVENESS=1: the pass-by-pass solution, as before.</summary>
internal static class LiveSets
{
    internal static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_FAST_LIVENESS") == "1";
    /// <summary>IL2NATIVE_FAST_LIVENESS_BREAK=1 (SPEC 7 twin, the rule broken): a block's exception successors are left out of
    /// its live-out, so what only a catch uses is let go before the try ends (f1007 fails).</summary>
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_FAST_LIVENESS_BREAK") == "1";

    /// <summary>Fills liveIn and liveOut for every block of the body. kept(a): the values a use of a keeps live; skip(k, n):
    /// whether the use of k at n does not keep it (null: every use does). ends and exc: each block's finally ends and its
    /// exception successors, as the callers find them.</summary>
    internal static void Solve(Body body, Dictionary<Block, List<Block>> ends, Dictionary<Block, List<Block>> exc,
        Func<Node, IReadOnlyList<Node>> kept, Func<Node, Node, bool>? skip,
        Dictionary<Block, HashSet<Node>> liveIn, Dictionary<Block, HashSet<Node>> liveOut)
    {
        var blocks = body.Blocks;
        int nb = blocks.Count;
        var bi = new Dictionary<Block, int>(nb);
        for (int i = 0; i < nb; i++) bi[blocks[i]] = i;
        // (the values: every one a use or a phi's copy keeps, numbered in the order met)
        var idx = new Dictionary<Node, int>();
        var nodes = new List<Node>();
        int Id(Node k)
        {
            if (!idx.TryGetValue(k, out int x)) { x = nodes.Count; idx[k] = x; nodes.Add(k); }
            return x;
        }
        foreach (var b in blocks)
        {
            foreach (var n in b.Code) foreach (var a in n.A) foreach (var k in kept(a)) Id(k);
            foreach (var phi in b.Phis) foreach (var a in phi.A) foreach (var k in kept(a)) Id(k);
        }
        int w = (nodes.Count + 63) >> 6;
        var gen = new ulong[nb * w];
        var def = new ulong[nb * w];
        var phiOut = new ulong[nb * w];
        var inS = new ulong[nb * w];
        var outS = new ulong[nb * w];
        var succs = new int[nb][];
        var tmp = new ulong[w];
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
                    foreach (var k in kept(a))
                        if (skip == null || !skip(k, n)) { int x = idx[k]; tmp[x >> 6] |= 1UL << x; }
            }
            foreach (var phi in b.Phis) if (idx.TryGetValue(phi, out int d)) tmp[d >> 6] &= ~(1UL << d);
            Array.Copy(tmp, 0, gen, o, w);
            foreach (var n in b.Code) if (idx.TryGetValue(n, out int d)) def[o + (d >> 6)] |= 1UL << d;
            foreach (var phi in b.Phis) if (idx.TryGetValue(phi, out int d)) def[o + (d >> 6)] |= 1UL << d;
            var list = new List<int>();
            foreach (var s in b.Succs)
            {
                list.Add(bi[s]);
                // (a successor's phis copy this block's operand: each copy keeps what the operand keeps)
                int pi = s.Preds.IndexOf(b);
                if (pi >= 0) foreach (var phi in s.Phis) foreach (var k in kept(phi.A[pi])) { int x = idx[k]; phiOut[o + (x >> 6)] |= 1UL << x; }
            }
            if (ends.TryGetValue(b, out var e)) foreach (var s in e) list.Add(bi[s]);
            if (!s_break) foreach (var s in exc[b]) list.Add(bi[s]);
            succs[i] = list.ToArray();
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
        for (int i = 0; i < nb; i++)
        {
            liveIn[blocks[i]] = ToSet(inS, i * w, w, nodes);
            liveOut[blocks[i]] = ToSet(outS, i * w, w, nodes);
        }
    }

    static HashSet<Node> ToSet(ulong[] bits, int o, int w, List<Node> nodes)
    {
        int count = 0;
        for (int j = 0; j < w; j++) count += System.Numerics.BitOperations.PopCount(bits[o + j]);
        var set = new HashSet<Node>(count);
        for (int j = 0; j < w; j++)
            for (ulong v = bits[o + j]; v != 0; v &= v - 1)
                set.Add(nodes[(j << 6) + System.Numerics.BitOperations.TrailingZeroCount(v)]);
        return set;
    }
}
