#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;

namespace Il2Native.IL.Opt;

/// <summary>
/// A conditional step without a branch (section 5). `if (c) x += k;` (k a constant, c a comparison) is a branch the
/// processor must guess, wrong about as often as not when c depends on the data (counting the items of a list that have
/// some property). A comparison's result is 0 or 1, so the same value is `x + c * k`, computed without a branch: the
/// block that ends in the test does the step itself and goes on where the then-side went. Nothing else changes: the
/// arithmetic wraps as the addition did, and none of it can fail. The step is to a variable (load, add, store) or to a
/// value a phi takes where the sides meet. IL2NATIVE_NO_IF_CONVERT=1: none of it.
/// </summary>
public static class IfConvert
{
    public static readonly bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_IF_CONVERT") == "1";

    static bool Compare(Node c) => c.Op == Opc.Lo && c.L is
        LOp.I32Eqz or LOp.I32Eq or LOp.I32Ne or LOp.I32LtS or LOp.I32LtU or LOp.I32GtS or LOp.I32GtU or LOp.I32LeS or LOp.I32LeU or LOp.I32GeS or LOp.I32GeU
        or LOp.I64Eqz or LOp.I64Eq or LOp.I64Ne or LOp.I64LtS or LOp.I64LtU or LOp.I64GtS or LOp.I64GtU or LOp.I64LeS or LOp.I64LeU or LOp.I64GeS or LOp.I64GeU;

    /// <summary>The step `v + k` or `v - k` of a node, as (v, k); null when it is not one.</summary>
    static (Node V, long K)? Step(Node s)
    {
        if (s.Op != Opc.Lo || s.A.Length != 2 || s.A[1] is not { Op: Opc.Const, X: null } k) return null;
        return s.L switch
        {
            LOp.I32Add => (s.A[0], (int)k.I), LOp.I32Sub => (s.A[0], (int)-k.I),
            LOp.I64Add => (s.A[0], k.I), LOp.I64Sub => (s.A[0], -k.I),
            _ => null,
        };
    }

    /// <summary>Returns whether the body changed.</summary>
    public static bool Run(Body body)
    {
        if (Off) return false;
        bool any = false;
        foreach (var b in body.Blocks.ToArray())
        {
            if (b.Term is not { Op: Opc.BrIf } t || b.Succs.Count != 2 || !Compare(t.A[0])) continue;
            Block then = b.Succs[0], join = b.Succs[1];
            if (then == join || then.Preds.Count != 1 || then.Region != b.Region || then.Phis.Count != 0) continue;
            if (then.Succs.Count != 1 || then.Succs[0] != join || then.Term is not { Op: Opc.Br }) continue;
            var code = then.Code;
            Node? step = null, store = null, load = null;
            if (code.Count == 5 && code[0] is { Op: Opc.VarLd } ld && code[3] is { Op: Opc.VarSt } st && st.I == ld.I && st.A[0] == code[2]
                && code[1] is { Op: Opc.Const, X: null } && Step(code[2]) is { } sv && sv.V == ld)
            { step = code[2]; store = st; load = ld; }
            else if (code.Count == 3 && code[0] is { Op: Opc.Const, X: null } && Step(code[1]) is { } pv && pv.V.Block != then)
            {
                // (the step's value is used only by the phi where the sides meet, which takes the value before it from b)
                int pi = join.Preds.IndexOf(then), bi = join.Preds.IndexOf(b);
                if (pi < 0 || bi < 0 || join.Preds.Count != 2) continue;
                int uses = 0; Node? phi = null;
                foreach (var x in join.Phis) for (int a = 0; a < x.A.Length; a++) if (x.A[a] == code[1]) { uses++; phi = x; }
                foreach (var o in body.Blocks) if (o != join) foreach (var x in o.Code) foreach (var a in x.A) if (a == code[1]) uses += 2;
                foreach (var x in join.Code) foreach (var a in x.A) if (a == code[1]) uses += 2;
                if (uses != 1 || phi!.A[pi] != code[1] || phi.A[bi] != pv.V) continue;
                step = code[1];
            }
            else continue;
            var (v, k) = Step(step).GetValueOrDefault();
            bool wide = step.Kind == VK.I64;
            Node New(Opc op, VK kind, LOp l = LOp.None, params Node[] a) => new() { Op = op, Kind = kind, L = l, A = a, Id = body.NextId(), Block = b, Pos = t.Pos, Scope = t.Scope };
            var at = b.Code.Count - 1;
            var add = new List<Node>();
            Node m = t.A[0];
            if (wide) add.Add(m = New(Opc.Lo, VK.I64, LOp.I64ExtendI32U, m));
            if (k != 1)
            {
                var kc = New(Opc.Const, wide ? VK.I64 : VK.I32); kc.I = k;
                add.Add(kc);
                add.Add(m = New(Opc.Lo, wide ? VK.I64 : VK.I32, wide ? LOp.I64Mul : LOp.I32Mul, m, kc));
            }
            if (store != null)
            {
                var l2 = New(Opc.VarLd, load!.Kind); l2.I = load.I;
                add.Add(l2);
                var s2 = New(Opc.Lo, step.Kind, wide ? LOp.I64Add : LOp.I32Add, l2, m);
                add.Add(s2);
                var st2 = New(Opc.VarSt, VK.Void, LOp.None, s2); st2.I = store.I;
                add.Add(st2);
            }
            else
            {
                var s2 = New(Opc.Lo, step.Kind, wide ? LOp.I64Add : LOp.I32Add, v, m);
                add.Add(s2);
                int bi = join.Preds.IndexOf(b);
                foreach (var x in join.Phis) if (x.A[join.Preds.IndexOf(then)] == step) x.A[bi] = s2;
            }
            b.Code.InsertRange(at, add);
            // (the edge to the then-side goes; the one to where they meet stays, with its phi operands)
            Graph.UnlinkAt(b, 0);
            b.Code[^1] = New(Opc.Br, VK.Void);
            any = true;
        }
        if (any) { LowBuilder.Prune(body); Graph.Simplify(body); }
        return any;
    }
}
