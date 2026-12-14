#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Memory;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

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
/// stays a call gains the stub's call, but grows the code).
/// </summary>
static class GuardedDevirt
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_GUARDED_DEVIRT_TRACE") == "1";
    public const int MaxTargets = 4;
    const int MaxSitesPerBody = 16;

    public static int Sites, Merged;
    /// <summary>Rewrites the body's guarded sites; gives the classes tested before each call that is the last case, by the call's id (the node
    /// itself: a copy of it made later has an id of its own, no entry, and is the stub's call), or null when there is none.</summary>
    public static Dictionary<int, TypeDesc[]>? Run(FBody body, ProgramSolution? sol)
    {
        if (sol == null || !sol.Covers(body.Method)) return null;
        Dictionary<int, TypeDesc[]>? tested = null;
        int done = 0;
        // (the blocks in a loop of this body: a site there is guarded; elsewhere only where a second call merges in)
        var inLoop = LoopBlocks(body);
        // (the blocks as they were, and the tail of each block that was split: it may hold more sites)
        var work = new Queue<FBlock>(body.Blocks);
        while (work.Count > 0 && done < MaxSitesPerBody)
        {
            var b = work.Dequeue();
            if (InFilter(b.Region)) continue;
            for (int k = 0; k < b.Code.Count; k++)
            {
                var n = b.Code[k];
                if (n.Op != Opc.Call || n.IsTerminator || (CallKind)n.Sub == CallKind.Direct || n.ArgCount == 0 || n.A[0].Kind != VK.Ref) continue;
                if (!Eligible(n)) continue;
                if (sol.GuardTargets(body.Method, n, MaxTargets) is not { Count: > 0 } targets) continue;
                if (!targets.All(t => Usable(t.Type, t.Impl))) continue;
                int kb = FindPartner(body, sol, b, k, n, targets);
                if (kb < 0 && !inLoop.Contains(b) && !(targets.Count == 1 && ReadonlyStatic(n.A[0]))) continue;
                var join = Rewrite(body, sol, b, k, kb, targets, tested ??= new());
                if (inLoop.Contains(b)) inLoop.Add(join);
                done++;
                System.Threading.Interlocked.Increment(ref Sites); // (statistics: sums, whatever the order)
                if (kb >= 0) System.Threading.Interlocked.Increment(ref Merged);
                if (s_trace) Console.Error.WriteLine($"guarded devirt: {body.Method}: {n.X}{(kb >= 0 ? " and a second call on the same receiver" : "")} over {string.Join(", ", targets.Select(t => t.Type))}");
                work.Enqueue(join);
                break;
            }
        }
        if (done > 0) { Renumber(body); body.Edited(); }
        return tested;
    }

    /// <summary>The blocks on a cycle (a loop's body): the strongly connected components of more than one block, or of one that jumps to itself (Tarjan, iterative).</summary>
    static HashSet<FBlock> LoopBlocks(FBody body)
    {
        var res = new HashSet<FBlock>();
        var index = new Dictionary<FBlock, int>(); var low = new Dictionary<FBlock, int>();
        var onStack = new HashSet<FBlock>(); var stack = new Stack<FBlock>();
        int next = 0;
        foreach (var root in body.Blocks)
        {
            if (index.ContainsKey(root)) continue;
            var work = new Stack<(FBlock b, int i)>();
            work.Push((root, 0));
            index[root] = low[root] = next++; stack.Push(root); onStack.Add(root);
            while (work.Count > 0)
            {
                var (b, i) = work.Pop();
                if (i < b.Succs.Count)
                {
                    work.Push((b, i + 1));
                    var w = b.Succs[i];
                    if (!index.ContainsKey(w)) { index[w] = low[w] = next++; stack.Push(w); onStack.Add(w); work.Push((w, 0)); }
                    else if (onStack.Contains(w)) low[b] = Math.Min(low[b], index[w]);
                }
                else
                {
                    if (low[b] == index[b])
                    {
                        var comp = new List<FBlock>();
                        FBlock x;
                        do { x = stack.Pop(); onStack.Remove(x); comp.Add(x); } while (x != b);
                        if (comp.Count > 1 || b.Succs.Contains(b)) foreach (var c in comp) res.Add(c);
                    }
                    if (work.Count > 0) { var parent = work.Peek().b; low[parent] = Math.Min(low[parent], low[b]); }
                }
            }
        }
        return res;
    }

    /// <summary>The receiver is a static readonly field's object (EqualityComparer&lt;T&gt;.Default's comparer, made at compile
    /// time), or a static readonly auto-property's: a call on it over one class is guarded wherever it is, not only in a loop, since its class's method is as small
    /// as the call and goes in (RyuJIT devirtualizes such a call outright).</summary>
    static bool ReadonlyStatic(FNode r) => (r.Op == Opc.LdSFld && r.X is FieldDesc { IsInitOnly: true, IsThreadStatic: false }
        // (or a static property's getter of no arguments, which the inliner makes that load: EqualityComparer<T>.Default)
        || r.Op == Opc.Call && (CallKind)r.Sub == CallKind.Direct && r.ArgCount == 0 && r.X is MethodDesc { Signature.IsStatic: true } g && ReadsReadonlyStatic(g));

    /// <summary>A static getter whose whole body is <c>ldsfld</c> of a static readonly field and <c>ret</c> (an auto-property with
    /// an initializer). Not a lazy getter such as Console.Out's: a guard there costs code outside loops for nothing.</summary>
    static bool ReadsReadonlyStatic(MethodDesc g)
    {
        if (!g.GetName().StartsWith("get_", StringComparison.Ordinal) || g.GetTypicalMethodDefinition() is not Internal.TypeSystem.Ecma.EcmaMethod em) return false;
        if (Internal.IL.EcmaMethodIL.Create(em) is not { } il) return false;
        var b = il.GetILBytes();
        if (b.Length != 6 || b[0] != 0x7E || b[5] != 0x2A) return false;
        return il.GetObject(b[1] | b[2] << 8 | b[3] << 16 | b[4] << 24) is FieldDesc { IsInitOnly: true, IsThreadStatic: false };
    }

    static bool InFilter(FRegion r)
    {
        for (; !r.IsNull; r = r.Parent) if (r.Kind == RegionKind.Filter) return true;
        return false;
    }

    /// <summary>A call whose result and arguments the rewrite can copy: nothing or a number back, no struct in.</summary>
    static bool Eligible(FNode n)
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

    /// <summary>The arm merge: a second virtual call in the same block, on the same receiver (the same node, or the same element of
    /// the same array that the first call cannot write), over only the first call's classes, with only plain value operations
    /// between the two. Returns the index of the second call in `b`, or -1. The code from the first call to the second is then
    /// copied into each arm of the one chain, both calls direct there, and kept as it was in the last case; a value of it that the
    /// code after uses is a phi at the join (RyuJIT's guarded devirtualization chains the same way: the class is known after the
    /// first test, so the second needs none).</summary>
    static int FindPartner(FBody body, ProgramSolution sol, FBlock b, int k, FNode a, IReadOnlyList<(TypeDesc Type, MethodDesc Impl)> targets)
    {
        var recv = a.A[0];
        // (the slots of locals written from where the first receiver was made up to the second call: a read of one before and after is not the same value)
        var stored = new HashSet<long>();
        int from = b.Code.IndexOf(recv); if (from < 0) from = k;
        for (int j = from; j < k; j++) if (b.Code[j].Op == Opc.VarSt) stored.Add(b.Code[j].I);
        for (int j = k + 1; j < b.Code.Count && j - k <= MaxBetween; j++)
        {
            var x = b.Code[j];
            if (x.Op == Opc.Call && x.ArgCount > 0 && (CallKind)x.Sub != CallKind.Direct && x.A[0].Kind == VK.Ref && Eligible(x) && x.X is MethodDesc mb)
            {
                if (!SameReceiver(body, sol, a, recv, x.A[0], stored)) { if (s_trace) Console.Error.WriteLine("  no partner: receiver differs " + x.A[0].Op + " " + recv.Op); return -1; }
                // (every class of the first call answers the second slot with a method the inliner will take)
                foreach (var (t, _) in targets)
                    if (sol.GuardImpl(t, mb) is not { } impl || !Usable(t, impl)) { if (s_trace) Console.Error.WriteLine("  no partner: impl not usable"); return -1; }
                return j;
            }
            // (between the two: operations that read and compute, nothing that writes, throws, or calls)
            if (x.Op == Opc.VarSt && x.ArgCount == 1 && x.A[0].Kind != VK.Struct) { stored.Add(x.I); continue; }
            if (x.IsTerminator || x.Op is not (Opc.Const or Opc.Arg or Opc.Bin or Opc.Un or Opc.Cmp or Opc.Conv or Opc.Select or Opc.LdNull or Opc.LdLen or Opc.LdElem or Opc.LdFld or Opc.VarLd) || x.Volatile || x.Ovf || x.Kind == VK.Struct)
                { if (s_trace) Console.Error.WriteLine("  no partner: between " + x.Op); return -1; }
        }
        return -1;
    }
    const int MaxBetween = 12;

    /// <summary>The same value: one node, or reads of one local (not written between), the same constant or argument.</summary>
    static bool SameValue(FNode x, FNode y, HashSet<long> stored) =>
        x == y
        || x.Op == Opc.VarLd && y.Op == Opc.VarLd && x.I == y.I && x.Kind == y.Kind && x.Kind != VK.Struct && !stored.Contains(x.I)
        || x.Op == Opc.Const && y.Op == Opc.Const && x.I == y.I && x.D.Equals(y.D) && x.Kind == y.Kind
        || x.Op == Opc.Arg && y.Op == Opc.Arg && x.I == y.I && x.Kind == y.Kind;

    static bool SameReceiver(FBody body, ProgramSolution sol, FNode call, FNode r1, FNode r2, HashSet<long> stored)
    {
        if (SameValue(r1, r2, stored)) return true;
        // (two loads of one element, the array and the index the same values, and nothing the first call runs writes elements of its type)
        if (r1.Op != Opc.LdElem || r2.Op != Opc.LdElem || r1.ArgCount != 2 || r2.ArgCount != 2 || r1.Kind != VK.Ref || r2.Kind != VK.Ref) return false;
        if (!SameValue(r1.A[0], r2.A[0], stored) || !SameValue(r1.A[1], r2.A[1], stored)) return false;
        if (r1.A[0].Type is not ArrayType at) return false;
        var pb = ProgramBorrows.Of(sol);
        var eff = pb.CallEffects(call, true, body.Method);
        return !pb.Aliases([MemKey.Elem(at.ElementType)]).Hits(eff);
    }


    static FNode Copy(FBody body, FNode x, FBlock into)
    {
        var c = body.Make(x.Op, x.Kind, into, x.A.ToArray(), x.ILOffset, x.Inl, x.SType, x.Type, x.X);
        c.I = x.I; c.D = x.D; c.Sub = x.Sub; c.Ovf = x.Ovf; c.Unsigned = x.Unsigned; c.Small = x.Small; c.Volatile = x.Volatile; c.NonNullThis = x.NonNullThis;
        return c;
    }

    /// <summary>b's code from k (the call) to kb (its partner, -1: none) goes into each arm with direct calls, and stays as it was as the last case.</summary>
    static FBlock Rewrite(FBody body, ProgramSolution sol, FBlock b, int k, int kb, IReadOnlyList<(TypeDesc Type, MethodDesc Impl)> targets, Dictionary<int, TypeDesc[]> tested)
    {
        var call = b.Code[k];
        var recv = call.A[0];
        int last = kb >= 0 ? kb : k;
        FNode? second = kb >= 0 ? b.Code[kb] : null;
        FNode? recv2 = second?.A[0];
        int n = targets.Count;
        // the segment: the calls and what lies between them; it stays, whole, in the last case; the tail moves to the join
        var join = NewBlock(body, b);
        var seg = b.Code.GetRange(k, last - k + 1);
        var tail = b.Code.GetRange(last + 1, b.Code.Count - last - 1);
        b.Code.RemoveRange(k, b.Code.Count - k);
        foreach (var x in tail) { x.Block = join; join.Code.Add(x); }
        foreach (var s in b.Succs) { for (int i = 0; i < s.Preds.Count; i++) if (s.Preds[i] == b) s.Preds.Set(i, join); join.Succs.Add(s); }
        b.Succs.Clear();

        // (null first, once: it takes the fallback, whose dispatch throws; then the exact tests need only the header's type id)
        var ldNull = body.Make(Opc.LdNull, VK.Ref, b, default, call.ILOffset, call.Inl, StackType.ObjRef);
        var nullTest = body.Make(Opc.Cmp, VK.I32, b, [recv, ldNull], call.ILOffset, call.Inl, StackType.Int32);
        nullTest.Sub = (byte)CmpOp.Ne;
        b.Code.Add(ldNull); b.Code.Add(nullTest);
        b.Code.Add(body.Make(Opc.BrIf, VK.Void, b, [nullTest], call.ILOffset, call.Inl));
        var tests = new List<FBlock>();
        for (int i = 0; i < n; i++) tests.Add(NewBlock(body, b));
        var direct = new List<FBlock>();
        var fall = NewBlock(body, b);
        Link(b, tests[0]); Link(b, fall);
        // (the value of each segment node that has one, per arm: its phi's inputs)
        var armValues = new Dictionary<FNode, List<FNode>>();
        foreach (var x in seg) if (x.HasValue) armValues[x] = new List<FNode>();
        var segSet = new HashSet<FNode>(seg);
        for (int i = 0; i < n; i++)
        {
            var t = tests[i];
            var cond = body.Make(Opc.TypeIs, VK.I32, t, [recv], call.ILOffset, call.Inl, StackType.Int32, x: targets[i].Type);
            cond.I = 1;
            t.Code.Add(cond);
            var d = NewBlock(body, b);
            direct.Add(d);
            // the arm: the segment copied, the receiver's class known: both calls direct
            var map = new Dictionary<FNode, FNode>();
            foreach (var x in seg)
            {
                if (recv2 is { } r2 && x == r2 && r2 != recv) { map[x] = recv; armValues[x].Add(recv); continue; }
                var c = Copy(body, x, d);
                for (int j = 0; j < c.ArgCount; j++) if (map.TryGetValue(c.A[j], out var m)) c.A.Set(j, m);
                if (x == call) { c.X = targets[i].Impl; c.Sub = (byte)CallKind.Direct; c.NonNullThis = true; }
                else if (second is { } s2 && x == s2) { c.X = sol.GuardImpl(targets[i].Type, (MethodDesc)s2.X!)!; c.Sub = (byte)CallKind.Direct; c.NonNullThis = true; }
                map[x] = c;
                d.Code.Add(c);
                if (x.HasValue) armValues[x].Add(c);
            }
            d.Code.Add(body.Make(Opc.Br, VK.Void, d, default, call.ILOffset, call.Inl));
            var next = i + 1 < n ? tests[i + 1] : fall;
            t.Code.Add(body.Make(Opc.BrIf, VK.Void, t, [cond], call.ILOffset, call.Inl));
            Link(t, d); Link(t, next);
            Link(d, join);
        }
        // the segment as it was: the last case
        var testedTypes = targets.Select(t => t.Type).ToArray();
        tested[call.Id] = testedTypes;
        if (second is { } sec) tested[sec.Id] = testedTypes;
        foreach (var x in seg) { x.Block = fall; fall.Code.Add(x); }
        fall.Code.Add(body.Make(Opc.Br, VK.Void, fall, default, call.ILOffset, call.Inl));
        Link(fall, join);

        // a value of the segment that the code outside uses is a phi at the join: the arms' copies, then the original
        // (the join's preds are the arms in order, then the fallback: Link added them so)
        var phis = new Dictionary<FNode, FNode>();
        foreach (var x in seg)
        {
            if (!x.HasValue || !UsedOutside(body, x, segSet)) continue;
            var ins = armValues[x].Append(x).ToArray();
            var phi = body.Make(Opc.Phi, x.Kind, join, ins, x.ILOffset, st: x.SType, type: x.Type);
            join.Phis.Add(phi);
            phis[x] = phi;
        }
        if (phis.Count > 0)
        {
            var phiSet = new HashSet<FNode>(phis.Values);
            var armSet = new HashSet<FBlock>(direct) { fall };
            foreach (var blk in body.Blocks)
            {
                if (armSet.Contains(blk)) continue;
                foreach (var x in blk.Phis) if (!phiSet.Contains(x)) Rewire(x, phis);
                foreach (var x in blk.Code) Rewire(x, phis);
            }
        }
        // (the new blocks, in order after b: tests, directs, the fallback, the join)
        int at = body.Blocks.IndexOf(b) + 1;
        foreach (var x in tests.Concat(direct).Append(fall).Append(join)) { body.Blocks.Remove(x); body.Blocks.Insert(at++, x); }
        return join;
    }

    /// <summary>A node of the segment is used by something that is not in the segment (the phis, the code after, other blocks).</summary>
    static bool UsedOutside(FBody body, FNode v, HashSet<FNode> seg)
    {
        foreach (var blk in body.Blocks)
        {
            foreach (var x in blk.Phis) if (x.A.IndexOf(v) >= 0) return true;
            foreach (var x in blk.Code) if (!seg.Contains(x) && x.A.IndexOf(v) >= 0 && !IsArmNode(x, v)) return true;
        }
        return false;
    }

    // (the arms' copies refer to copies, not to the original; the new test blocks to the receiver only)
    static bool IsArmNode(FNode x, FNode v) => false;

    static void Rewire(FNode x, Dictionary<FNode, FNode> phis)
    {
        for (int i = 0; i < x.ArgCount; i++) if (phis.TryGetValue(x.A[i], out var p) && x != p) x.A.Set(i, p);
    }

    static FBlock NewBlock(FBody body, FBlock like)
    {
        var nb = body.NewBlock(0, like.ILStart, like.Region);
        body.Blocks.Add(nb);
        like.Region.Blocks.Add(nb);
        return nb;
    }

    static void Link(FBlock from, FBlock to) { from.Succs.Add(to); to.Preds.Add(from); }

    static void Renumber(FBody body) { for (int i = 0; i < body.Blocks.Count; i++) { var bi = body.Blocks[i]; bi.Id = i; } }
}
