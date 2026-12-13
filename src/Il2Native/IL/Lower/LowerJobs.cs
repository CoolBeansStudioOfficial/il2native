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
// compilation's shared state, the key that identifies it, and where it is made (ME-C.1 part two). Treatments: 1 made before the jobs from
// the frozen program (PreCreate, PreMake), read-only in a job, a job's ask for one not made is the closed world's error (ClosedMiss,
// JobMiss); 2 a reference by key resolved after the jobs (the index the job holds is a handle: the layout or the join orders by key);
// 3 frozen before the jobs, or an order-independent value. SHARED: still written by a job in the order it asks.
//
//   item                                   maker (key)                                   now
//   ------------------------------------   -------------------------------------------   ---------------------------------------------------
//   a method's function                    FunctionFor (MethodDesc)                      1: each live MethodNode (PreCreate)
//   a variant's function                   VariantFor ((MethodDesc, Variant))            1: Signatures.VariantsOf of each covered live method
//   the methods to lower (_queue)          FunctionFor, VariantFor                       the job list, fixed by PreCreate; no queue
//   a dispatch stub                        DispatchFor (slot MethodDesc)                 1: the live SlotUseNode/GvmUseNode (PreMake)
//   a guarded call's fallback              GuardFallback (slot + sorted tested types)    SHARED: no node names the tested set (2 to do)
//   constructed types (and their ids)      Constructed (TypeDesc)                        1: the live ConstructedNode (PreMake), ids in key order
//   reflectable types (and their ids)      Reflectable (TypeDesc)                        1: the live type records (PreMake); a job's other asks
//                                                                                        SHARED (a soft miss today, Soft)
//   other type ids (_typeIds, _types)      TypeId (TypeDesc)                             SHARED for a type no node names (ask order; the id is a
//                                                                                        handle the encode maps, _finalIds: 2 to do)
//   typeof (_typeOfs)                      NoteTypeOf (TypeDesc)                         2: a set; the jobs' adds sorted by key at the join
//   rt.isinst                              IsInstFn (TypeDesc)                           1: the live GenKind.TypeTest (PreMake); a CanonBaseType's
//                                                                                        SHARED (it has no node)
//   rt.cast / unbox / unbox test / init    CastFn, UnboxFn, UnboxTestFn, InitFn           SHARED (their bodies call helpers that may not be live
//                                                                                        where the test is: made from a rule still to write)
//   a string literal (_literals)           StringLiteral (string)                        2: laid out in key order (Layout); the insert SHARED
//   an ldstr's intern entry (_ilLiterals)  IlLiteral (string)                            SHARED set
//   a data blob (_blobs, _rva)             DataBlob / field RVA (bytes, FieldDesc)       SHARED list in ask order (no key: a (job, sequence) stamp
//                                                                                        to do)
//   a static block, init flag, named       StaticAddress, InitFlag, NamedStatic           2: laid out in key order (_staticBlockKeys; Layout, the
//   block                                  ((owner, kind), type, name)                   preinit blocks, the thread-static release); insert SHARED
//   a thread-local block, a thread static  TlsBlockFor, EmitStaticAddr (owner, field)    2: laid out in key order (_tlsBlockKeys, TlsOffsets); the
//                                                                                        fields released in key order; insert SHARED
//   a stable static                        NoteStableStatic (FieldDesc)                  the job's own function (StableStatics); its InitFlag above
//   a box (field plans)                    Boxed (TypeDesc)                              SHARED set
//   canonical state: fat signatures, the   NoteFatSig, NoteRdOwner, NoteStaticOwner      1/3: a field of the compilation (CanonShared, t_canon
//   statics' and rd owners                 (SigKey, TypeDesc)                            deleted); the fat signatures the scan's, frozen in PreCreate
//                                                                                        (a new one in a job is a miss); the owners sets read by the
//                                                                                        generated parts in key order (Sorted)
//   a canonical struct array               NoteCanonStructArray (ArrayType)              SHARED set
//   a member token / a blocking wait       NoteToken (object), NoteBlockingWait          SHARED lists
//   a delegate's method                    DelegateTargetFn (LowFunction -> MethodDesc)  SHARED map; DelegateMethod nodes
//   positions, inline scopes, frames       PositionOf, InlineScopeOf, SetFrame           SHARED tables (_seqPoints, the module's scopes), in
//                                          ((MethodDesc, IL offset), (parent, fn, pos))  ask order
//   link and exception sites, throw sites  LinkSite, EhSite, the throw-site note         SHARED lists, numbered in ask order
//   a filter's own function                Module.AddFunction ("filter <start> in <m>")  SHARED module list, at the filter
//   a trap for a miss                      ClosedMiss, JobMiss                           SHARED module list (a failing compile only)
//   a table slot                           Module.TableSlot (LowFunction)                SHARED table, in ask order
//   module globals (canon ctx, eh, tls..)  the getters (one each)                        SHARED, made once at first ask
//   a preinitialized static constructor    Preinit/Emit.cs (TypeDesc)                    SHARED; the engine decided preinit (RefusedCctors)
//   the universal arena / rt entries       RequestUniversalArena, RtEntry (TypeDesc)     SHARED
//   Require / Soft logs (FlowMisses)       Require, ClosedMiss, JobMiss (DepNode)        SHARED list (the compile's error report)
//   facts merged (LowerMerge)              Facts.Merge (the method's summary)            3: every job's summary merged before the jobs, in list
//                                                                                        order (LowerJobs); a job only reads ProgramFacts
//   _why, _whyDispatch, _whyGen            FunctionFor (first asker)                     SHARED, diagnostics only (IL2NATIVE_IL_REACH, IL_WHY)
//   indirect marks, core calls checked     Facts.MarkIndirect, CoreCalled (MethodDesc)   SHARED sets
//   the solver's units (_units, _taken)    Solver.Take (MethodDesc)                      SHARED: a job takes its body (and HeldBody, which the
//                                                                                        inliner's prototypes read, changes with it)
//   the plan's memos (borrows, key ids,    PlanMethod -> the solution (ProgramBorrows,   SHARED in the solution: the plan reads and fills them.
//   the set pool, site tokens' store,      SiteTokens, the owners' query flows,          Inline.s_protos is order-dependent in a recursive cycle
//   the inliner's prototypes)              KeyTable, SetPool, Inline.s_protos)           (the first asked gets none for the other)
//   the job's context                      _compiling, LoweringPos, _dispatchWhy,        SHARED fields of the compiler: per job before the pool
//                                          RoundFacts.Current (thread-static)            (RoundFacts.Current set on each worker, as Specialise does)
//   counters                               PhaseLog.Lowered, the T.Lower* timers         Interlocked
//   late imports (Solver.Late), NeedLog    CompileMethodCore's import of a method the    DELETED: a method with no specialised body is a
//                                          scan did not load                             ClosedMiss
//   the wave logs (SymbolLog), replay      ParallelLowering.cs                           DELETED
//
// The rows marked SHARED are written by the job and may be read by later jobs; because of them the jobs run one at a time, in list order
// (LowerJobs), and the module does not depend on the workers (rule 7: the workers gate) only because the list and its order are fixed.
// What is left of ME-C.1 is each SHARED row turned to 1, 2 or 3 (docs/MIDDLE-END-PLAN.md, ME-C.1 as written, part two); only then do the
// jobs run on Work.Each. Unreferenced functions (a method inlined at every call, a variant no plan chose, a stub or test no code calls) are
// not emitted: the back end's live set (Wasm/WasmModule.cs, the functions reached from the exports and the table) drops them.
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
        if (_flow != null) PreMake();
        // (the fat signatures are the scan's: a job reads them, CanonicalSpecs.cs)
        lock (CanonShared.Lock) CanonShared.Frozen = true;
        _jobsFixed = true;
        PhaseLog.Mark($"r{_round} pre-create");
    }

    /// <summary>What the frozen program's nodes name, made before the jobs in key order (the node's key's name; ties in the fixed point's
    /// node order), so that a job only looks it up: the constructed types (ConstructedNode) and the reflectable ones (the type records), whose
    /// type ids are given here in that order; the dispatch stubs of the used slots (SlotUseNode, GvmUseNode); rt.isinst of the tested types
    /// (GenKind.TypeTest). An ask in a job for one not made here is the closed world's error (JobMiss).</summary>
    void PreMake()
    {
        var constructed = new List<TypeDesc>();
        var records = new List<TypeDesc>();
        var tests = new List<TypeDesc>();
        var slots = new List<MethodDesc>();
        foreach (var n in _flow!.LiveNodes)
            switch (n)
            {
                case Il2Native.IL.Reach.Dataflow.ConstructedNode { Type: var t }: constructed.Add(t); break;
                case Il2Native.IL.Reach.Dataflow.GeneratedNode { Kind: Il2Native.IL.Reach.Dataflow.GenKind.ReflectionRecord, Key: TypeDesc t }: records.Add(t); break;
                case Il2Native.IL.Reach.Dataflow.GeneratedNode { Kind: Il2Native.IL.Reach.Dataflow.GenKind.TypeTest, Key: TypeDesc t }: tests.Add(t); break;
                case Il2Native.IL.Reach.Dataflow.SlotUseNode { Slot: var s }: slots.Add(s); break;
                case Il2Native.IL.Reach.Dataflow.GvmUseNode { Slot: var d, Inst: var inst }: slots.Add(_ctx.GetInstantiatedMethod(d, inst)); break;
            }
        foreach (var t in ByKey(constructed)) Constructed(t);
        foreach (var t in ByKey(records)) Reflectable(t);
        foreach (var t in ByKey(tests)) IsInstFn(t);
        foreach (var s in ByKey(slots)) DispatchFor(s);
        static IEnumerable<T> ByKey<T>(List<T> xs) where T : notnull => xs.Select((x, i) => (X: x, I: i, K: x.ToString()!)).OrderBy(x => x.K, StringComparer.Ordinal).ThenBy(x => x.I).Select(x => x.X);
    }

    /// <summary>A job's ask for a part the frozen program's nodes name that PreMake did not make (its node is not live): the closed world's
    /// error, listed with the scan's gaps; answered with a function that traps.</summary>
    LowFunction JobMiss(Il2Native.IL.Reach.Dataflow.DepNode node, string name, LowSig sig, string what)
    {
        NoteJobMiss(node, what);
        if (_jobMissFns.TryGetValue(node, out var f)) return f;
        f = _jobMissFns[node] = Module.AddFunction(name + " (closed miss)", sig);
        new LowBuilder(f).Unreachable();
        return f;
    }
    readonly Dictionary<Il2Native.IL.Reach.Dataflow.DepNode, LowFunction> _jobMissFns = new();

    /// <summary>The miss of a node a job asked for that PreMake did not make, listed once.</summary>
    void NoteJobMiss(Il2Native.IL.Reach.Dataflow.DepNode node, string what)
    {
        if (_flowMissed.Add(node)) FlowMisses.Add((node, _compiling, what + ": not in the frozen live list", true));
    }

    /// <summary>Set while the jobs run (LowerJobs): what PreMake makes is only looked up; the generated parts after the jobs still make.</summary>
    bool _inJobs;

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

    /// <summary>The jobs, in list order, after their facts are merged. One at a time: a job still writes the SHARED rows of the inventory above, whose
    /// numbering is then the list's order, never the workers'.</summary>
    void LowerJobs()
    {
        int typeOfs = _typeOfOrder.Count;
        // (every job's facts (its specialised body's summary) merged before the first job, in list order: a job reads the merged facts
        // of all, never those of the jobs before it alone. A variant's summary is its entry's (merged again it changes nothing))
        long tm = PhaseLog.Start();
        if (_solver != null)
            foreach (var (m, f) in _jobs)
                if (!_variantOf.ContainsKey(f) && _solver.Peek(m)?.Summary is { } sum) Facts.Merge(sum);
        PhaseLog.End(PhaseLog.T.LowerMerge, tm);
        _inJobs = true;
        try
        {
            for (int i = 0; i < _jobs.Count; i++)
            {
                var (m, f) = _jobs[i];
                LowerJob(m, f);
            }
        }
        finally { _inJobs = false; }
        // (the join: the types whose Type object the jobs made, in key order, not the order the jobs asked in (a set's adds; the
        // activation candidates read the list))
        _typeOfOrder.Sort(typeOfs, _typeOfOrder.Count - typeOfs, Comparer<TypeDesc>.Create((a, b) => string.CompareOrdinal(a.ToString(), b.ToString())));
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
        System.Threading.Interlocked.Increment(ref PhaseLog.Lowered); // (a counter of the progress line: the sum does not depend on order)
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
            // (the facts from the method's constant propagation were merged before the jobs, LowerJobs)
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
