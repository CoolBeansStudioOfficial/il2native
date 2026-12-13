#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// ME-C.1, one job per method (docs/MIDDLE-END-PLAN.md phase C). The world is closed: every method lowering lowers is a live node of the
// frozen fixed point, so the list of methods to lower is fixed before the first is lowered (PreCreate), in a stable order (the function's
// name, ordinal; ties in the fixed point's node order), and each is one job (LowerJob). There is no queue: a method not in the list cannot
// be lowered, and an ask for one is the closed world's error (ClosedMiss), listed with the scan's other gaps (ClosedPath.cs).
//
// The inventory: what lowering one method (LowerJob: PlanMethod, FunctionLowering.Run and what they call) creates on demand in the
// compilation's shared state, the key that identifies it, and where it is made now.
//
//   item                                   maker (key)                                   now
//   ------------------------------------   -------------------------------------------   ---------------------------------------------------
//   a method's function                    FunctionFor (MethodDesc)                      PRE-CREATED from each live MethodNode (PreCreate)
//   a variant's function                   VariantFor ((MethodDesc, Variant))            PRE-CREATED: Signatures.VariantsOf of each live
//                                                                                        method the solve covers (a superset of the asks)
//   the methods to lower (_queue)          FunctionFor, VariantFor                       the job list, fixed by PreCreate; no queue
//   a dispatch stub                        DispatchFor (slot MethodDesc)                 SHARED, made at first ask; the slot's node is
//                                                                                        SlotUseNode/GvmUseNode (Require checks it)
//   a guarded call's fallback              GuardFallback (slot + sorted tested types)    SHARED, at first ask; no node (the slot's)
//   a type id (_typeIds, _types)           TypeId (TypeDesc)                             SHARED, numbered in ask order; ConstructedNode and
//                                                                                        GeneratedNode(TypeObject, ...) name most
//   constructed / reflectable / typeof     Constructed, Reflectable, NoteTypeOf (TypeDesc)  SHARED sets in ask order; ConstructedNode (checked),
//                                                                                        the type-record nodes (unchecked)
//   rt.isinst / rt.cast / unbox / init     IsInstFn, CastFn, UnboxFn, InitFn (TypeDesc)  SHARED functions at first ask; GenKind.TypeTest names
//                                                                                        the isinst/cast need
//   a string literal (_literals)           StringLiteral (string)                        SHARED, laid out in ask order; no node
//   an ldstr's intern entry (_ilLiterals)  IlLiteral (string)                            SHARED set; no node
//   a data blob (_blobs, _rva)             DataBlob / field RVA (bytes, FieldDesc)       SHARED list in ask order; no node
//   a static block, its layout             StaticAddress, NamedStatic, InitFlag          SHARED (_staticBlockAt by (owner, block)); the
//                                          (TypeDesc owner, block)                       StaticBase nodes of the scan name the owners
//   a stable static / a thread static      NoteStableStatic, the TLS block (FieldDesc)   SHARED lists in ask order
//   a box (field plans)                    Boxed (TypeDesc)                              SHARED set; the box nodes of the scan
//   canonical state: fat signatures, the   NoteFatSig, NoteRdOwner, NoteStaticOwner      SHARED, per thread (CanonState, t_canon); the fat
//   statics' and rd owners                 (SigKey, TypeDesc)                            signatures are noted from the scan (NoteFatSignatures)
//   a canonical struct array               NoteCanonStructArray (ArrayType)              SHARED set
//   a member token / a blocking wait       NoteToken (object), NoteBlockingWait          SHARED lists
//   a delegate's method                    DelegateTargetFn (LowFunction -> MethodDesc)  SHARED map; DelegateMethod nodes
//   positions, inline scopes, frames       PositionOf, InlineScopeOf, SetFrame           SHARED tables (_seqPoints, the module's scopes), in
//                                          ((MethodDesc, IL offset), (parent, fn, pos))  ask order
//   link and exception sites, throw sites  LinkSite, EhSite, the throw-site note         SHARED lists, numbered in ask order
//   a filter's own function                Module.AddFunction ("filter <start> in <m>")  SHARED module list, at the filter
//   a table slot                           Module.TableSlot (LowFunction)                SHARED table, in ask order
//   module globals (canon ctx, eh, tls..)  the getters (one each)                        SHARED, made once at first ask
//   a preinitialized static constructor    Preinit/Emit.cs (TypeDesc)                    SHARED; the engine decided preinit (RefusedCctors)
//   the universal arena / rt entries       RequestUniversalArena, RtEntry (TypeDesc)     SHARED
//   Require / Soft logs (FlowMisses)       Require, ClosedMiss (DepNode)                 SHARED list (the compile's error report)
//   facts merged (LowerMerge)              Facts.Merge (the method's summary)            SHARED ProgramFacts, in job order (PremergeFlags
//                                                                                        merges the program-wide flags before any job)
//   _why, _whyDispatch, _whyGen            FunctionFor (first asker)                     SHARED, diagnostics only (IL2NATIVE_IL_REACH, IL_WHY)
//   indirect marks, core calls checked     Facts.MarkIndirect, CoreCalled (MethodDesc)   SHARED sets
//   the plan's memos (borrows, key ids,    PlanMethod -> the solution (ProgramBorrows,   SHARED in the solution: the plan reads and fills
//   the set pool, site tokens' store)      SiteTokens, the owners' query flows)          them, so the plan's order is the list's
//   counters                               PhaseLog.Lowered, the T.Lower* timers         SHARED (Interlocked where the timers are)
//   late imports (Solver.Late), NeedLog    CompileMethodCore's import of a method the    DELETED: a method with no specialised body is a
//                                          scan did not load                             ClosedMiss
//   the wave logs (SymbolLog), replay      ParallelLowering.cs                           DELETED
//
// What the frozen program names is made in PreCreate (functions, variants). Everything marked SHARED is written by the job and read by later
// jobs and by the generated parts; because of those writes the jobs run one at a time, in list order (LowerJobs). The list is fixed and its
// order is stable, so the module does not depend on the order lowering asked in, nor on the number of workers (rule 7: the workers gate). Each
// SHARED item becomes a reference by key that the join resolves (sorted by key), or is made in PreCreate from its node, before the jobs can run
// on the pool's workers: what is left of ME-C.1 (the plan's text says which).
public sealed partial class IlCompiler
{
    /// <summary>The jobs: each method and the function it is lowered into (a method's own function, or a variant's), fixed by PreCreate.</summary>
    readonly List<(MethodDesc M, LowFunction F)> _jobs = [];
    /// <summary>Set once PreCreate is done: from then on no function is made for a method (ClosedMiss).</summary>
    bool _jobsFixed;

    /// <summary>Every function of the frozen program, made before any method is lowered: one for each live method, in the stable order (the
    /// function's name, ordinal; ties in the fixed point's node order, which does not depend on the workers, ME-B.4), then the variants the
    /// solve makes for them. A method made as its own function (not an import, a native, a trap, an array's or a delegate's generated
    /// method) is a job.</summary>
    void PreCreate()
    {
        _compiling = null;
        var live = new List<MethodDesc>();
        if (_flow != null)
            foreach (var n in _flow.LiveNodes)
                if (n is Il2Native.IL.Reach.Dataflow.MethodNode mn) live.Add(mn.Method);
        var order = live.Select((m, i) => (M: m, I: i, K: m.ToString()!)).OrderBy(x => x.K, StringComparer.Ordinal).ThenBy(x => x.I).Select(x => x.M).ToList();
        foreach (var m in order) if (!_functions.ContainsKey(m)) MakeFunction(m);
        // (the variants a plan can choose: Signatures.VariantsOf of each covered method, ChooseVariant's only candidates)
        if (Solution is { SignaturesComputed: true } sol && Il2Native.IL.Memory.Pipeline.Planned)
            foreach (var m in order)
            {
                if (!sol.Covers(m) || !HasOwnIl(m) || Facts.Substitutions.Method(m) != null) continue;
                foreach (var v in Il2Native.IL.Memory.Signatures.VariantsOf(sol, m).OrderBy(v => v.Suffix, StringComparer.Ordinal))
                    if (v.Kind != Il2Native.IL.Memory.VariantKind.Entry && !_variantFns.ContainsKey((m, v))) MakeVariant(m, v);
            }
        _jobsFixed = true;
        PhaseLog.Mark($"r{_round} pre-create");
    }

    /// <summary>An ask for a function the frozen program does not have (no live method, no variant the solve made): the closed world's
    /// error, listed with the scan's other gaps; answered with a function that traps, so that lowering lists every such ask.</summary>
    LowFunction ClosedMiss(MethodDesc m, string what)
    {
        var node = new Il2Native.IL.Reach.Dataflow.MethodNode(m);
        if (_flowMissed.Add(node)) FlowMisses.Add((node, _compiling, what + ": not in the frozen live list", true));
        var f = Module.AddFunction(m.ToString() + " (closed miss)", Sig(m));
        new LowBuilder(f).Unreachable();
        return f;
    }

    /// <summary>The jobs, in list order. One at a time: the job still writes the compilation's shared tables (the inventory above), whose
    /// numbering is then the list's order, never the workers'.</summary>
    void LowerJobs()
    {
        for (int i = 0; i < _jobs.Count; i++)
        {
            var (m, f) = _jobs[i];
            LowerJob(m, f);
        }
        PhaseLog.Mark($"r{_round} lower");
    }

    static readonly string? s_why = Environment.GetEnvironmentVariable("IL2NATIVE_IL_WHY") is { Length: > 0 } why0 ? why0 : null;

    /// <summary>One job: a method's specialised body (or a variant's own import), guarded devirtualization and if-conversion, its plan
    /// (the high inliner reads its callees' specialised bodies), then lowering into its function. Outside a job no method is being
    /// compiled (what is reached then is reached by the generated code: ProgramFacts.MarkIndirect).</summary>
    void LowerJob(MethodDesc m, LowFunction f)
    {
        long t0 = PhaseLog.Start();
        try { LowerJobCore(m, f); }
        finally { _compiling = null; PhaseLog.End(PhaseLog.T.LowerMethod, t0); }
    }

    void LowerJobCore(MethodDesc m, LowFunction f)
    {
        _compiling = m;
        PhaseLog.Lowered++;
        // (Memory/BoxesFromIds.cs: a site that makes an object of a type given as a type object makes the value types the
        // reach constructed for it; lowering's dispatch and destroy cover what it constructs)
        if (_solver != null && Il2Native.IL.Memory.Solver.IsBoxFromIdSite(m)) foreach (var bt in _solver.BoxFromIdTypes) Constructed(bt);
        // (IL2NATIVE_IL_WHY=name: for each method whose name contains it, the chain of methods that first reached it)
        if (s_why != null && m.ToString()!.Contains(s_why))
            Console.Error.WriteLine($"why {m}:{WhyReached(m)}");
        // (the specialised body the load holds. A variant is imported afresh, as the inliner's callees are: the entry's body is the entry's;
        // its facts are merged again, which changes nothing)
        bool isVariant = _variantOf.TryGetValue(f, out var variant);
        var u = isVariant ? ImportMethod(m) : _solver?.Take(m);
        if (u == null)
        {
            // (no specialised body: the method is not live, so a function made for it during PreCreate is a gap of the scan)
            ClosedMiss(m, "lowered");
            f.ResetBody(); new LowBuilder(f).Unreachable();
            return;
        }
        if (u.ErrorBeforeImport) u.Error!.Throw();
        var typical = m.GetTypicalMethodDefinition() as EcmaMethod;
        if (u.Il == null)
        {
            // (a delegate's BeginInvoke and EndInvoke are the runtime's, and .NET's throw PlatformNotSupportedException)
            if (m.OwningType.IsDelegate && m.Name.ToString() is "BeginInvoke" or "EndInvoke")
            {
                var pe = new LowBuilder(f);
                pe.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "PlatformNotSupported")));
                pe.Unreachable();
                return;
            }
            // (an internal call the runtime does not serve, or a member that needs a capability the module lacks (MissingCapability): what
            // .NET throws where the platform lacks a feature, catchable, instead of a trap that ends the program)
            if (ThrowsNotSupported(typical))
            {
                Warn(DiagnosticIds.NeedsCapability, $"{m} needs a capability the module does not have: it throws PlatformNotSupportedException", m);
                var pe = new LowBuilder(f);
                pe.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "PlatformNotSupported")));
                pe.Unreachable();
                return;
            }
            // (any other member without a body, a method the runtime would implement: the same catchable exception, not a trap)
            Warn(DiagnosticIds.NoBody, $"{m} has no IL body: it throws PlatformNotSupportedException", m);
            var ne = new LowBuilder(f);
            ne.Call(FunctionFor(CoreMethod("Il2Native.Runtime", "ThrowHelpers", "PlatformNotSupported")));
            ne.Unreachable();
            return;
        }
        if (typical?.IsAggressiveInlining == true) f.InlineHint = true;
        if (typical?.IsNoInlining == true) f.NoInline = true;
        // (an ILLink substitution: the stub is the body)
        if (Facts.Substitutions.Method(m) is { } stub)
        {
            if (isVariant) throw new Il2Native.IL.Memory.PlanVerifyException($"{m} is an ILLink substitution: it has no variant {variant.Suffix}");
            var se = new LowBuilder(f);
            if (stub.HasValue) { if (f.Sig.Results[0] == VK.I64) se.I64(stub.Value); else se.I32((int)stub.Value); }
            return;
        }
        try
        {
            // (the facts from the method's constant propagation, merged where its import used to be)
            long tm = PhaseLog.Start();
            if (u.Summary != null) Facts.Merge(u.Summary);
            PhaseLog.End(PhaseLog.T.LowerMerge, tm);
            u.Error?.Throw();
            if (u.Throws != null)
            {
                // (at the method's own line, or its assembly and member: not the line another method's lowering left)
                int lp = LoweringPos; LoweringPos = -1;
                Warn(DiagnosticIds.ThrowingBody, $"{m} is IL .NET refuses ({u.Throws}): it throws .NET's exception for it when called", m);
                LoweringPos = lp;
            }
            var body = u.TakeBody()!;
            long ts = PhaseLog.Start();
            GuardedDevirt.Run(body, Solution); // (a call over a few classes: exact tests and direct calls, the dispatch the last case)
            IfConversion.Run(body); // (a branch around a few number operations is a select; after the plugins read the branches)
            PhaseLog.End(PhaseLog.T.LowerShape, ts);
            long tp = PhaseLog.Start();
            var plan = PlanMethod(m, body, variant);
            PhaseLog.End(PhaseLog.T.LowerPlan, tp);
            if (s_dump != null && m.ToString().Contains(s_dump)) Console.Error.WriteLine($"== {m}\n{body.Dump()}");
            long tl = PhaseLog.Start();
            new FunctionLowering(this, body, plan, f).Run();
            PhaseLog.End(PhaseLog.T.LowerCode, tl);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidProgramException)
        {
            if (!Lenient) throw new InvalidOperationException($"{m}: {e.Message}\n  reached from: {WhyReached(m)}", e);
            Warn(DiagnosticIds.NotCompiled, "not compiled: " + e.Message);
            f.ResetBody(); new LowBuilder(f).Unreachable();
        }
    }
}
