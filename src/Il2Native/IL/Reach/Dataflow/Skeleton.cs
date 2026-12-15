#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Internal.IL;
using Internal.TypeSystem;
using PL = Il2Native.IL.Lower.PhaseLog;
using RK = Il2Native.IL.Memory.MethodSummary.ReachKind;

// The kept raw body, its skeleton and the engine's evaluation of a method (docs/MIDDLE-END-PLAN.md ME-B.1, ME-B.2):
// - KeptBodies: each method imported once per compile with no facts (ProgramFacts.ImportRaw), kept for the whole compile and never
//   written after; every reader of a raw body takes it here (one that writes takes a copy, FBody.Thaw);
// - Skeleton: what a body's shape gives, made once from the raw body: each node's reach edges with its block (MethodSummary.ReachOf,
//   the function the summary of the specialised body calls too), and the full summary's reach lists for an evaluation that keeps all;
// - Evaluation: one constant propagation over the raw body under the engine's facts, and the skeleton filtered by the blocks it found
//   executable, with the site rules where the import directed by those facts would make a node something else (a folded call, a
//   devirtualized one, an idiom's helper, the format lowering). Each rule is the one function the specialised import follows too
//   (ImportFacts.Folds and Devirt, ConsoleIdiom.SiteRule, Importer.PlanFormat), so what the engine declares of a method is what its
//   specialised body asks for.
// il2native's code.
namespace Il2Native.IL.Reach.Dataflow;

/// <summary>A method's kept raw body: its IL (or why there is none), the import with no facts, and its skeleton, made once.</summary>
public sealed class KeptBody
{
    public readonly MethodDesc Method;
    public MethodIL? Il;
    /// <summary>The import with no facts (ProgramFacts.ImportRaw), flat and frozen: what the scan reads (the skeleton, the engine's
    /// evaluations, the facets) and the specialisation and PureCalls solve; null: no IL, a substitution, or the import failed (Error).</summary>
    public FBody? Flat;
    /// <summary>The method's IL is what .NET refuses (this reason): Il is the body that throws it (Lower/ThrowingBodies.cs).</summary>
    public string? Throws;
    public ExceptionDispatchInfo? Error;
    public bool ErrorBeforeImport, Substituted;
    Skeleton? _skeleton;
    public KeptBody(MethodDesc m) { Method = m; }

    /// <summary>The engine's last evaluation of the method (ME-S1): its constant propagation and the decisions it gave (Sccp.Facts), kept
    /// until the specialisation takes it (TakeLast). The engine evaluates a method again whenever a fact its evaluation read changes (a
    /// read cell descends, or a coarse question's answer changes: Engine.Changed), and its run ends only with nothing queued
    /// (Engine.Run), so at the fixed point this is the evaluation made under the final cells: the solve the specialisation would make
    /// under the same view (ProgramFacts.SpecialiseCells, the engine's Result). Written by the one worker processing the method's node
    /// (a node is in a batch once, batches one after the other); read after the run.</summary>
    KeptEvaluation? _last;
    internal void SetLast(Sccp sccp, ImportFacts? facts) => Volatile.Write(ref _last, new KeptEvaluation(sccp, facts));
    /// <summary>The last evaluation, taken (null after: its arrays are let go once the specialisation has read them); null: none (the
    /// engine never evaluated the method: no receiver yet, an intrinsic lowered where it is called).</summary>
    internal KeptEvaluation? TakeLast() => Interlocked.Exchange(ref _last, null);

    /// <summary>The skeleton of the raw body (made by the first evaluation that asks; thread-safe: one is kept).</summary>
    public Skeleton? SkeletonOf(IReachHost host)
    {
        if (Flat == null) return null;
        if (Volatile.Read(ref _skeleton) is { } s) return s;
        var made = new Skeleton(Flat, host);
        return Interlocked.CompareExchange(ref _skeleton, made, null) ?? made;
    }
}

/// <summary>An evaluation's constant propagation and its decisions for the import (KeptBody.SetLast).</summary>
public sealed class KeptEvaluation(Sccp sccp, ImportFacts? facts)
{
    public readonly Sccp Sccp = sccp;
    public readonly ImportFacts? Facts = facts;
}

/// <summary>The compile's kept raw bodies (R1: a method is imported raw once, and specialised once after the freeze). Thread-safe
/// get-or-import: the engine's evaluations (ME-B.4: on all cores) and the specialisation on all cores ask at once.</summary>
public sealed class KeptBodies
{
    readonly ConcurrentDictionary<MethodDesc, Lazy<KeptBody>> _bodies = new();
    int _raw, _specialised, _solves, _imports;
    /// <summary>The raw imports made (one per method asked for).</summary>
    public int RawImports => Volatile.Read(ref _raw);
    /// <summary>The specialisations made (the solver's load, and the inliner's callees: Lower/Phases.cs).</summary>
    public int Specialised => Volatile.Read(ref _specialised);
    internal void CountSpecialised() => Interlocked.Increment(ref _specialised);
    /// <summary>Of the specialisations, those that solved the raw body again (no evaluation of the engine's kept, ME-S1) and those that
    /// imported the IL a second time (the decisions change the body: ProgramFacts.Specialise).</summary>
    public int SpecialiseSolves => Volatile.Read(ref _solves);
    public int SpecialiseImports => Volatile.Read(ref _imports);
    internal void CountSolve() => Interlocked.Increment(ref _solves);
    internal void CountImport() => Interlocked.Increment(ref _imports);

    /// <summary>The engine's evaluations not taken by the specialisation (methods it marked that are not live) let go.</summary>
    public void DropEvaluations()
    {
        foreach (var (_, l) in _bodies) if (l.IsValueCreated) l.Value.TakeLast();
    }

    public KeptBody Get(MethodDesc m, Func<MethodDesc, KeptBody> import) =>
        _bodies.GetOrAdd(m, k => new Lazy<KeptBody>(() => { Interlocked.Increment(ref _raw); return import(k); })).Value;
}

/// <summary>What a raw body's shape gives, read by every evaluation of the method: each node's reach edges with its block, in node
/// order, and the full summary's reach lists (every block executable, no rule).</summary>
public sealed class Skeleton
{
    /// <summary>The kept raw body, flat and frozen.</summary>
    public readonly FBody Raw;
    internal readonly MethodSummary.ReachItem[] Items;
    internal readonly MethodSummary Full;
    /// <summary>The facets' own per-node lists of the body (ShapeFacet's), made once by the facet that keeps them here.</summary>
    internal object? Shape;

    public Skeleton(FBody raw, IReachHost host)
    {
        Raw = raw;
        var items = new List<MethodSummary.ReachItem>();
        foreach (var b in raw.Blocks)
            foreach (var n in b.Code) MethodSummary.ReachOf(b.Ix, n, raw.Method, host, items);
        Items = items.ToArray();
        Full = new MethodSummary(raw.Method);
        foreach (var it in Items) Full.ApplyReach(it);
        Full.FinishReach(raw.Method.Context);
    }
}

/// <summary>One evaluation of a method by the engine: the constant propagation over its kept raw body under the engine's facts, and
/// the skeleton's edges in the blocks it found executable, with the site rules applied. What MethodSource declares and contributes,
/// and what the facets read (Raw, Executable, CastRemoved).</summary>
public sealed class Evaluation
{
    public readonly MethodDesc Method;
    /// <summary>The kept raw body the evaluation solved (flat, frozen; the skeleton's).</summary>
    public readonly FBody Raw;
    public readonly Skeleton Skeleton;
    public readonly Sccp Sccp;
    /// <summary>The decisions the import directed by these facts would take (Sccp.Facts: the specialisation's own function).</summary>
    public readonly ImportFacts? Facts;
    /// <summary>The propagation's constant facts of the raw body (MethodSummary.FromConstants) and the reach edges of this evaluation.</summary>
    public readonly MethodSummary Summary;
    /// <summary>Each direct call's and constructor's arguments where it runs, of the body the facts would make (a devirtualized call's
    /// at its target, an idiom's helper's, the format lowering's Concat8 and holes), in node order.</summary>
    public readonly List<(MethodDesc Callee, Val[] Args)> Meets = [];
    /// <summary>The helpers a fact-guarded rule (the idioms, the format lowering) puts in place of a call, in node order.</summary>
    public readonly List<MethodDesc> Introduced = [];
    /// <summary>The targets a call the facts made direct calls (Devirt) that no call of the raw body makes itself: "call the facts introduced".</summary>
    public HashSet<MethodDesc>? FactCalls;
    /// <summary>The slots used: a dispatch that runs, on a receiver that is not Top (a Top receiver has no object yet), or a ldvirtftn.</summary>
    public readonly HashSet<MethodDesc> SlotUses = [];
    /// <summary>Each dispatch that runs, with its receiver (MethodSource.TopReceiverSlots): Arg the argument the receiver is, or -1 for any
    /// other receiver (a field's value, a call's: Top while no object of it is made, yet the specialised body keeps the dispatch).</summary>
    public readonly List<(MethodDesc Slot, int Arg, Val Receiver)> Dispatches = [];
    /// <summary>Each dispatch that runs, with its arguments (DispatchFacts), but the ones an idiom replaced.</summary>
    public readonly List<(MethodDesc Slot, Val[] Args)> Sites = [];
    public bool AllExecutable { get; private set; }

    Evaluation(MethodDesc m, Skeleton sk, Sccp sccp, ImportFacts? f, MethodSummary s) { Method = m; Raw = sk.Raw; Skeleton = sk; Sccp = sccp; Facts = f; Summary = s; }

    /// <summary>The raw body's block of this index runs under the evaluation's facts.</summary>
    public bool Executable(int block) => Sccp.Executable(block);
    public bool Executable(FBlock b) => Sccp.Executable(b);
    /// <summary>A cast or type test the facts prove (ImportFacts.Casts): the specialised import makes it its operand, no test.</summary>
    public bool CastRemoved(FNode n) => Facts != null && n.Op is Opc.CastClass or Opc.IsInst && n.ILOffset >= 0 && Facts.Casts.Contains(n.ILOffset);

    /// <summary>What the import directed by the facts makes of a node (None: the node as it is).</summary>
    enum Rule : byte { None, Folded, Helper, Format, Devirt }

    /// <summary>A dispatch whose receiver is Top has no receiver yet, so it cannot run yet: no slot use.</summary>
    static bool ReceiverTop(FNode n, Sccp sccp) => n.Op == Opc.Call && n.ArgCount > 0 && sccp.Operand(n, 0).State == Val.S.Top;

    internal static Evaluation Run(MethodDesc m, Skeleton sk, ProgramFacts pf, RoundFacts view)
    {
        var raw = sk.Raw;
        long ts = PL.Start();
        var sccp = Sccp.Solve(raw, pf);
        PL.End(PL.T.Sccp, ts);
        long tu = PL.Start();
        var s = MethodSummary.FromConstants(m, sccp);
        var f = Sccp.Facts(sccp);
        var ev = new Evaluation(m, sk, sccp, f, s);
        bool all = true;
        foreach (var b in raw.Blocks) if (!sccp.Executable(b)) { all = false; break; }
        ev.AllExecutable = all;
        // ---- pass 1: each call's rule, and the meets, the sites and the slot uses (needed whether or not the lists are shared)
        // (by node index; made at the first rule)
        (Rule Rule, object? X)[]? rules = null;
        var items = sk.Items;
        // (the GetType() calls the type-name idiom takes with the ToString after them: the specialised import removes them
        // (TypeNameIdiom.Apply), so they are no meets: met, Exception.GetType's object.GetType declared Type.FromId and
        // RuntimeType with its tables in every program whose exceptions have a default message; by node index)
        bool[]? takenGets = null;
        if (f != null && !pf.NoIdioms)
            for (int k = 0; k < items.Length; k++)
            {
                ref readonly var it = ref items[k];
                if (it.Kind != RK.Slot || !sccp.Executable(it.Block)) continue;
                var tn = raw.Node(it.Node);
                if (tn.Op == Opc.Call && tn.ILOffset >= 0 && f.Devirt.TryGetValue(tn.ILOffset, out var tdv) && Il2Native.IL.Lower.TypeNameIdiom.HelperFor(raw, tn, tdv) != null)
                    (takenGets ??= new bool[raw.NodeCount])[tn.Arg(0).Ix] = true;
            }
        for (int k = 0; k < items.Length; k++)
        {
            ref readonly var it = ref items[k];
            if (it.Kind is not (RK.Meet or RK.Slot or RK.VirtFtn) || !sccp.Executable(it.Block)) continue;
            var n = raw.Node(it.Node);
            if (takenGets != null && takenGets[it.Node]) { (rules ??= new (Rule, object?)[raw.NodeCount])[it.Node] = (Rule.Folded, null); continue; }
            if (it.Kind == RK.VirtFtn) { ev.SlotUses.Add((MethodDesc)it.X!); continue; }
            (Rule Rule, object? X)? rule = null;
            if (n.Op == Opc.Call && n.X is MethodDesc md)
            {
                // (the idioms' rule first: it records the call it replaces whatever the import makes of the call before it)
                var idiom = pf.NoIdioms ? null : Il2Native.IL.Lower.ConsoleIdiom.SiteRule(n, view);
                if (idiom is (_, var one0))
                {
                    if (!s.ReplacedCalls.Contains(md)) s.ReplacedCalls.Add(md);
                    if (!one0 && (CallKind)n.Sub != CallKind.Direct && !s.ReplacedSlots.Contains(md)) s.ReplacedSlots.Add(md);
                }
                if (f != null && f.Folds(n))
                {
                    rule = (Rule.Folded, null);
                    // (a call folded to a type's Type object (Type.GetType of a constant name, GetType() of an exact object): the import makes
                    // it a typeof, Summary.cs's TypeOf rule)
                    if (f.Objects.TryGetValue(n.ILOffset, out var fo) && fo is TypeDesc ft && !s.TypeObjects.Contains(ft)) s.TypeObjects.Add(ft);
                }
                else if (Importer.IsFormatCall(md) && n.ArgCount == md.Signature.Length && n.Arg(0) is { Op: Opc.LdStr, X: string fmt }
                    && Importer.PlanFormat(md.Context, fmt, Holes(n), f != null && n.ILOffset >= 0 && f.FormatArgs.TryGetValue(n.ILOffset, out var known) ? known : null, true) is { } plan)
                    rule = (Rule.Format, plan);
                else if (idiom is (null, true)) rule = (Rule.Folded, null);
                else if (idiom is ({ } helper, false)) rule = (Rule.Helper, helper);
                else if (it.Kind == RK.Slot && f != null && n.ILOffset >= 0 && f.Devirt.TryGetValue(n.ILOffset, out var dv))
                    // (a devirtualized RuntimeType.ToString of a GetType() the idiom takes: its helper, as the specialised import's idioms make it)
                    rule = !pf.NoIdioms && Il2Native.IL.Lower.TypeNameIdiom.HelperFor(raw, n, dv) is { } th ? (Rule.Helper, th) : (Rule.Devirt, dv);
            }
            if (rule is { } r) (rules ??= new (Rule, object?)[raw.NodeCount])[it.Node] = r;
            if (it.Kind == RK.Slot)
            {
                var slot = (MethodDesc)it.X!;
                if (rule is not { Rule: Rule.Helper }) ev.Sites.Add((slot, Operands(n, sccp, 0)));
                if (rule is { Rule: Rule.Helper or Rule.Devirt } hr) ev.Meets.Add(((MethodDesc)hr.X!, Operands(n, sccp, 0)));
                if (rule != null) continue;
                if (!ReceiverTop(n, sccp)) ev.SlotUses.Add(slot);
                if (n.ArgCount > 0) ev.Dispatches.Add((slot, n.Arg(0) is { Op: Opc.Arg } ra ? (int)ra.I : -1, sccp.Operand(n, 0)));
                continue;
            }
            // (a Meet: a direct call or a newobj)
            switch (rule?.Rule)
            {
                case null: ev.Meets.Add(((MethodDesc)it.X!, n.Op == Opc.NewObj ? Operands(n, sccp, 1) : Operands(n, sccp, 0))); break;
                case Rule.Helper: ev.Meets.Add(((MethodDesc)rule.Value.X!, Operands(n, sccp, 0))); break;
                case Rule.Format: FormatMeets(ev, n, sccp, ((List<object>, bool[], TypeDesc?[], MethodDesc, MethodDesc?, bool))rule.Value.X!); break;
            }
        }
        // (a branch the facts leave no way (ImportFacts.NoWay): the import's trap reports itself first under IL2NATIVE_DATAFLOW_CHECK, Importer.NoWay)
        MethodDesc? noWay = f != null && f.BranchTo.ContainsValue(ImportFacts.NoWay) ? Importer.NoWayReport(m.Context) : null;
        if (noWay != null) ev.Meets.Add((noWay, [Val.Object(Importer.NoWayMessage(m), m.Context.GetWellKnownType(WellKnownType.String))]));
        // ---- pass 2: the reach lists, shared from the skeleton when every block runs and no rule changed a node
        if (all && rules == null && noWay == null) s.ShareReach(sk.Full);
        else
        {
            HashSet<MethodDesc>? rawCalls = rules != null ? [] : null;
            for (int k = 0; k < items.Length; k++)
            {
                ref readonly var it = ref items[k];
                if (!sccp.Executable(it.Block)) continue;
                var r = rules != null ? rules[it.Node] : default;
                if (r.Rule == Rule.None)
                {
                    s.ApplyReach(it);
                    if (rawCalls != null && it.Kind is RK.Call or RK.CallOnly) rawCalls.Add((MethodDesc)it.X!);
                    continue;
                }
                // (a node a rule changed: a folded call is gone; another keeps its own throw site, and its edges are the rule's)
                if (it.Kind == RK.Implicit) { if (r.Rule != Rule.Folded) s.ApplyReach(it); continue; }
                if (it.Kind is not (RK.Meet or RK.Slot)) continue;
                switch (r.Rule)
                {
                    case Rule.Helper:
                        ev.Introduced.Add((MethodDesc)r.X!);
                        Direct(s, (MethodDesc)r.X!);
                        break;
                    case Rule.Devirt:
                        (ev.FactCalls ??= []).Add((MethodDesc)r.X!);
                        Direct(s, (MethodDesc)r.X!);
                        break;
                    case Rule.Format:
                    {
                        var (pieces, _, typed, concat, holeOf, _) = ((List<object>, bool[], TypeDesc?[], MethodDesc, MethodDesc?, bool))r.X!;
                        // (each typed hole once, in argument order, then Concat8: the import's order)
                        for (int i = 0; i < typed.Length; i++)
                            if (typed[i] is { } ht && pieces.Contains(i))
                            {
                                var inst = m.Context.GetInstantiatedMethod(holeOf!, new Instantiation(ht));
                                ev.Introduced.Add(inst);
                                Direct(s, inst);
                            }
                        ev.Introduced.Add(concat);
                        Direct(s, concat);
                        break;
                    }
                }
            }
            if (noWay != null) { ev.Introduced.Add(noWay); Direct(s, noWay); }
            s.FinishReach(m.Context);
            // (a devirtualized target the raw body also calls directly is a call of its own)
            if (ev.FactCalls != null && rawCalls != null) ev.FactCalls.ExceptWith(rawCalls);
        }
        PL.End(PL.T.Summary, tu);
        return ev;
    }

    /// <summary>A direct call a rule puts in a body: its edges as ReachOf gives a direct call's.</summary>
    static void Direct(MethodSummary s, MethodDesc m)
    {
        s.Calls.Add(m); s.CallTargets.Add(m);
        if (!m.IsStaticConstructor && (m.Signature.IsStatic || m.IsConstructor || m.OwningType.IsValueType) && m.OwningType is MetadataType { IsBeforeFieldInit: false } it) s.Initializes.Add(it);
    }

    /// <summary>A call's operand values where it runs; skip: leading slots before them (a newobj's object, NonNull).</summary>
    static Val[] Operands(FNode n, Sccp sccp, int skip)
    {
        int na = n.ArgCount;
        var ops = new Val[na + skip];
        for (int i = 0; i < skip; i++) ops[i] = Val.NonNull;
        for (int i = 0; i < na; i++) ops[i + skip] = sccp.Operand(n, i);
        return ops;
    }

    /// <summary>A format call's arguments after the format (Importer.PlanFormat's holes).</summary>
    static FNode[] Holes(FNode n)
    {
        var h = new FNode[n.ArgCount - 1];
        for (int i = 0; i < h.Length; i++) h[i] = n.Arg(i + 1);
        return h;
    }

    /// <summary>The format lowering's calls' arguments (Importer's LowerFormat: each typed hole's FormatHole.Of&lt;T&gt; of its argument, then
    /// Concat8 of the pieces: a literal, an argument, null for one proven null, a hole's string, null for the pieces past the last).</summary>
    static void FormatMeets(Evaluation ev, FNode n, Sccp sccp, (List<object> Pieces, bool[] Nulled, TypeDesc?[] Typed, MethodDesc Concat, MethodDesc? HoleOf, bool ByFacts) plan)
    {
        var ctx = ev.Method.Context;
        var str = ctx.GetWellKnownType(WellKnownType.String);
        for (int i = 0; i < plan.Typed.Length; i++)
            if (plan.Typed[i] is { } ht && plan.Pieces.Contains(i))
                ev.Meets.Add((ctx.GetInstantiatedMethod(plan.HoleOf!, new Instantiation(ht)), [sccp.Operand(n, i + 1)]));
        var args = new Val[8];
        for (int i = 0; i < 8; i++)
            args[i] = i >= plan.Pieces.Count ? Val.Null
                : plan.Pieces[i] is string lit ? Val.Object(lit, str)
                : plan.Pieces[i] is int idx ? (plan.Nulled[idx] ? Val.Null : plan.Typed[idx] != null ? Val.Bottom : sccp.Operand(n, idx + 1))
                : Val.Bottom;
        ev.Meets.Add((plan.Concat, args));
    }
}
