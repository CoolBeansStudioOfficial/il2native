#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Memory;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Ir;

/// <summary>
/// Guarded devirtualization, NativeAOT's whole-program devirtualization in a form that tolerates late imports. A virtual or
/// interface call whose receiver the solver places among a few classes (at most MaxTargets) becomes a chain of exact type
/// tests, each class's implementation called directly, and the original call, the dispatch through the stub, as the last
/// case:
/// <code>
///   if (TypeIs C1 r) r.C1.m() else if (TypeIs C2 r) r.C2.m() else ... else r.m()   // the last as it was
/// </code>
/// A type constructed after the solve (a late import) takes the last case, so the answer is the same as before; null takes it
/// too, and throws there. The direct calls are the inliner's like any (Inline.cs): small implementations go into the
/// loop, as NativeAOT's do, in place of two calls (the stub, then the implementation). Only calls of a number or nothing
/// are rewritten (the join's phi of a number needs no counts), whose arguments are numbers and objects (no struct), outside
/// filters, where every implementation is a method with a body small enough that the inliner will take it (a call that
/// stays a call gains the stub's call, but grows the code). IL2WASM_NO_GUARDED_DEVIRT=1: none.
/// </summary>
static class GuardedDevirt
{
    static readonly bool s_off = Environment.GetEnvironmentVariable("IL2WASM_NO_GUARDED_DEVIRT") == "1";
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2WASM_GUARDED_DEVIRT_TRACE") == "1";
    public const int MaxTargets = 4;
    const int MaxSitesPerBody = 16;

    public static int Sites;
    /// <summary>The classes tested before the call that is the last case (the node itself: a copy of it elsewhere has no entry, and is the stub's call).</summary>
    public static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Node, TypeDesc[]> Tested = new();

    public static void Run(Body body, ProgramSolution? sol)
    {
        if (s_off || sol == null || !sol.Covers(body.Method)) return;
        int done = 0;
        // (the blocks as they were, and the tail of each block that was split: it may hold more sites)
        var work = new Queue<Block>(body.Blocks);
        while (work.Count > 0 && done < MaxSitesPerBody)
        {
            var b = work.Dequeue();
            if (InFilter(b.Region)) continue;
            for (int k = 0; k < b.Code.Count; k++)
            {
                var n = b.Code[k];
                if (n.Op != Opc.Call || n.IsTerminator || (CallKind)n.Sub == CallKind.Direct || n.A.Length == 0 || n.A[0].Kind != VK.Ref) continue;
                if (!Eligible(n)) continue;
                if (sol.GuardTargets(body.Method, n, MaxTargets) is not { Count: > 0 } targets) continue;
                if (!targets.All(t => Usable(t.Type, t.Impl))) continue;
                var join = Rewrite(body, b, k, targets);
                done++;
                Sites++;
                if (s_trace) Console.Error.WriteLine($"guarded devirt: {body.Method}: {n.X} over {string.Join(", ", targets.Select(t => t.Type))}");
                work.Enqueue(join);
                break;
            }
        }
        if (done > 0) Renumber(body);
    }

    static bool InFilter(Region? r)
    {
        for (; r != null; r = r.Parent) if (r.Kind == RegionKind.Filter) return true;
        return false;
    }

    /// <summary>A call whose result and arguments the rewrite can copy: nothing or a number back, no struct in.</summary>
    static bool Eligible(Node n)
    {
        if (n.Kind is not (VK.Void or VK.I32 or VK.I64 or VK.F32 or VK.F64)) return false;
        foreach (var a in n.A) if (a.Kind is VK.Struct or VK.Ptr) return false;
        return n.X is MethodDesc m && !m.OwningType.IsValueType;
    }

    /// <summary>A class an exact test can name and whose method the inliner will take: a plain class (not a value type, an array,
    /// a delegate, an open type) with a method of an IL body no longer than the inliner's budget allows.</summary>
    static bool Usable(TypeDesc t, MethodDesc impl)
    {
        if (t.IsValueType || t.IsArray || t.IsPointer || t.IsByRef || t.IsInterface || t.IsGenericParameter || t.IsCanonicalSubtype(CanonicalFormKind.Any)) return false;
        if (t is MetadataType { IsAbstract: true }) return false;
        if (impl.IsAbstract || impl.IsPInvoke || impl.IsInternalCall || impl.IsNoInlining) return false;
        if (impl.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em) return false;
        int limit = em.IsAggressiveInlining ? 2 * Inline.Budget : Inline.Budget;
        if (Internal.IL.EcmaMethodIL.Create(em) is not { } il) return false;
        return il.GetILBytes().Length <= 6 * limit;
    }

    static Block Rewrite(Body body, Block b, int k, IReadOnlyList<(TypeDesc Type, MethodDesc Impl)> targets)
    {
        var call = b.Code[k];
        var recv = call.A[0];
        bool hasResult = call.Kind != VK.Void;
        int n = targets.Count;
        // the tail: what follows the call, and b's terminator, moves to the join
        var join = NewBlock(body, b);
        var tail = b.Code.GetRange(k + 1, b.Code.Count - k - 1);
        b.Code.RemoveRange(k, b.Code.Count - k);
        foreach (var x in tail) { x.Block = join; join.Code.Add(x); }
        foreach (var s in b.Succs) { for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == b) s.Preds[i] = join; join.Succs.Add(s); }
        b.Succs.Clear();

        // (null first, once: it takes the fallback, whose dispatch throws; then the exact tests need only the header's type id)
        var nullTest = new Node { Op = Opc.Cmp, Kind = VK.I32, SType = StackType.Int32, Sub = (byte)CmpOp.Ne, A = [recv, new Node { Op = Opc.LdNull, Kind = VK.Ref, SType = StackType.ObjRef, Block = b, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl }], Block = b, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl };
        b.Code.Add(nullTest.A[1]); b.Code.Add(nullTest);
        b.Code.Add(new Node { Op = Opc.BrIf, Kind = VK.Void, A = [nullTest], Block = b, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
        var tests = new List<Block>();
        for (int i = 0; i < n; i++) tests.Add(NewBlock(body, b));
        var direct = new List<Block>();
        var fall = NewBlock(body, b);
        Link(b, tests[0]); Link(b, fall);
        var phiIn = new List<Node>();
        for (int i = 0; i < n; i++)
        {
            var t = tests[i];
            var cond = new Node { Op = Opc.TypeIs, Kind = VK.I32, SType = StackType.Int32, A = [recv], X = targets[i].Type, I = 1, Block = t, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl };
            t.Code.Add(cond);
            var d = NewBlock(body, b);
            direct.Add(d);
            var dc = new Node
            {
                Op = Opc.Call, Kind = call.Kind, SType = call.SType, Type = call.Type, A = (Node[])call.A.Clone(), X = targets[i].Impl, Sub = (byte)CallKind.Direct,
                NonNullThis = true, Block = d, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl,
            };
            d.Code.Add(dc);
            if (hasResult) phiIn.Add(dc);
            d.Code.Add(new Node { Op = Opc.Br, Kind = VK.Void, Block = d, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
            var next = i + 1 < n ? tests[i + 1] : fall;
            t.Code.Add(new Node { Op = Opc.BrIf, Kind = VK.Void, A = [cond], Block = t, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
            Link(t, d); Link(t, next);
            Link(d, join);
        }
        // the call as it was: the last case
        Tested.AddOrUpdate(call, targets.Select(t => t.Type).ToArray());
        call.Block = fall;
        fall.Code.Add(call);
        if (hasResult) phiIn.Add(call);
        fall.Code.Add(new Node { Op = Opc.Br, Kind = VK.Void, Block = fall, Id = body.NextId(), ILOffset = call.ILOffset, Inl = call.Inl });
        Link(fall, join);

        if (hasResult)
        {
            // (the join's preds are the direct blocks in order, then the fallback: Link added them so)
            var phi = new Node { Op = Opc.Phi, Kind = call.Kind, SType = call.SType, Type = call.Type, A = phiIn.ToArray(), Block = join, Id = body.NextId(), ILOffset = call.ILOffset };
            join.Phis.Add(phi);
            // every use of the call's value is the phi's now (the call in the fallback keeps its own, as the phi's input)
            foreach (var blk in body.Blocks)
            {
                foreach (var x in blk.Phis) Replace(x, call, phi, phiIn);
                foreach (var x in blk.Code) Replace(x, call, phi, phiIn);
            }
        }
        // (the new blocks, in order after b: tests, directs, the fallback, the join)
        int at = body.Blocks.IndexOf(b) + 1;
        foreach (var x in tests.Concat(direct).Append(fall).Append(join)) { body.Blocks.Remove(x); body.Blocks.Insert(at++, x); }
        return join;
    }

    static void Replace(Node x, Node from, Node to, List<Node> keep)
    {
        if (ReferenceEquals(x, to)) return;
        for (int i = 0; i < x.A.Length; i++) if (x.A[i] == from) x.A[i] = to;
    }

    static Block NewBlock(Body body, Block like)
    {
        var nb = new Block { Region = like.Region, ILStart = like.ILStart };
        body.Blocks.Add(nb);
        like.Region.Blocks.Add(nb);
        return nb;
    }

    static void Link(Block from, Block to) { from.Succs.Add(to); to.Preds.Add(from); }

    static void Renumber(Body body) { for (int i = 0; i < body.Blocks.Count; i++) body.Blocks[i].Id = i; }
}
