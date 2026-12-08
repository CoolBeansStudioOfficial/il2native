#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>
/// Address-taken locals that no longer need an address (LLVM's mem2reg/SROA for the frame, RyuJIT's local address
/// visitor): a variable of a number or pointer type whose every address (LocA) is the address of a load or a store of
/// the variable's own type, right there, is read and written as a variable, and leaves the frame. Inlining makes most of
/// them: `x.Equals(y)` on an int in generic code takes x's address (ldarga) for Int32.Equals, whose body, inlined, is a
/// load through it; with the variable out of the frame the method has no frame, no stack pointer traffic and no handler
/// that puts the stack pointer back, and is then small enough to be inlined itself (GenericEqualityComparer&lt;int&gt;.Equals
/// is `x == y`). Each load is the variable's value where it stands, each store a write of it, so the body means what it
/// meant. References are left (a store through an address counts otherwise than a variable's), and structs (their
/// fields' addresses are the frame's: Opt/FrameSlots.cs). Nothing in a body with a filter, whose function uses the frame's
/// variables (f604). Returns the variables taken out of the frame.
/// IL2NATIVE_NO_SLOT_PROMOTION=1: none. IL2NATIVE_SLOT_PROMOTION_BREAK=1 (the rule's break twin, SPEC 7): a store through
/// the address is dropped, so the variable keeps its old value (f997).
/// </summary>
public static class SlotPromotion
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SLOT_PROMOTION") == "1";
    static readonly bool s_break = Environment.GetEnvironmentVariable("IL2NATIVE_SLOT_PROMOTION_BREAK") == "1";
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_SLOT_PROMOTION_TRACE") == "1";
    public static int Total;

    public static int Run(Body body)
    {
        if (s_off) return 0;
        // (a filter is a function of its own that reads and writes the method's variables in the frame: FilterSlots.cs)
        foreach (var r in body.Regions) if (r.Kind == RegionKind.Filter) return 0;
        // (the frame variables that may go: numbers and pointers, not an argument's caller copy)
        var cand = new bool[body.Vars.Count];
        bool any = false;
        for (int i = 0; i < body.Vars.Count; i++)
        {
            var v = body.Vars[i];
            if (v.InFrame && v.ArgIndex < 0 && v.Kind is VK.I32 or VK.I64 or VK.F32 or VK.F64 or VK.Ptr) { cand[i] = true; any = true; }
        }
        if (!any) return 0;
        // (every use of every address of a candidate: the address of a load or a store of the variable's type, nothing else)
        foreach (var b in body.Blocks)
        {
            foreach (var n in b.Phis) Uses(n, ok: false);
            foreach (var n in b.Code)
            {
                bool okAt0 = n.Op == Opc.LdInd && n.A.Length == 1 || n.Op == Opc.StInd && n.A.Length == 2;
                Uses(n, okAt0);
            }
        }
        void Uses(Node n, bool ok)
        {
            for (int k = 0; k < n.A.Length; k++)
            {
                var a = n.A[k];
                if (a.Op != Opc.LocA || (int)a.I is not (>= 0 and var s) || s >= cand.Length || !cand[s]) continue;
                var vt = body.Vars[s].Type;
                if (!ok || k != 0 || n.Type != vt || n.Ovf) cand[s] = false;
            }
        }
        int promoted = 0;
        for (int i = 0; i < cand.Length; i++) if (cand[i]) { body.Vars[i].InFrame = false; body.Vars[i].Offset = 0; promoted++; }
        if (promoted == 0) return 0;
        foreach (var b in body.Blocks)
        {
            for (int j = 0; j < b.Code.Count; j++)
            {
                var n = b.Code[j];
                if (n.Op is not (Opc.LdInd or Opc.StInd) || n.A[0] is not { Op: Opc.LocA } la || !cand[(int)la.I]) continue;
                if (n.Op == Opc.LdInd) { n.Op = Opc.VarLd; n.I = la.I; n.A = []; }
                else { n.Op = Opc.VarSt; n.I = la.I; n.A = [n.A[1]]; n.Kind = VK.Void; n.Moves = 0; if (s_break) n.Op = Opc.LocA; }
            }
            // (the addresses themselves are used no more; the break twin's stores went with them)
            b.Code.RemoveAll(x => x.Op == Opc.LocA && (int)x.I is >= 0 and var s && s < cand.Length && cand[s]);
        }
        System.Threading.Interlocked.Add(ref Total, promoted);
        if (s_trace) Console.Error.WriteLine($"slot promotion: {body.Method}: {promoted} variables");
        return promoted;
    }
}
