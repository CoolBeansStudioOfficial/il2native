#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// Section 5: a struct's copy and a frame's clearing are a memory copy and fill of a few bytes, a size known when
/// compiling. Engines run those operations as calls into their runtime, far slower than the loads and stores they stand
/// for, so a small one of constant size becomes the loads and stores: a copy reads every word before it writes any (the
/// same result as the copy when the two overlap), a fill of zero stores zero words.
/// (A copy whose size is known only at run time stays one; the back end may give it a helper of its own:
/// Wasm/SmallBlocks.cs.)
/// </summary>
public static class SmallBlocks
{
    const int MaxCopy = 64, MaxFill = 128;

    static bool Size(FNode n, int max, out int size)
    {
        size = n is { Op: Opc.Const, X: null } ? (int)n.I : 0;
        return size > 0 && size <= max && size % 4 == 0;
    }

    /// <summary>Returns whether the body changed.</summary>
    public static bool Run(FBody body)
    {
        bool any = false;
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.Lo || n.L is not (LOp.MemoryCopy or LOp.MemoryFill)) continue;
                var add = new List<FNode>();
                FNode New(Opc op, VK kind, params FNode[] a) { var x = body.Low(op, kind, a: a, block: b, id: body.NextId(), pos: n.Pos, scope: n.Scope); add.Add(x); return x; }
                FNode Lo(LOp l, VK kind, long offset, params FNode[] a) { var x = New(Opc.Lo, kind, a); x.L = l; x.I = offset; x.Sub = (byte)LOps.NaturalAlign(l); return x; }
                if (n.L == LOp.MemoryCopy && Size(n.A[2], MaxCopy, out int cn))
                {
                    FNode dst = n.A[0], src = n.A[1];
                    int words = cn / 8;
                    var vals = new List<(FNode v, LOp store, int at)>();
                    for (int k = 0; k < words; k++) vals.Add((Lo(LOp.I64Load, VK.I64, 8 * k, src), LOp.I64Store, 8 * k));
                    if (cn % 8 != 0) vals.Add((Lo(LOp.I32Load, VK.I32, 8 * words, src), LOp.I32Store, 8 * words));
                    foreach (var (v, store, at) in vals) Lo(store, VK.Void, at, dst, v);
                }
                else if (n.L == LOp.MemoryFill && n.A[1] is { Op: Opc.Const, X: null, I: 0 } && Size(n.A[2], MaxFill, out int fn))
                {
                    var dst = n.A[0];
                    int words = fn / 8;
                    FNode z64 = default, z32 = default;
                    for (int k = 0; k < words; k++) { if (z64.IsNull) z64 = Zero(New(Opc.Const, VK.I64)); Lo(LOp.I64Store, VK.Void, 8 * k, dst, z64); }
                    if (fn % 8 != 0) { z32 = Zero(New(Opc.Const, VK.I32)); Lo(LOp.I32Store, VK.Void, 8 * words, dst, z32); }
                }
                else continue;
                b.Code.RemoveAt(i);
                b.Code.InsertRange(i, [.. add]);
                i += add.Count - 1;
                any = true;
            }
        if (any) Graph.RemoveDead(body);
        return any;
    }

    static FNode Zero(FNode c) { c.I = 0; return c; }
}
