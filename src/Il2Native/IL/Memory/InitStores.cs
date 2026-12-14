#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

/// <summary>Stores whose old value is known null (StoreKind.Init): the store needs no
/// load and no release of the old value. A store <c>o.f = v</c> qualifies when o is an object this code made and has
/// not let out of its hands, and nothing has written o.f yet on any path to the store:
/// <list type="bullet">
/// <item>o is a <c>newobj</c> of this body whose constructor keeps <c>this</c> in (stores it nowhere, passes it to
///   nothing but the constructors it hands over to, captures it nowhere): o.f is null after it unless that constructor
///   (or one it hands over to) writes f;</item>
/// <item>o is <c>this</c> of a class's instance constructor: at entry its fields are null, except those that a
///   constructor handing over to this one (<c>: this(...)</c>, a derived class's <c>: base(...)</c>) may write first.
///   A class's constructor runs on an object only through <c>newobj</c> or from another constructor on its own
///   <c>this</c> (ECMA-335 III.1.8.1.4, what every compiler emits); a constructor called on some other object is seen
///   and turns the rule off for that constructor.</item>
/// </list>
/// Along the body, forward over normal and finally-end edges (a handler starts knowing nothing): a store to o.f or an
/// address of o.f marks f written; any use of o other than as the base of a field access, a comparison, a branch or a
/// count lets it out (it is no longer tracked); a use as a phi input lets it out everywhere. A value type's
/// constructor runs on existing storage (<c>s = new S(...)</c> on a local), so it is never fresh.</summary>
public static class InitStores
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_INIT_TRACE") == "1";

    /// <summary>Init stores found (all plans of the process), for IL2NATIVE_PLAN_STATS.</summary>
    public static int Found, Skipped;

    /// <summary>The most block-object pairs a body's analysis tracks (blocks times objects stored into).</summary>
    const long Budget = 20_000;
    const int MaxPasses = 40;

    /// <summary>A constructor's effect on <c>this</c>: whether it keeps it in, and the fields (typical definitions) it may
    /// write on it, with those of the constructors it hands over to.</summary>
    sealed record CtorEffect(bool Keeps, HashSet<FieldDesc> Writes);

    /// <summary>The constructors' effects and entry states. The solution's own memo is filled on first use until the freeze
    /// stage (FreezeForJobs) completes it over every class constructor of the solution and freezes it; from then on it is only
    /// read (by any thread, no lock), and what a caller asks beyond it goes into a memo of the caller's own over it (Asking).
    /// An answer does not depend on the order of the asks: a constructor met again while it is being decided (a ring) is
    /// unknown, and unknown makes every constructor that depends on it unknown, whichever of them was asked first.</summary>
    sealed class Memo
    {
        public readonly Dictionary<MethodDesc, CtorEffect?> Effects = new();
        /// <summary>Fields a constructor's object may have written at its entry (null: any).</summary>
        public readonly Dictionary<MethodDesc, HashSet<FieldDesc>?> Before = new();
        public Dictionary<MethodDesc, List<MethodDesc>>? CtorCallers;
        /// <summary>The frozen memo this one adds to (null: this is the solution's own).</summary>
        public Memo? Shared;
        public bool Frozen;

        public bool TryEffect(MethodDesc c, out CtorEffect? r) => Shared != null && Shared.Effects.TryGetValue(c, out r) || Effects.TryGetValue(c, out r);
        public bool TryBefore(MethodDesc c, out HashSet<FieldDesc>? r) => Shared != null && Shared.Before.TryGetValue(c, out r) || Before.TryGetValue(c, out r);
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProgramSolution, Memo> s_memo = new();

    static Memo MemoOf(ProgramSolution sol)
    {
        if (s_memo.TryGetValue(sol, out var m)) return m;
        lock (s_memo) return s_memo.GetValue(sol, _ => new Memo());
    }

    /// <summary>A memo to ask through, and whether it must be locked: the solution's own until it is frozen, then one of the
    /// caller's own over it.</summary>
    static Memo Asking(ProgramSolution sol)
    {
        var m = MemoOf(sol);
        if (m.Frozen) return new Memo { Shared = m, CtorCallers = m.CtorCallers };
        JobLayer.AssertShared("the constructors' effects before their freeze (InitStores.FreezeForJobs)");
        return m;
    }

    /// <summary>The freeze stage (ProgramSolution.FreezeForJobs): every class constructor's effect and entry state decided
    /// now, in the solution's method order, so that a lowering job only reads them.</summary>
    internal static void FreezeForJobs(ProgramSolution sol)
    {
        var memo = MemoOf(sol);
        lock (memo)
        {
            if (memo.Frozen) return;
            foreach (var m in sol.Methods.Items)
                if (IsClassCtor(m)) { Effect(sol, m, memo); Before(sol, m, memo); }
            CtorCallersOf(sol, memo);
            memo.Frozen = true;
        }
    }

    static FieldDesc Key(FieldDesc f) => f.GetTypicalFieldDefinition();

    static bool IsClassCtor(MethodDesc m) => m.IsConstructor && !m.Signature.IsStatic && m.OwningType is DefType { IsValueType: false } t
        && !t.IsString && !t.IsDelegate && m.OwningType is not ArrayType;

    /// <summary>The stores of the body whose old value is known null.</summary>
    public static HashSet<FNode> Find(PlanContext ctx)
    {
        var r = new HashSet<FNode>();
        var body = ctx.Body;
        var memo = Asking(ctx.Solution);
        if (memo.Shared != null) Analyze(ctx, body, memo, r);
        else lock (memo) Analyze(ctx, body, memo, r);
        System.Threading.Interlocked.Add(ref Found, r.Count);
        return r;
    }

    /// <summary>The forward analysis: per block, each tracked object and the fields written on it so far.</summary>
    static void Analyze(PlanContext ctx, FBody body, Memo memo, HashSet<FNode> result)
    {
        // (the objects to track: fresh newobjs, and this in a class's constructor; not those that flow into a phi)
        var inPhi = new HashSet<FNode>();
        foreach (var b in body.Blocks) foreach (var p in b.Phis) foreach (var a in p.A) inPhi.Add(a);
        // (only objects some store is into: the others need no state)
        var stored = new HashSet<FNode>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.StFld && n.A[0].Op is Opc.NewObj or Opc.Arg && !inPhi.Contains(n.A[0])) stored.Add(n.A[0]);
        FNode? self = null;
        HashSet<FieldDesc>? selfBefore = null;
        if (IsClassCtor(ctx.Method) && body.Args.FirstOrNull(a => a.I == 0) is { } a0 && stored.Contains(a0)
            && Before(ctx.Solution, ctx.Method, memo) is { } before)
        { self = a0; selfBefore = before; }
        stored.RemoveWhere(n => n.Op == Opc.Arg);
        if (self == null && stored.Count == 0) return;
        // (compile time: the states are per block and per object; a body past the budget keeps its stores Plain)
        if ((long)body.Blocks.Count * (stored.Count + (self != null ? 1 : 0)) > Budget) { System.Threading.Interlocked.Increment(ref Skipped); return; }

        var ends = Ownership.FinallyEnds(body);
        var succs = new Dictionary<FBlock, List<FBlock>>();
        var preds = body.Blocks.ToDictionary(b => b, _ => new List<FBlock>());
        foreach (var b in body.Blocks)
        {
            var s = b.Succs.Concat(ends.GetValueOrDefault(b) ?? []).Distinct().ToList();
            succs[b] = s;
            foreach (var t in s) preds[t].Add(b);
        }
        var outs = new Dictionary<FBlock, Dictionary<FNode, HashSet<FieldDesc>>>();
        var entry = body.Blocks[0];
        // (reverse post-order from the entry, then the blocks no edge reaches (handlers) the same way: a pass sees a
        // block's forward predecessors first, so the passes are about the loops' depth, not the body's length)
        var order = new List<FBlock>();
        var seenB = new HashSet<FBlock>();
        void Visit(FBlock x)
        {
            var stack = new Stack<(FBlock, int)>();
            if (!seenB.Add(x)) return;
            stack.Push((x, 0));
            var post = new List<FBlock>();
            while (stack.Count > 0)
            {
                var (y, i) = stack.Pop();
                if (i < succs[y].Count)
                {
                    stack.Push((y, i + 1));
                    var t = succs[y][i];
                    if (seenB.Add(t)) stack.Push((t, 0));
                }
                else post.Add(y);
            }
            post.Reverse();
            order.AddRange(post);
        }
        Visit(entry);
        foreach (var b in body.Blocks) Visit(b);
        // (iterate to a fixed point: the states only lose objects and gain fields)
        int passes = 0;
        for (bool changed = true; changed;)
        {
            changed = false;
            // (a fixed point that needs more passes than this is not waited for: the stores stay Plain)
            if (++passes > MaxPasses) { System.Threading.Interlocked.Increment(ref Skipped); if (s_trace) Console.Error.WriteLine($"init stores: {body.Method}: {body.Blocks.Count} blocks, no fixed point in {MaxPasses} passes"); return; }
            foreach (var b in order)
            {
                var st = In(b, entry, preds[b], outs, self, selfBefore);
                Transfer(ctx, b, st, memo, stored, null);
                if (!outs.TryGetValue(b, out var old) || !Same(old, st)) { outs[b] = st; changed = true; }
            }
        }
        foreach (var b in order)
        {
            var st = In(b, entry, preds[b], outs, self, selfBefore);
            Transfer(ctx, b, st, memo, stored, result);
        }
    }

    static Dictionary<FNode, HashSet<FieldDesc>> In(FBlock b, FBlock entry, List<FBlock> preds, Dictionary<FBlock, Dictionary<FNode, HashSet<FieldDesc>>> outs, FNode? self, HashSet<FieldDesc>? selfBefore)
    {
        var st = new Dictionary<FNode, HashSet<FieldDesc>>();
        if (b == entry)
        {
            // (the entry has no predecessors: SSA's entry block is not a loop header)
            if (self is { } sf && preds.Count == 0) st[sf] = new HashSet<FieldDesc>(selfBefore!);
            return st;
        }
        // (a block no edge reaches, a handler's or a filter's entry: nothing known)
        bool first = true;
        foreach (var p in preds)
        {
            if (!outs.TryGetValue(p, out var o)) continue; // (not reached yet: optimistic, revisited)
            if (first) { foreach (var (k, v) in o) st[k] = new HashSet<FieldDesc>(v); first = false; continue; }
            foreach (var k in st.Keys.ToList())
            {
                if (!o.TryGetValue(k, out var w)) st.Remove(k);
                else st[k].UnionWith(w);
            }
        }
        return st;
    }

    static bool Same(Dictionary<FNode, HashSet<FieldDesc>> a, Dictionary<FNode, HashSet<FieldDesc>> b)
    {
        if (a.Count != b.Count) return false;
        foreach (var (k, v) in a) if (!b.TryGetValue(k, out var w) || !v.SetEquals(w)) return false;
        return true;
    }

    static void Transfer(PlanContext ctx, FBlock b, Dictionary<FNode, HashSet<FieldDesc>> st, Memo memo, HashSet<FNode> stored, HashSet<FNode>? result)
    {
        foreach (var n in b.Code)
        {
            for (int j = 0; j < n.ArgCount; j++)
            {
                var o = n.A[j];
                if (!st.TryGetValue(o, out var w)) continue;
                switch (n.Op)
                {
                    case Opc.StFld when j == 0:
                    {
                        var f = Key((FieldDesc)n.X!);
                        if (!w.Contains(f) && n.A[1] != o) result?.Add(n);
                        w.Add(f);
                        continue;
                    }
                    case Opc.LdFldA when j == 0:
                        w.Add(Key((FieldDesc)n.X!));
                        continue;
                    case Opc.LdFld when j == 0:
                    case Opc.Cmp or Opc.BrIf or Opc.Retain or Opc.Release:
                        continue;
                    case Opc.Call when j == 0 && n.Sub == (byte)CallKind.Direct && n.X is MethodDesc c && IsClassCtor(c)
                        && ctx.Method.IsConstructor && o.Op == Opc.Arg && Effect(ctx.Solution, c, memo) is { Keeps: true } e:
                        // (this constructor hands over to another one on its own object: what that one writes)
                        w.UnionWith(e.Writes);
                        continue;
                }
                st.Remove(o);
            }
            if (n.Op == Opc.NewObj && n.Kind == VK.Ref && n.X is MethodDesc ctor && stored.Contains(n) && IsClassCtor(ctor)
                && Effect(ctx.Solution, ctor, memo) is { Keeps: true } ef)
                st[n] = new HashSet<FieldDesc>(ef.Writes);
        }
    }

    /// <summary>The class constructor keeps <c>this</c> in: it stores it nowhere and passes it only to the constructors
    /// it hands over to (FrameObjects' rule too).</summary>
    public static bool KeepsThis(ProgramSolution sol, MethodDesc ctor)
    {
        if (!IsClassCtor(ctor)) return false;
        var memo = Asking(sol);
        if (memo.Shared != null) return Effect(sol, ctor, memo) is { Keeps: true };
        lock (memo) return Effect(sol, ctor, memo) is { Keeps: true };
    }

    /// <summary>The class constructor keeps <c>this</c> in and writes no counted field on it (nor do the constructors it
    /// hands over to): an object it makes holds no reference (Groups.cs's isolated values).</summary>
    public static bool MakesEmpty(ProgramSolution sol, MethodDesc ctor)
    {
        if (!IsClassCtor(ctor)) return false;
        var memo = Asking(sol);
        CtorEffect? e;
        if (memo.Shared != null) e = Effect(sol, ctor, memo);
        else lock (memo) e = Effect(sol, ctor, memo);
        return e is { Keeps: true } && e.Writes.All(f => !MayCount(f.FieldType));
        // (the writes are typical definitions: a field of a generic parameter's type may be counted)
        static bool MayCount(TypeDesc t) => t.ContainsSignatureVariables(true) || Kinds.Counted(t);
    }

    /// <summary>What a class's constructor does to <c>this</c> (null: unknown, it may let it out or write anything).</summary>
    static CtorEffect? Effect(ProgramSolution sol, MethodDesc c, Memo memo)
    {
        if (memo.TryEffect(c, out var r)) return r;
        memo.Effects[c] = null; // (while deciding: a ring of constructors handing over runs forever)
        r = Compute(sol, c, memo);
        memo.Effects[c] = r;
        return r;
    }

    static CtorEffect? Compute(ProgramSolution sol, MethodDesc c, Memo memo)
    {
        if (!IsClassCtor(c)) return null;
        // (Object's constructor does nothing)
        if (c.OwningType.IsObject) return new CtorEffect(true, []);
        if (!sol.Covers(c) || sol.FlatBody(c) is not { } body) return null;
        if (SelfOf(body) is not { IsNull: false } self) return null;
        var writes = new HashSet<FieldDesc>();
        foreach (var b in body.Blocks)
        {
            foreach (var p in b.Phis) foreach (var a in p.A) if (a == self) return null;
            foreach (var n in b.Code)
                for (int j = 0, nc = n.ArgCount; j < nc; j++)
                {
                    if (n.Arg(j) != self) continue;
                    switch (n.Op)
                    {
                        case Opc.StFld when j == 0 && n.Arg(1) != self:
                        case Opc.LdFldA when j == 0:
                            writes.Add(Key((FieldDesc)n.X!));
                            continue;
                        case Opc.LdFld when j == 0:
                        case Opc.Cmp or Opc.BrIf or Opc.Retain or Opc.Release:
                            continue;
                        case Opc.Call when j == 0 && n.Sub == (byte)CallKind.Direct && n.X is MethodDesc t && IsClassCtor(t):
                            if (Effect(sol, t, memo) is not { Keeps: true } e) return null;
                            writes.UnionWith(e.Writes);
                            continue;
                    }
                    return null;
                }
        }
        return new CtorEffect(true, writes);
    }

    /// <summary>The fields of a constructor's object that may be written at its entry: by the constructors that hand
    /// over to it (all they write: before or after the call is not looked at) and what theirs may have, to a fixed
    /// point up the chain. Null (any) when some constructor calls it on an object other than its own.</summary>
    static HashSet<FieldDesc>? Before(ProgramSolution sol, MethodDesc c, Memo memo)
    {
        if (memo.TryBefore(c, out var r)) return r;
        memo.Before[c] = null;
        r = ComputeBefore(sol, c, memo);
        memo.Before[c] = r;
        return r;
    }

    static Dictionary<MethodDesc, List<MethodDesc>> CtorCallersOf(ProgramSolution sol, Memo memo)
    {
        if (memo.CtorCallers == null)
        {
            memo.CtorCallers = new();
            foreach (var m in sol.Methods.Items)
            {
                if (!m.IsConstructor || m.Signature.IsStatic || sol.Summary(m) is not { } s) continue;
                foreach (var t in s.Calls.Distinct())
                    if (t.IsConstructor && !t.Signature.IsStatic)
                    {
                        if (!memo.CtorCallers.TryGetValue(t, out var l)) memo.CtorCallers[t] = l = [];
                        l.Add(m);
                    }
            }
        }
        return memo.CtorCallers;
    }

    /// <summary>The body's argument 0 (the constructor's object), or none.</summary>
    static FNode SelfOf(FBody body)
    {
        foreach (var a in body.Args) if (a.I == 0) return a;
        return default;
    }

    static HashSet<FieldDesc>? ComputeBefore(ProgramSolution sol, MethodDesc c, Memo memo)
    {
        var r = new HashSet<FieldDesc>();
        foreach (var m in CtorCallersOf(sol, memo).GetValueOrDefault(c) ?? [])
        {
            // (a constructor that makes another object of the type with newobj is no caller on this object)
            if (sol.FlatBody(m) is not { } body) return null;
            var self = SelfOf(body);
            bool chains = false;
            foreach (var b in body.Blocks)
                foreach (var n in b.Code)
                    if (n.Op == Opc.Call && n.X is MethodDesc t && t == c)
                    {
                        if (self.IsNull || n.ArgCount == 0 || n.Arg(0) != self) return null;
                        chains = true;
                    }
            if (!chains) continue;
            if (Before(sol, m, memo) is not { } mb) return null;
            r.UnionWith(mb);
            foreach (var (f, _, _) in sol.Summary(m)!.FieldStores) r.Add(Key(f));
        }
        return r;
    }
}
