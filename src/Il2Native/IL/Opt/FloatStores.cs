#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// SPEC 8 (section 7.3): every float stored to memory is stored with .NET's NaN when it is a NaN, so no payload a
/// machine's arithmetic chose is ever in memory: not for code that reads the bits another way (a pointer cast, a struct
/// with overlapping fields, a span of bytes), and not for the engine, which copies and compares an instance's memory
/// (section 7.2). A constant and a value just loaded from memory are stored as they are. Runs after the frames' slots
/// went into variables (FrameSlots.cs): a value that stays in variables is never in memory and pays nothing. In a loop
/// the test is written out (`x == x ? x : NaN`; a call there makes the engine keep the loop's values in memory);
/// elsewhere it is a call of a small helper (LowModule.Canon). It runs in every build, optimized or not: it is the
/// program's meaning, not an optimization.
/// </summary>
public static class FloatStores
{
    public static void Run(LowModule m)
    {
        if (m.Canon is not { } canon) return;
        // (every body, dead ones too: it is the program's meaning. Which helpers the bodies call is read first, on every core;
        // the helpers are made in the order the bodies in list order first ask for them, as a loop would; then each body is
        // rewritten alone, on every core, naming them)
        var fns = new List<LowFunction>(m.Functions.Count);
        foreach (var f in m.Functions)
            if (!(f.IsImport || f.ForwardTo != null || f.Body == null || f.Name.StartsWith("rt.canon_", StringComparison.Ordinal))) fns.Add(f);
        var needs = new int[fns.Count];
        BodyKey.Each(fns.Count, i => needs[i] = Needs(fns[i].Body!));
        LowFunction? c64 = null, c32 = null;
        foreach (int n in needs)
            for (int k = 0; k < 2 && n != 0; k++)
            {
                // (the first of a body's stores asks first: its kind is in the low bits' order of first ask)
                int d = k == 0 ? n & 3 : n >> 2 & 3;
                if (d == 1 && c64 == null) { c64 = canon(true); c64.Builder?.Finish(); }
                if (d == 2 && c32 == null) { c32 = canon(false); c32.Builder?.Finish(); }
            }
        BodyKey.Each(fns.Count, i => { if (needs[i] != 0) Run(fns[i].Body!, d => (d ? c64 : c32)!); });
        // (the bodies it may have changed let their scans go)
        for (int i = 0; i < fns.Count; i++) if (needs[i] != 0) Graph.Touch(fns[i]);
    }

    /// <summary>The helpers a body's stores outside loops call, in the order it first asks for them: the low two bits the
    /// first (1: the double's, 2: the float's), the next two the second; 0 none. A body with a store in a loop only is 3 in
    /// the low bits (rewritten, no helper).</summary>
    static int Needs(FBody body)
    {
        // (no store of a float that is neither a constant nor just loaded: none, read off the body's census)
        if (!LowCensus.Of(body).FloatStore) return 0;
        HashSet<FBlock>? inLoop = null;
        int first = 0, second = 0;
        bool any = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.Op != Opc.Lo || n.L is not (LOp.F64Store or LOp.F32Store)) continue;
                var v = n.A[1];
                if (v.Op == Opc.Const || v is { Op: Opc.Lo, L: LOp.F64Load or LOp.F32Load }) continue;
                any = true;
                inLoop ??= Graph.LoopBlocks(body);
                if (inLoop.Contains(b)) continue;
                int d = n.L == LOp.F64Store ? 1 : 2;
                if (first == 0) first = d; else if (second == 0 && d != first) second = d;
            }
        return first != 0 ? first | second << 2 : any ? 3 : 0;
    }

    static readonly double s_nan64 = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000000UL));
    static readonly double s_nan32 = BitConverter.Int32BitsToSingle(unchecked((int)0xFFC00000));

    public static void Run(FBody body, Func<bool, LowFunction> canon)
    {
        HashSet<FBlock>? inLoop = null;
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.Lo || n.L is not (LOp.F64Store or LOp.F32Store)) continue;
                var v = n.A[1];
                if (v.Op == Opc.Const || v is { Op: Opc.Lo, L: LOp.F64Load or LOp.F32Load }) continue;
                bool d = n.L == LOp.F64Store;
                var k = d ? VK.F64 : VK.F32;
                FNode New(Opc op, VK kind, params FNode[] a) => body.Low(op, kind, a: a, block: b, id: body.NextId(), pos: n.Pos, scope: n.Scope);
                inLoop ??= Graph.LoopBlocks(body);
                var add = new List<FNode>();
                FNode canonical;
                if (inLoop.Contains(b))
                {
                    var nan = New(Opc.Const, k); nan.D = d ? s_nan64 : s_nan32;
                    var eq = New(Opc.Lo, VK.I32, v, v); eq.L = d ? LOp.F64Eq : LOp.F32Eq;
                    canonical = New(Opc.Select, k, v, nan, eq);
                    add.AddRange([nan, eq, canonical]);
                }
                else
                {
                    canonical = New(Opc.Call, k, v); canonical.X = canon(d);
                    add.Add(canonical);
                }
                b.Code.InsertRange(i, [.. add]);
                i += add.Count;
                n.A.Set(1, canonical);
            }
    }
}
