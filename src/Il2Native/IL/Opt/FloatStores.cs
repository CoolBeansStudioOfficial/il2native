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
/// program's meaning, not an optimization. IL2NATIVE_NO_CANON=1 (measurement only): what the stores cost.
/// </summary>
public static class FloatStores
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_CANON") == "1";

    public static void Run(LowModule m)
    {
        if (s_off || m.Canon is not { } canon) return;
        foreach (var f in m.Functions.ToArray())
        {
            if (f.IsImport || f.ForwardTo != null || f.Body == null || f.Name.StartsWith("rt.canon_", StringComparison.Ordinal)) continue;
            Run(f.Body, d => { var g = canon(d); g.Builder?.Finish(); return g; });
        }
    }

    static readonly double s_nan64 = BitConverter.Int64BitsToDouble(unchecked((long)0xFFF8000000000000UL));
    static readonly double s_nan32 = BitConverter.Int32BitsToSingle(unchecked((int)0xFFC00000));

    public static void Run(Body body, Func<bool, LowFunction> canon)
    {
        HashSet<Block>? inLoop = null;
        foreach (var b in body.Blocks)
            for (int i = 0; i < b.Code.Count; i++)
            {
                var n = b.Code[i];
                if (n.Op != Opc.Lo || n.L is not (LOp.F64Store or LOp.F32Store)) continue;
                var v = n.A[1];
                if (v.Op == Opc.Const || v is { Op: Opc.Lo, L: LOp.F64Load or LOp.F32Load }) continue;
                bool d = n.L == LOp.F64Store;
                var k = d ? VK.F64 : VK.F32;
                Node New(Opc op, VK kind, params Node[] a) => new() { Op = op, Kind = kind, A = a, Block = b, Id = body.NextId(), Pos = n.Pos, Scope = n.Scope };
                inLoop ??= Graph.LoopBlocks(body);
                var add = new List<Node>();
                Node canonical;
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
                b.Code.InsertRange(i, add);
                i += add.Count;
                n.A[1] = canonical;
            }
    }
}
