#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// ME-C.1, one job per method (docs/MIDDLE-END-PLAN.md phase C). The world is closed: every method lowering lowers is a live node of the
// frozen fixed point, so the slots a job may fill are fixed before the first is lowered (PreCreate): one per live method and one per
// variant the solve makes, in a stable order (the function's name, ordinal; ties in the fixed point's node order). Which slots run is
// demanded (ME-R3.8, docs/MIDDLE-END-REARCH.md 3.3): the roots (JobRoots) and every slot a job that ran names in its code, each once
// (Work.Demand). A method not in the slots cannot be lowered, and an ask for one is the closed world's error (ClosedMiss), listed with
// the scan's other gaps (ClosedPath.cs); a slot live code names whose job never ran is an error too (CheckDemand).
//
// The inventory: what lowering one method (LowerJob: PlanMethod, FunctionLowering.Run and what they call) creates on demand in the
// compilation's shared state, the key that identifies it, and how it is made (ME-C.1 parts two and three). Treatments: 1 made before the
// jobs from the frozen program (PreCreate, PreMake), read-only in a job, a job's ask for one not made is the closed world's error
// (ClosedMiss, JobMiss); 2 the job's output (LowJob, below): in a job the write is Later (the same call made at the join, in the job's
// order, with the context it was asked in) and what the job holds of it is a stand-in (Stand, StandFn, StandAddr: one per key in a job;
// StandInt: a number), replaced in the job's code at the join (Relocate: a node's symbol, position, scope, type id, table slot or marked
// constant); 3 frozen before the jobs, or an order-independent value. No row is SHARED (written by a job in its order of asks) any more.
//
//   item                                   maker (key)                                   now
//   ------------------------------------   -------------------------------------------   ---------------------------------------------------
//   a method's function                    FunctionFor (MethodDesc)                      1: each live MethodNode (PreCreate); the ask's notes 2
//   a variant's function                   VariantFor ((MethodDesc, Variant))            1: each of Signatures.VariantsOf (run when demanded); notes 2
//   a dispatch stub                        DispatchFor (slot MethodDesc)                 1: the live SlotUseNode/GvmUseNode (PreMake)
//   a guarded call's fallback              GuardFallback (slot + sorted tested types)    2: a stand-in per key; made at the join once per key, in
//                                                                                        the first asker's (job, ask) order
//   constructed types (and their ids)      Constructed (TypeDesc)                        1: the live ConstructedNode (PreMake), ids in key order
//   reflectable types                      Reflectable (TypeDesc)                        1: the live type records (PreMake); another 2
//   other type ids (_typeIds, _types)      TypeId (TypeDesc)                             2: a stand-in id (Tid's symbol), the id at the join
//   rt.isinst                              IsInstFn (TypeDesc)                           1: the live GenKind.TypeTest; a CanonBaseType's 2
//   rt.cast / unbox / unbox test           CastFn, UnboxFn, UnboxTestFn, OverriddenFn     2: stand-ins; function and body made at the join
//   runtime helpers (rt.*), throw helpers  RtFns.Cached (name), Retain, Release, NonNull, 2: stand-ins of the name and signature; made (with
//   and the parameterless getters          ThrowNew, DelegateNullThis, ArrayFn, TypeTable, their bodies) at the join. Converted getters: Eh*,
//                                          the `_x ??= AddFunction` getters               ThrowHook, OnCatch, the Activation, Assemblies,
//                                                                                        CanonicalSpecs, DelegateMethods/Thunks, Finalizers,
//                                                                                        MethodPointers, Threads (plain counts), UnivStubFn ones
//   a string literal (_literals)           StringLiteral (string)                        2: a stand-in address; laid out in key order (Layout)
//   a data blob, field data (_blobs, _rva) DataBlob (a (job, ask) stamp), FieldData       2: a stand-in blob of the same bytes; made at the join in
//                                                                                        (job, ask) order, its relocations' stand-ins replaced;
//                                                                                        the table blobs' getters (names, instances, ...) 2
//   a static block, init flag, named       StaticAddress, StaticBlock, InitFlag,         2: stand-in addresses; laid out in key order
//   block                                  NamedStatic ((owner, kind), type, name)       (_staticBlockKeys)
//   a thread-local block, a thread static  TlsBlockFor, EmitStaticAddr (owner, field)    2: Later; the address reads the block's index by key after
//                                                                                        the layout (laid out in key order, _tlsBlockKeys)
//   a stable static                        NoteStableStatic (FieldDesc)                  the job's own function; its slot and flag stand-ins
//                                                                                        replaced in StableStatics at the join
//   positions, inline scopes               PositionOf, InlineScopeOf                     1: each job's method's lines read in PreCreate; 2 an
//                                          ((MethodDesc, IL offset), (frame, body))      inlined callee's: a stand-in number, given at the join
//   exception sites                        NewEhSite (a (job, ask) stamp)                2: a stand-in number in a marked constant (IntMark)
//   a filter's own function                JobFunction ("filter <start> in <m>")         2: the job's own, put right after its function (AddJobFunctions)
//   a table slot                           Module.TableSlot (LowFunction)                2: Builder.I32Fn in a job leaves -1; given at the join in
//                                                                                        the job's code order (Relocate)
//   a delegate's function and method       DelegateTargetFn ((method, virtual, type))    2: a stand-in (only its table slot is taken); the thunk,
//                                                                                        stub and _delegateFnMethods entry made at the join
//   module globals (canon ctx, tls, ids,   CanonCtxGlobal, TlsBaseGlobal, ThreadIdGlobal, 2: a stand-in global (the canon context's object is
//   throw site, watch)                     ThrowSiteGlobal, the watch counter             fixed: only its registration is Later)
//   a trap for a miss                      ClosedMiss, JobMiss (node)                    2: stand-ins, made and listed at the join
//   Require / Soft logs, diagnostics       Require, Soft, NoteJobMiss, Report            2: Later (the check against the frozen fixed point is read
//                                                                                        in the job); the line of a diagnostic is the job's
//   _why, _whyDispatch, _whyGen, indirect  FunctionFor, VariantFor, CoreIndirect,        2: Later (NoteFunctionAsk, NoteVariantAsk)
//   marks, core calls checked              CoreCalled (MethodDesc)
//   the intrinsics' flags                  _internWanted, _assembliesWanted, field       2: Later (the generated parts read them after the jobs)
//                                          plans, _delegateMethodUsed, _dynamicUsed, ...
//   the job's context                      _compiling, LoweringPos, _dispatchWhy         the job's (LowJob; JobCtx: the running job's, or the joined
//                                                                                        job's); RoundFacts.Current set on the job's thread
//   a function per struct, type or key     JobFn (kind, key): LinkedStructFn, MoveStructs, 2: a stand-in per (kind, key) in a job; the real one made
//   made on first ask                      ClearStructs, StructLockedFn, MoveTakeWrapper, at the join once per key, in the first asker's (job, ask)
//                                          MdArrayCtor, static init (CctorCheck), count  order (a later asker's make finds it in the table)
//                                          init (PreinitCountTrigger)
//   the parameterless getters' functions   StandFn: arena link/unlink at, Groups' LateFn  2: a stand-in of the name; made at the join (their bodies
//                                          ones, release live, the runtime lock, place    too, or by the generated parts after the jobs as before)
//                                          locks, bulk, load retain, store ref, cctor
//                                          enter/exit, check live, loop safe point,
//                                          universal locked/linked/id answer
//   module globals and blobs of universal  UnivCtxGlobals (template), UnivInfoTable,     2: stand-in globals and blobs (Stand); made at the join
//   and shared code, the table blobs       the implements tables (definition),
//                                          CanonInfoTable, RdExpression (type),
//                                          AttributeData, FrameMethods, ThrowSites
//   numbers given on first ask             LinkSite (a stamp), ThrowSiteNote (method),    2: StandInt, the constant marked (I32Stand, IntMark); a
//                                          a dictionary slot (layout, slot)               slot's load reads it as an address (DictSlotLocal)
//   a dictionary layout                    DictLayoutOf ((kind, owner, code))            2: a stand-in layout and blob, the real ones at the join
//   notes and sets                         NoteTypeOf, NoteToken, IlLiteral, RtEntry,      2: Later (each read after the jobs: sorted, by key, or a
//                                          Boxed's plans, the cctor types,                 set); RtEntry's address is read after the layout
//                                          NoteCanonStructArray, NoteInstDeclared,
//                                          NoteDynThreadStatics, RequestUniversalArena,
//                                          the escape's test notes (KeepEscape)
//   the canonical sets                     NoteCanon (fat signatures, rd and statics      3: under the state's lock, read sorted after the jobs;
//                                          owners)                                        whether shared code is on (CanonActive) fixed in PreCreate
//   compile-time static constructors       Preinit (TypeDesc)                            1: PreinitAll in PreMake (every type the engine asked of,
//                                                                                        every live constructor's, in key order); frozen after
//                                                                                        PreCreate (another type is lazy)
//   made on first read, read by every job  Groups, CanonActive, StateFns                 1: made in PreCreate
//   NoteBlockingWait, the ThreadEscape     (Report; concurrent memos)                    3: Report is Later; the escape's memos are concurrent and
//   queries                                                                              pure functions of the frozen solution
//   facts merged (LowerMerge)              Facts.Merge (the method's summary)            3: every job's summary merged before the jobs; an inlined
//                                                                                        callee's merge and direct callees in PlanMethod: Later
//   the solver's units (_units, _taken)    Solver.Peek, Take (MethodDesc)                2: a job reads its own unit (Peek) and plans a copy of its
//                                                                                        frozen body (ImportedMethod.Flat); Take at the join
//   the inliner's prototypes               Inline.ProtoOf (MethodDesc)                   1: MakeProtos before the jobs (callees first over the call
//                                                                                        graph's components; none inlines a callee of its own
//                                                                                        component), read only in the jobs
//   the set pool                           ProgramSolution.Pool                          3: one per worker while the jobs run (WorkerPools); sets are
//                                                                                        equal by content
//   the plan's memos in the solution      PlanMethod -> the solution (part five, below)   3 or the job's own: frozen in the freeze stage, or filled in
//                                                                                        the job's layer (JobLayer); each row below
//   the held bodies                        Solver's units (FlatBody)                     3: frozen; a job plans a copy (FBody.Thaw); the held body
//                                                                                        stays as the solve saw it for every other job's reads (the
//                                                                                        escape's empty-array statics and a held body's flow on a
//                                                                                        miss of the frozen entries, the keepers' lend on a miss)
//   counters                               PhaseLog.Lowered, the T.Lower* timers,        3: Interlocked, or under a lock (FunctionLowering.Plan's
//                                          Inline's, GuardedDevirt's                     stats): sums
//   late imports, the wave logs, replay    Solver.Late, NeedLog, ParallelLowering.cs     DELETED
//
// The solution's memos a job's plan reaches (ME-C.1 part five). The freeze stage (ProgramSolution.FreezeForJobs, after the signatures,
// PhaseLog "Solve: plan facts") makes what a plan asks about another method; at the jobs' start (ProgramSolution.Jobs) the key table is
// frozen. In a job (JobLayer.Enter in RunJob) a shared memo is only read: an entry the job computes goes into the job's own layer, made from
// frozen inputs, so its value is what it would be if computed right after the freeze, whatever ran before or beside the job.
//
//   memo                                   key            reads                              asked by   treatment
//   -------------------------------------  -------------  ---------------------------------  ---------  -------------------------------------
//   KeyTable ids                           MemKey         -                                  all        frozen at the jobs' start; a job's new
//                                                                                                       key is its own (ids from the frozen
//                                                                                                       count up, the job's order of asks)
//   owners' FieldKey/ElemKey/KeyProv/      field, type,   the key table                      own+other  shared ones read; the job's in its layer
//   InnerKeys (_fieldKeys, _elemKeys,      key id
//   _keyProv, _inner)
//   owners' AliasesOf (_aliasesOfSlot,     slot key id    every key's canonical shape        own        shape index complete over the frozen keys
//   the shape index)                                                                                    (IndexKeys; answers made before let go);
//                                                                                                       a job's keys in its own index, a job with
//                                                                                                       keys of its own asks afresh
//   owners' plan flow (PlanFlow, PlanContext.Owners) the job's body (a copy)            own        the job's own (a local part of its own;
//                                                                                                       the held body's query flow is never
//                                                                                                       taken in a job)
//   owners' HeldFlow (_askedFlows,         method         the held body (unchanged)          other      in a job made from the held body, the
//   _locals, _queryFlows)                                                                               job's own (no caller in a job today)
//   owners' solve (_methods, _sharedWhy)   -              all held bodies                    all        frozen (FreezeForJobs solves it in every
//                                                                                                       round)
//   ProgramBorrows: slot keys, ref-cast    -              summaries, the key table           all        frozen (ProgramBorrows.Freeze)
//   targets, Unsafe.As, reflection switch
//   ProgramBorrows: call/return effects    method         solved facts                       other      frozen for every method of the solution;
//   (_calls, _returns)                                                                                  a method outside it: the job's layer
//   ProgramBorrows: init-only, destroy     field, type    raw bodies (kept), facts           other      the job's layer (pure functions)
//   ProgramBorrows: FilterMods             -              every method's IL, facts           all        lazy, once under a lock (a set naming a
//                                                                                                       job's key is not kept)
//   the keeper analyses (MayKeep, lend,    method         summaries, held bodies, borrows    other      frozen for every method (Plan.FreezeForJobs,
//   OutKeeps, ReloadPath)                                                                               method-id order: their recursion cut)
//   type sets' alias cache (_aliasCache)   key pair       types, reinterpretations           all        the job's layer; the reinterpretations
//                                                                                                       and FrameKey/LocalKey frozen
//   site tokens' queries (TokFieldHolds,   field, type    the token solve's state            all        concurrent memo of a frozen value: the
//   TokElementsHold(Exact))                                (frozen: FreezeTokReads)                     token state frozen in the freeze stage
//                                                                                                       (FreezeReads), read in place on the
//                                                                                                       asking thread (TokRead: the mode per
//                                                                                                       thread, no swap of the store); its
//                                                                                                       lazy caches in the job's layer
//   TokSlotHolds, CloneSlotHolds           token, key     the token state (makes variables)  solve      not on a job's path (the groups' solve,
//                                                                                                       the handoff proof); TokScope asserts it
//   type sets' frozen reads (HoldsSet,     key            the frozen state (FreezeReads)     all        concurrent memo of a frozen value; in a
//   ElementsHoldExactSet; FieldHolds ...)                                                               job no lock, its caches (cones, exact,
//                                                                                                       Real, alias ids) in the job's layer
//   SiteTokens _fresh/_usersOf/            method,        held bodies                        solve      not on a job's path (the token solve's
//   _paramNoEscape, CloneTokens _shapes/   (method, k)                                                  registration, flow and audit): an
//   _paramReadOnly/_nodeById, TypeSets                                                                  assertion at the write (AssertShared)
//   _paramStores/_passThrough
//   the owners' Gate, Unions               -              -                                  all        a job takes no Gate (OwnerFacts.Lock: its
//                                                                                                       flows, keys, entries and sets its own);
//                                                                                                       Unions (equal key lists, a value equal
//                                                                                                       by content) in the job's layer
//   ThreadEscape: closures, classes,       -              frozen in ThreadEscape.Freeze      all        frozen (the embedded structs and literal
//   worker statics, monitor-local tokens                  (made in the freeze stage)                    tokens made there too); the class and
//   (_fieldClass, _elemClass, empty-array                                                               empty-array caches concurrent memos of
//   statics)                                                                                            pure functions of frozen facts; the
//                                                                                                       tests' notes Later
//   Handoff's index and proof              -              frozen (Handoff.Freeze)            all        frozen (OpAt, ClearIdOf read only)
//   the group facts (GroupFactsAdapter)    -              the groups' solve                  all        frozen; _addr, _arrays concurrent memos
//                                                                                                       of pure functions; made in PreCreate
//   the keeper analyses' lock              method         frozen (Plan.FreezeForJobs)        other      frozen; the lock (address-returning
//                                                                                                       methods only) reads the entry
//
// The jobs run on the pool (LowerJobs: Work.Demand, a work list that grows as jobs demand slots; fewer than SerialJobs slots on the
// compile's thread), each with its context set on its thread (RunJob: t_job, LowModule.JobThread, RoundFacts.Current, the job layer; the
// set pool is the worker's by its index), then the join (Join, one thread, the jobs that ran in list order), so the module does not depend
// on the workers or on when a job ran: what a job demands is read from its own output, which depends only on its slot and the frozen
// state, so the set that runs is the same least fixed point in any order. A worker's scratch is reused from job to job (Work.PerWorker:
// the builder's block sets and work list). Every build checks that the module (AddFunction, TableSlot, InlineScope) and the converted
// tables are not written in a job (AssertNotInJob), nor the shared memos of the solution (JobLayer.AssertShared). A slot no job demanded
// is a trap no live code reaches (CheckDemand); functions that ran and end unreferenced (a root no generated part named, a method the
// low passes inlined at every call) are not emitted: the back end's live set (Wasm/WasmModule.cs) drops them.
/// <summary>One job's context and output (ME-C.1 part three): what lowering one method asks of the compilation's shared state is
/// written here, never there, so that the job reads only the frozen state and its own output and the jobs run on any number of
/// workers. At the join (one thread, the jobs in list order) each write is made by the same call the job would have made, in the
/// order the job asked, and what the job holds of it (a function, an address, a position, a scope, a type id, a table slot) is
/// patched in its code: a stand-in object replaced by the real one, a stand-in number (StandBase and up) by the real number.</summary>
sealed class LowJob(int index, MethodDesc m, LowFunction f)
{
    /// <summary>The first stand-in number: positions, scopes and type ids given in a job are this plus the entry's index in Ints.</summary>
    public const int StandBase = 1 << 29;
    public readonly int Index = index;
    public readonly MethodDesc M = m;
    public readonly LowFunction F = f;
    /// <summary>The job's time (Stopwatch ticks) and the bytes it allocated on its thread (IL2NATIVE_IL_PHASES): IL2NATIVE_TIMES reports the
    /// jobs whose function is dead after the low passes' mark.</summary>
    public long Ticks, Bytes;
    // (the context: what the compiler's fields were while one method was lowered at a time)
    public MethodDesc? Compiling;
    public int LoweringPos = -1;
    public (MethodDesc slot, TypeDesc type) DispatchWhy;
    /// <summary>The shared writes, in the order asked, each with the context it was asked in: made at the join.</summary>
    public readonly List<(Action Write, MethodDesc? Compiling, int Pos, (MethodDesc, TypeDesc) Why)> Writes = [];
    /// <summary>The job's stand-in for each key (one per key in a job: the job's code names one object for one thing).</summary>
    public readonly Dictionary<object, object> Stands = [];
    /// <summary>Each stand-in object's real one, and each stand-in number's real number, filled at the join.</summary>
    public readonly Dictionary<object, object> Real = new(ReferenceEqualityComparer.Instance);
    public readonly List<int> Ints = [];
    /// <summary>The symbol of a constant that is a stand-in number (an exception site): its I given at the join.</summary>
    public static readonly object IntMark = new();
    /// <summary>Functions the job made of its own (its filters' functions): added to the module at the join, after its own, in order.</summary>
    public readonly List<LowFunction> Functions = [];
    /// <summary>The real object of a stand-in (itself when it is none): what a write made at the join reads.</summary>
    public T R<T>(T x) where T : class => x != null && Real.TryGetValue(x, out var r) ? (T)r : x;
    public int RInt(int x) => x >= StandBase && x - StandBase < Ints.Count ? Ints[x - StandBase] : x;
}

public sealed partial class IlCompiler
{
    /// <summary>The job running on this thread (null off a job).</summary>
    [ThreadStatic] static LowJob? t_job;
    /// <summary>The job whose writes the join is making (its context is the compiler's while it is joined).</summary>
    LowJob? _joining;
    /// <summary>The context of the method being lowered: the running job's or the joined job's; null outside the jobs.</summary>
    LowJob? JobCtx => t_job ?? _joining;
    /// <summary>A lowering job runs on this thread: shared state is read, never written (Later, Stand).</summary>
    internal static bool InJob => t_job != null;
    /// <summary>The job running on this thread (null off a job): for a maker with a stand-in of its own shape (DictLayoutOf).</summary>
    internal static LowJob? CurrentJob => t_job;

    /// <summary>A write to the compilation's shared state: in a job, made at the join (in the job's order, with the context it was asked in);
    /// else now.</summary>
    internal void Later(Action write)
    {
        if (t_job is { } j) j.Writes.Add((write, j.Compiling, j.LoweringPos, j.DispatchWhy));
        else write();
    }

    /// <summary>A thing made on demand in shared state that the frozen state does not have: in a job, a stand-in (one per key in the job),
    /// the real one made at the join by <paramref name="make"/> (the same call) and put in the stand-in's place in the job's code; else
    /// made now.</summary>
    internal T Stand<T>(object key, Func<T> stand, Func<T> make) where T : class
    {
        if (t_job is not { } j) return make();
        if (j.Stands.TryGetValue(key, out var s)) return (T)s;
        var st = stand();
        j.Stands[key] = st;
        Later(() => j.Real[st] = make());
        return st;
    }

    /// <summary>A number given on demand from shared state (a position, a scope, a type id): in a job a stand-in number, the real one given
    /// at the join by <paramref name="make"/> and patched into the job's code; else given now.</summary>
    internal int StandInt(object key, Func<int> make)
    {
        if (t_job is not { } j) return make();
        if (j.Stands.TryGetValue(key, out var s)) return (int)s;
        int k = j.Ints.Count;
        j.Ints.Add(-1);
        j.Stands[key] = LowJob.StandBase + k;
        Later(() => j.Ints[k] = make());
        return LowJob.StandBase + k;
    }

    /// <summary>At the join, the real object of the joined job's stand-in (what a write made there reads of the job's); else itself.</summary>
    internal T R<T>(T x) where T : class => _joining is { } j ? j.R(x) : x;

    /// <summary>A function made on demand (a runtime helper, a cast): in a job a stand-in of the same name and signature (Stand).</summary>
    internal LowFunction StandFn(object key, string name, LowSig sig, Func<LowFunction> make) => Stand(key, () => new LowFunction(name, sig), make);

    /// <summary>A function per key made on first ask (a struct's, a type's, a signature's: <paramref name="made"/> is its table): the made one
    /// when there is one (the table is only read in a job); in a job a stand-in keyed by (kind, key), whose real one the join makes once per
    /// key (the first asker's (job, ask) order; a later asker's make finds it in the table); else made now.</summary>
    internal LowFunction JobFn<K>(IReadOnlyDictionary<K, LowFunction> made, string kind, K key, string name, LowSig sig, Func<LowFunction> make) where K : notnull
    {
        if (made.TryGetValue(key, out var f)) return f;
        if (!InJob) return make();
        return StandFn((kind, key), name, sig, () => made.TryGetValue(key, out var g) ? g : make());
    }

    /// <summary>A getter's function made on first ask (<paramref name="made"/> its field; <paramref name="make"/> sets it, `_x ??= ...`): in
    /// a job a stand-in (keyed by its name), made at the join.</summary>
    internal LowFunction JobFn(LowFunction? made, string name, LowSig sig, Func<LowFunction> make) =>
        made ?? (InJob ? StandFn(("getter", name), name, sig, make) : make());

    /// <summary>A constant that may be a job's stand-in number (StandInt): marked, so the join gives it (Relocate).</summary>
    internal static Node I32Stand(LowBuilder e, int v)
    {
        var n = e.I32(v);
        if (v >= LowJob.StandBase) n.X = LowJob.IntMark;
        return n;
    }

    /// <summary>An address made on demand (a literal, a static block, a data blob): in a job a stand-in whose address is the real one's.</summary>
    internal IAddress StandAddr(object key, Func<IAddress> make)
    {
        if (t_job is not { } j) return make();
        if (j.Stands.TryGetValue(key, out var s)) return (IAddress)s;
        var sa = new JobAddr();
        j.Stands[key] = sa;
        Later(() => j.Real[sa] = sa.Real = make());
        return sa;
    }

    /// <summary>A job's stand-in address: the real one's, set at the join.</summary>
    sealed class JobAddr : IAddress { public IAddress? Real; public int Address => (Real ?? throw new InvalidOperationException("a job's address read before its join")).Address; }

    /// <summary>The check, in every build: the compilation's shared state is not written in a job (it is written at the join).</summary>
    internal static void AssertNotInJob(string what, string? detail = null)
    {
        if (t_job != null) throw new InvalidOperationException($"shared state written in a lowering job ({what}{detail}): it is written at the join (LowerJobs.cs)");
    }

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
        // (the names, the declarations and the variants' lists made on every core (each reads only the method, the frozen solution and the
        // PDBs), then the functions added here one after the other in the order, as before: the order is the same stable sort, its keys
        // made first)
        var keys = new string[live.Count];
        Il2Native.IL.Ir.Work.Each(live.Count, i => keys[i] = live[i].ToString()!, per: 64);
        var at = new int[live.Count];
        for (int i = 0; i < at.Length; i++) at[i] = i;
        Array.Sort(at, (a, b) => string.CompareOrdinal(keys[a], keys[b]) is int c && c != 0 ? c : a.CompareTo(b));
        var order = new List<MethodDesc>(at.Length);
        foreach (int i in at) order.Add(live[i]);
        Il2Native.IL.Probe.P("pc sort");
        var sol = Solution is { SignaturesComputed: true } s0 && Il2Native.IL.Memory.Pipeline.Planned ? s0 : null;
        // (the solution's lazy parts (its facts, the signatures' state) made here, before the threads ask: the first covered method's variants)
        if (sol != null) foreach (var m in order) if (sol.Covers(m)) { Il2Native.IL.Memory.Signatures.VariantsOf(sol, m); break; }
        var declared = new LowFunction?[order.Count];
        var variants = new List<(Il2Native.IL.Memory.Variant V, LowFunction F)>?[order.Count];
        Il2Native.IL.Ir.Work.Each(order.Count, k =>
        {
            var m = order[k];
            string name = keys[at[k]];
            declared[k] = Declare(m, name, "");
            // (a slot for every variant the solve makes (Signatures.VariantsOf of each covered method, ChooseVariant's only candidates):
            // which of them run is the demand's, LowerJobs)
            if (sol == null || !sol.Covers(m) || !HasOwnIl(m) || Facts.Substitutions.Method(m) != null) return;
            foreach (var v in Il2Native.IL.Memory.Signatures.VariantsOf(sol, m).OrderBy(v => v.Suffix, StringComparer.Ordinal))
                if (v.Kind != Il2Native.IL.Memory.VariantKind.Entry) (variants[k] ??= []).Add((v, Declare(m, name + v.Suffix, v.Suffix)));
        }, per: 64);
        Il2Native.IL.Probe.P("pc declare");
        for (int k = 0; k < order.Count; k++) if (!_functions.ContainsKey(order[k])) MakeFunction(order[k], declared[k]);
        Il2Native.IL.Probe.P("pc makefunction");
        for (int k = 0; k < order.Count; k++)
            if (variants[k] is { } vs)
                foreach (var (v, f) in vs)
                    if (!_variantFns.ContainsKey((order[k], v))) MakeVariant(order[k], v, f);
        Il2Native.IL.Probe.P("pc variants");
        if (_flow != null) PreMake();
        Il2Native.IL.Probe.P("pc premake");
        // (what a job reads that is made on first ask, made here: the group facts, whether shared code is on (CanonActive notes it), the
        // thread runtime's state functions)
        _ = Groups;
        _ = CanonActive;
        if (WantsState && ThreadBuild) StateFns();
        Il2Native.IL.Probe.P("pc groups canon state");
        // (each job's method's lines read and numbered, in the list's order: a job reads them; an inlined callee's that is no job's is
        // numbered at the join, PositionOf)
        ReadPdbs();
        Il2Native.IL.Probe.P("pc readpdbs");
        foreach (var (m, _) in _jobs) PositionOf(m, 0);
        Il2Native.IL.Probe.P("pc positions");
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
        var cctorOwners = new List<TypeDesc>();
        foreach (var n in _flow!.LiveNodes)
            switch (n)
            {
                case Il2Native.IL.Reach.Dataflow.MethodNode { Method: { IsStaticConstructor: true } cc }: cctorOwners.Add(cc.OwningType); break;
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
        PreinitAll(cctorOwners);
        static IEnumerable<T> ByKey<T>(List<T> xs) where T : notnull => xs.Select((x, i) => (X: x, I: i, K: x.ToString()!)).OrderBy(x => x.K, StringComparer.Ordinal).ThenBy(x => x.I).Select(x => x.X);
    }

    /// <summary>A job's ask for a part the frozen program's nodes name that PreMake did not make (its node is not live): the closed world's
    /// error, listed with the scan's gaps; answered with a function that traps.</summary>
    LowFunction JobMiss(Il2Native.IL.Reach.Dataflow.DepNode node, string name, LowSig sig, string what)
    {
        NoteJobMiss(node, what);
        if (_jobMissFns.TryGetValue(node, out var f)) return f;
        // (in a job: made at the join, Stand)
        return StandFn(("job miss", node), name + " (closed miss)", sig, () =>
        {
            if (_jobMissFns.TryGetValue(node, out var g)) return g;
            g = _jobMissFns[node] = Module.AddFunction(name + " (closed miss)", sig);
            new LowBuilder(g).Unreachable();
            return g;
        });
    }
    readonly Dictionary<Il2Native.IL.Reach.Dataflow.DepNode, LowFunction> _jobMissFns = new();

    /// <summary>The miss of a node a job asked for that PreMake did not make, listed once (at the join, in the job's order).</summary>
    void NoteJobMiss(Il2Native.IL.Reach.Dataflow.DepNode node, string what)
    {
        if (_flowMissed.Contains(node)) return;
        Later(() => { if (_flowMissed.Add(node)) FlowMisses.Add((node, _compiling, what + ": not in the frozen live list", true)); });
    }

    /// <summary>Set while the jobs run (LowerJobs): what PreMake makes is only looked up; the generated parts after the jobs still make.</summary>
    bool _inJobs;

    /// <summary>An ask for a function the frozen program does not have (no live method, no variant the solve made): the closed world's
    /// error, listed with the scan's other gaps; answered with a function that traps, so that lowering lists every such ask.</summary>
    LowFunction ClosedMiss(MethodDesc m, string what)
    {
        // (in a job: listed and made at the join, the job's stand-in in its place)
        if (InJob) return StandFn(("closed miss", m, what), m.ToString() + " (closed miss)", Sig(m), () => ClosedMiss(m, what));
        var node = new Il2Native.IL.Reach.Dataflow.MethodNode(m);
        if (_flowMissed.Add(node)) FlowMisses.Add((node, _compiling, what + ": not in the frozen live list", true));
        var f = Module.AddFunction(m.ToString() + " (closed miss)", Sig(m));
        new LowBuilder(f).Unreachable();
        return f;
    }

    /// <summary>The jobs, after their facts are merged and the inliner's prototypes made: on the pool, each reading only what is frozen,
    /// its own output and layer and its worker's scratch (the memo table above); then the join, one thread, in list order.</summary>
    void LowerJobs()
    {
        int typeOfs = _typeOfOrder.Count;
        // (every job's facts (its specialised body's summary) merged before the first job, in list order: a job reads the merged facts
        // of all, never those of the jobs before it alone. A variant's summary is its entry's (merged again it changes nothing))
        long tm = PhaseLog.Start();
        if (_solver != null)
            foreach (var (m, f) in _jobs)
                if (f.Variant == null && _solver.Peek(m)?.Summary is { } sum) Facts.Merge(sum);
        PhaseLog.End(PhaseLog.T.LowerMerge, tm);
        Il2Native.IL.Probe.P("lw merge");
        // (the inliner's prototypes, before any job changes its held body in place: the jobs only read them)
        MakeInlinePrototypes();
        Il2Native.IL.Probe.P("lw prototypes");
        // (RuntimeType's layout, which typeof(T) asks (PreallocatedType): made here, not by the first job that asks)
        _ = RtLayout();
        Il2Native.IL.Probe.P("lw rtlayout");
        _inJobs = true;
        // (the slots: every function a job may lower, made in PreCreate; a job's output names a slot by its function)
        int count = _jobs.Count;
        // (a slot's number on its function: JobSlot)
        for (int i = 0; i < count; i++) _jobs[i].F.JobSlot = i;
        var roots = JobRoots();
        Il2Native.IL.Probe.P("lw roots");
        Solution?.Jobs(true); // (the key table frozen (a job's new keys are its own), a set pool per worker while the jobs run)
        var jobs = new LowJob?[count];
        try
        {
            Il2Native.IL.Probe.P("lw jobs on");
            var view = Il2Native.IL.Reach.RoundFacts.Current;
            long tw = PhaseLog.Start();
            // (demand-driven: the roots run, and each job demands the slots its code names (Demands); the jobs that run are the least set
            // closed under that from the roots. A job reads only what is frozen, its own output and layer, and its worker's scratch and set
            // pool, so what it demands and what the join reads do not depend on the order the jobs ran in, nor on which others ran. A short
            // list on this thread)
            _jobRan = Il2Native.IL.Ir.Work.Demand(count, roots, (i, demand) =>
            {
                var j = jobs[i] = new LowJob(i, _jobs[i].M, _jobs[i].F);
                long _pt = Il2Native.IL.Probe.T0();
                RunJob(j, view);
<<<<<<< HEAD
                Demands(j, demand);
=======
                if (_pt != 0 && Il2Native.IL.Probe.Ms(System.Diagnostics.Stopwatch.GetTimestamp() - _pt) is var _pms && _pms > 10) Il2Native.IL.Probe.Rec($"LJ	{Il2Native.IL.Probe.Now:F1}	{_pms:F1}	{i}	{j.Writes.Count}	{_jobs[i].M}");
                Demands(j, slotOf, demand);
>>>>>>> 2c83ccb0 (PROBE: R4.21 marks: pre-create, lower, lower parts, generate late, back end; the demand list's busy workers)
            }, serial: count < SerialJobs);
            PhaseLog.End(PhaseLog.T.LowerJobs, tw);
            Il2Native.IL.Probe.P("lw demand");
            Solution?.Jobs(false);
            // (the join: one thread, the jobs that ran in list order, each job's writes in the order it asked)
            long tj = PhaseLog.Start();
            var ran = new List<LowJob>(count);
            foreach (var j in jobs) if (j != null) { Join(j); ran.Add(j); }
            Il2Native.IL.Probe.P("lw join");
            AddJobFunctions(ran);
            Il2Native.IL.Probe.P("lw addjobfns");
            // (a slot no job demanded: a trap, which no live code reaches (CheckDemand))
            for (int i = 0; i < count; i++) if (jobs[i] == null) { var f = _jobs[i].F; f.ResetBody(); new LowBuilder(f).Unreachable(); }
            if (s_jobTimes) JobTimes = Enumerable.Range(0, count).Select(i => (_jobs[i].F, _jobs[i].F.Variant != null, jobs[i] is { } x ? x.Ticks : 0, jobs[i] is { } y ? y.Bytes : 0, jobs[i] != null)).ToArray();
            PhaseLog.End(PhaseLog.T.LowerJoin, tj);
            Il2Native.IL.Probe.P("lw traps");
        }
        finally { _inJobs = false; Solution?.Jobs(false); }
        // (the join: the types whose Type object the jobs made, in key order, not the order the jobs asked in (a set's adds; the
        // activation candidates read the list))
        _typeOfOrder.Sort(typeOfs, _typeOfOrder.Count - typeOfs, Comparer<TypeDesc>.Create((a, b) => string.CompareOrdinal(a.ToString(), b.ToString())));
        PhaseLog.Mark($"r{_round} lower");
    }

    static readonly string? s_why = Environment.GetEnvironmentVariable("IL2NATIVE_IL_WHY") is { Length: > 0 } why0 ? why0 : null;

    /// <summary>One job: a method's specialised body (or a variant's own import), guarded devirtualization and if-conversion, its plan
    /// (the high inliner reads its callees' specialised bodies), then lowering into its function. Outside a job no method is being
    /// compiled (what is reached then is reached by the generated code: ProgramFacts.MarkIndirect).</summary>
    void RunJob(LowJob j, Il2Native.IL.Reach.Dataflow.IFactView? view)
    {
        long t0 = PhaseLog.Start(), a0 = t0 != 0 ? GC.GetAllocatedBytesForCurrentThread() : 0;
        // (the job's context on its thread: the job (t_job, the module's debug check), the final view (RoundFacts.Current is per thread, as
        // Specialise sets it), the job layer; the worker's set pool is chosen by its index, ProgramSolution.Pool)
        var had = Il2Native.IL.Reach.RoundFacts.Current;
        Il2Native.IL.Reach.RoundFacts.Current = view;
        t_job = j; Il2Native.IL.Ir.LowModule.JobThread = true;
        Il2Native.IL.Memory.JobLayer.Enter(); // (the solution's memos: read shared, filled in the job's own layer)
        // (the hashes of the nodes the job makes (its body's copy, its plan's, its lowering's) from the job's own seed, not from what the
        // worker ran before: HashSeq.Seed)
        int seq = Il2Native.IL.Ir.HashSeq.Seed(unchecked(Il2Native.IL.Reach.ProgramFacts.SpecialisedSeed(j.M) * 31 + (VariantOf(j.F, out var jv) ? (int)jv.Kind * 65599 + (int)jv.Mask + 1 : 0)));
        try { LowerJobCore(j.M, j.F); }
        finally
        {
            Il2Native.IL.Ir.HashSeq.Restore(seq);
            Il2Native.IL.Memory.JobLayer.Exit(); j.Compiling = null; t_job = null; Il2Native.IL.Ir.LowModule.JobThread = false;
            Il2Native.IL.Reach.RoundFacts.Current = had;
            if (t0 != 0) { j.Ticks = System.Diagnostics.Stopwatch.GetTimestamp() - t0; j.Bytes = GC.GetAllocatedBytesForCurrentThread() - a0; }
            PhaseLog.End(PhaseLog.T.LowerMethod, t0);
        }
    }

    static readonly bool s_jobTimes = Environment.GetEnvironmentVariable("IL2NATIVE_TIMES") == "1";
    /// <summary>Each slot's function, whether it is a variant's, its job's time and bytes, whether it ran (IL2NATIVE_TIMES: ReportDeadJobs).</summary>
    (LowFunction F, bool Variant, long Ticks, long Bytes, bool Ran)[]? JobTimes;
    /// <summary>Which slots (by index in _jobs) ran: the demand's least fixed point (LowerJobs).</summary>
    bool[]? _jobRan;
    /// <summary>IL2NATIVE_TIMES: why each root is one (JobRoots).</summary>
    string?[]? _rootWhy;
    double _rootsMs;

    /// <summary>The slots that run without a caller in lowered code: every method's own function that something other than a call in a
    /// job's method reaches, or that the module's facts make live. Read from what makes a function live at the low passes' start
    /// (LowModule.MarkDead: exports, the table's roots, the runtime's functions by name, and what a live function's code names) and from
    /// what the generated parts (the join's makers and the late generation) can name: each such ask is of a method the fixed point marked
    /// for it, by an edge that is not a job's call (a slot's implementation, a canonical slot's case, a reflected member or its thunk, a
    /// static constructor, a native server, an object-marks hook, the engine's own roots), or of a function pointer's target (a delegate's
    /// thunk, made at the join). The rest are reached only by a call in a job's method (the fixed point's "call" edges and the calls the facts
    /// put in its place), so a job that emits the call demands them; a variant is chosen only at a job's direct call (FunctionLowering.Direct).
    /// A slot the rule leaves out and live code names is the compile's error (CheckDemand).</summary>
    List<int> JobRoots()
    {
        long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
        int count = _jobs.Count;
        var why = s_jobTimes ? new string?[count] : null;
        var roots = new List<int>();
        HashSet<MethodDesc>? called = null, otherwise = null, pointers = null;
        var firstWhy = why != null ? new Dictionary<MethodDesc, string>() : null;
        if (_flow != null)
        {
            var entryJob = new HashSet<MethodDesc>();
            foreach (var (m, f) in _jobs) if (f.Variant == null) entryJob.Add(m);
            called = []; otherwise = [];
            if (why != null)
                foreach (var (from, to, reason) in _flow.LiveEdges)
                    Edge(from, to, reason, called, otherwise);
            else
            {
                // (the edges in parts on every core, each part's two sets its own, then the sets' union: only membership is read)
                const int size = 2048;
                int parts = _flow.LiveEdgeParts(size);
                var partCalled = new HashSet<MethodDesc>[parts + 1];
                var partOther = new HashSet<MethodDesc>[parts + 1];
                Il2Native.IL.Ir.Work.Each(parts + 1, k =>
                {
                    HashSet<MethodDesc> c = [], o = [];
                    _flow.LiveEdgesOf(k - 1, size, (from, to, reason) => Edge(from, to, reason, c, o));
                    partCalled[k] = c; partOther[k] = o;
                }, per: 1);
                for (int k = 0; k <= parts; k++) { called.UnionWith(partCalled[k]); otherwise.UnionWith(partOther[k]); }
            }
            void Edge(Il2Native.IL.Reach.Dataflow.DepNode? from, Il2Native.IL.Reach.Dataflow.DepNode to, string reason, HashSet<MethodDesc> called, HashSet<MethodDesc> otherwise)
            {
                if (to is Il2Native.IL.Reach.Dataflow.MethodNode { Method: var tm })
                {
                    if (from is Il2Native.IL.Reach.Dataflow.MethodNode { Method: var fm } && entryJob.Contains(fm) && reason is "call" or "call the facts introduced" or "fact-guarded replacement") called.Add(tm);
                    else if (otherwise.Add(tm) && why != null) firstWhy![tm] = ShortReason(reason);
                }
            }
            pointers = [];
            if (_solver != null) foreach (var sum in _solver.ReachedSummaries()) foreach (var fm in sum.FunctionPointers) pointers.Add(fm);
        }
        for (int i = 0; i < count; i++)
        {
            var (m, f) = _jobs[i];
            if (f.Variant != null) continue;
            string? r =
                called == null ? "no fixed point" :
                f.Exports.Count > 0 ? "export" : f.TableRoot ? "table root" : Il2Native.IL.Ir.LowModule.RuntimeRoot(f.Name) ? "runtime name" :
                m == _entryMethod ? "entry" : m.IsStaticConstructor ? "static constructor" : pointers!.Contains(m) ? "function pointer" :
                otherwise!.Contains(m) ? "reached other than by a call" : !called.Contains(m) ? "no edge" : null;
            if (r == null) continue;
            roots.Add(i);
            if (why != null) why[i] = r == "reached other than by a call" ? firstWhy![m] : r;
        }
        _rootWhy = why;
        _rootsMs = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        return roots;
    }

    /// <summary>IL2NATIVE_TIMES: an edge's reason without its subject.</summary>
    static string ShortReason(string reason)
    {
        int on = reason.IndexOf(" on ", StringComparison.Ordinal);
        var r = on > 0 ? reason[..on] : reason;
        int p = r.IndexOf(" (", StringComparison.Ordinal);
        return p > 0 ? r[..p] : r.StartsWith("open method definition", StringComparison.Ordinal) ? "open method definition" : r;
    }

    /// <summary>What a job demands: every slot its code names (its function's and its own functions' calls and function constants), as the
    /// join will leave them (a slot is PreCreate's object, never a stand-in).</summary>
    static void Demands(LowJob j, Action<int> demand)
    {
        Scan(j.F);
        foreach (var f in j.Functions) Scan(f);
        void Scan(LowFunction f)
        {
            if (f.Body is not { } b) return;
            foreach (var blk in b.Blocks)
            {
                foreach (var n in blk.Phis) if (n.X is LowFunction { JobSlot: >= 0 and var k }) demand(k);
                foreach (var n in blk.Code) if (n.X is LowFunction { JobSlot: >= 0 and var k }) demand(k);
            }
        }
    }

    /// <summary>The check at the low passes' start, in every build: no function live there is a slot whose job did not run (its trap).</summary>
    void CheckDemand(bool[]? live = null)
    {
        if (_jobRan is not { } ran) return;
        List<string>? missed = null;
        Dictionary<LowFunction, int>? index = null;
        if (live != null) { index = new(); for (int i = 0; i < Module.Functions.Count; i++) index[Module.Functions[i]] = i; }
        for (int i = 0; i < ran.Length; i++)
        {
            var f = _jobs[i].F;
            if (ran[i] || (index != null ? !live![index[f]] : f.Dead)) continue;
            (missed ??= []).Add(f.Name);
        }
        if (missed != null)
            throw new InvalidOperationException($"{missed.Count} function(s) live code names were never demanded, so never lowered (a root JobRoots leaves out, LowerJobs.cs): {string.Join("; ", missed.Take(10))}");
    }

    /// <summary>IL2NATIVE_TIMES: the slots, the jobs that ran, and those whose function is dead at the low passes' start (LowModule.MarkDead)
    /// or after them (the back end's mark), by cause.</summary>
    void ReportDeadJobs()
    {
        if (JobTimes is not { } jt) return;
        int run = 0, runVar = 0, dead = 0, deadVar = 0, vars = 0, roots = 0; long all = 0, deadT = 0, allB = 0, deadB = 0;
        var live = Module.Reachable();
        var index = new Dictionary<LowFunction, int>();
        for (int i = 0; i < Module.Functions.Count; i++) index[Module.Functions[i]] = i;
        var refd = new HashSet<LowFunction>();
        foreach (var f in Module.Functions)
            if (f.Dead && f.Body is { } body)
                foreach (var b in body.Blocks) { foreach (var n in b.Phis) if (n.X is LowFunction g) refd.Add(g); foreach (var n in b.Code) if (n.X is LowFunction g) refd.Add(g); }
        var cats = new SortedDictionary<string, (int N, double Ms)>(StringComparer.Ordinal);
        int afterPasses = 0; double afterMs = 0;
        double ms(long t) => t * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        for (int i = 0; i < jt.Length; i++)
        {
            var (f, v, t, by, r) = jt[i];
            if (v) vars++;
            if (_rootWhy?[i] != null) roots++;
            if (!r) continue;
            run++; all += t; allB += by; if (v) runVar++;
            if (!f.Dead)
            {
                if (index.TryGetValue(f, out int k) && !live[k] && f.ForwardTo == null) { afterPasses++; afterMs += ms(t); }
                continue;
            }
            dead++; deadT += t; deadB += by; if (v) deadVar++;
            string cat = (_rootWhy?[i] is { } w ? "root (" + w + ")" : v ? "demanded variant" : "demanded") + (refd.Contains(f) ? ", named by dead functions only" : ", named by none");
            var c = cats.GetValueOrDefault(cat);
            cats[cat] = (c.N + 1, c.Ms + ms(t));
        }
        Console.Error.WriteLine($"      jobs: {run} ({runVar} variants) run of {jt.Length} slots ({vars} variants, {roots} roots in {_rootsMs:F0} ms), {ms(all):F0} ms, {allB >> 20} MB; dead after lowering: {dead} ({deadVar} variants), {ms(deadT):F0} ms, {deadB >> 20} MB; live then, dead after the low passes: {afterPasses}, {afterMs:F0} ms; module functions {Module.Functions.Count}");
        foreach (var (k, c) in cats.OrderByDescending(x => x.Value.N)) Console.Error.WriteLine($"        {c.N} ({c.Ms:F0} ms) {k}");
    }

    /// <summary>Below this many jobs they run on the compile's thread, in list order: posting them costs more than they take.</summary>
    const int SerialJobs = 8;

    /// <summary>A job's writes made, in the order it asked, each in the context it was asked in (the method, the line, the dispatch); then
    /// its code patched: each stand-in object replaced by its real one, each stand-in number by its real number, each table slot given.</summary>
    void Join(LowJob j)
    {
        _joining = j;
        try
        {
            // (read in place: no copy of each entry, as the list's enumerator made)
            foreach (ref readonly var w in System.Runtime.InteropServices.CollectionsMarshal.AsSpan(j.Writes))
            {
                j.Compiling = w.Compiling; j.LoweringPos = j.RInt(w.Pos); j.DispatchWhy = w.Why;
                w.Write();
            }
        }
        finally { _joining = null; }
        Relocate(j, j.F);
        foreach (var f in j.Functions) Relocate(j, f);
    }

    /// <summary>A job's function with its stand-ins replaced (Join): in the nodes' positions, scopes, symbols (a function, an address, a
    /// global, a type id) and table slots (a function's constant: given in the job's code order), and in its stable statics.</summary>
    void Relocate(LowJob j, LowFunction f)
    {
        if (j.Real.Count == 0 && j.Ints.Count == 0 && !HasSlots(f)) return;
        if (f.Body is { } b)
            foreach (var blk in b.Blocks)
            {
                foreach (var n in blk.Phis) Fix(n);
                foreach (var n in blk.Code) Fix(n);
            }
        if (f.StableStatics is { } ss && j.Real.Count > 0)
        {
            var fixedSs = new Dictionary<object, object?>(ReferenceEqualityComparer.Instance);
            foreach (var (k, v) in ss) fixedSs[j.R(k)] = v == null ? null : j.R(v);
            f.StableStatics = fixedSs;
        }

        void Fix(Node n)
        {
            if (n.Pos >= LowJob.StandBase) n.Pos = j.RInt(n.Pos);
            if (n.Scope >= LowJob.StandBase) n.Scope = j.RInt(n.Scope);
            switch (n.X)
            {
                case null: break;
                case var o when ReferenceEquals(o, LowJob.IntMark): n.I = j.RInt((int)n.I); n.X = null; break;
                case TypeIdRef r when r.Id >= LowJob.StandBase: { int id = j.RInt(r.Id); n.I = id; n.X = TypeIdRef.Of(id); break; }
                case LowFunction lf:
                {
                    var rf = j.R(lf);
                    n.X = rf;
                    if (n.Op == Opc.Const && n.I == -1) n.I = Module.TableSlot(rf); // (Builder.I32Fn in a job: the slot given here)
                    break;
                }
                default: n.X = j.R(n.X); break;
            }
        }
    }

    /// <summary>A function's code holds a table slot not given yet (Builder.I32Fn in a job).</summary>
    static bool HasSlots(LowFunction f)
    {
        if (f.Body is not { } b) return false;
        foreach (var blk in b.Blocks) foreach (var n in blk.Code) if (n.Op == Opc.Const && n.I == -1 && n.X is LowFunction) return true;
        return false;
    }

    /// <summary>The jobs' own functions (their filters) put in the module right after the job's function, in the job's order; the module's
    /// order numbers given again (LowFunction.Order: creation order, a tie-breaker).</summary>
    void AddJobFunctions(List<LowJob> jobs)
    {
        Dictionary<LowFunction, List<LowFunction>>? after = null;
        foreach (var j in jobs) if (j.Functions.Count > 0) (after ??= new())[j.F] = j.Functions;
        if (after == null) return;
        var list = new List<LowFunction>(Module.Functions.Count + after.Values.Sum(x => x.Count));
        foreach (var f in Module.Functions) { list.Add(f); if (after.TryGetValue(f, out var fs)) list.AddRange(fs); }
        Module.Functions.Clear();
        Module.Functions.AddRange(list);
        for (int i = 0; i < list.Count; i++) list[i].Order = i;
    }

    /// <summary>A function of the job's own (a filter's): in a job kept in its output and put in the module at the join, after the job's
    /// function (AddJobFunctions); else added now.</summary>
    internal LowFunction JobFunction(string name, LowSig sig)
    {
        if (t_job is not { } j) return Module.AddFunction(name, sig);
        var f = new LowFunction(name, sig);
        j.Functions.Add(f);
        return f;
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
        // (the specialised body the load holds. A variant lowers a plain copy of it (below): the same body a specialised import of the method
        // gives, made once in Specialise (R1: no import after the freeze, counted at the join of CompileClosed))
        bool isVariant = VariantOf(f, out var variant);
        // (a job takes only its own unit: read here (Peek), released at the join (Solver.Take, and its body let go), so the solver's tables and
        // the held body another job's reads see do not change while the jobs run)
        var u = _solver?.Peek(m);
        if (isVariant && u?.Flat == null) u = ImportMethod(m);
        if (!isVariant && u != null) { var solver = _solver!; Later(() => solver.Take(m)); }
        // (a live method the load holds no unit of: one without IL (IReachHost.Import's NoIl: a runtime-implemented member, string's
        // constructors), whose function lowering makes all the same: its own import here, a function of the method and the frozen facts)
        if (u == null && _flow != null && _flow.IsLive(new Il2Native.IL.Reach.Dataflow.MethodNode(m))) u = ImportMethod(m);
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
            if (DelegateAsyncInvoke(m))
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
            // (the specialised body is frozen and kept for the whole compile, every other job's reads (FlatBody, the memos over another
            // method's body): the job plans a copy of it (FBody.Thaw), the held body's for the owners' flow (HeldFrom). A variant's is a plain
            // copy: not the held body's for that flow (its entry is not the one the solve saw))
            var flat = u.Flat!.Thaw(held: !isVariant);
            long ts = PhaseLog.Start();
            var tested = GuardedDevirt.Run(flat, Solution); // (a call over a few classes: exact tests and direct calls, the dispatch the last case)
            IfConversion.Run(flat); // (a branch around a few number operations is a select; after the plugins read the branches)
            PhaseLog.End(PhaseLog.T.LowerShape, ts);
            long tp = PhaseLog.Start();
            var plan = PlanMethod(m, flat, variant);
            PhaseLog.End(PhaseLog.T.LowerPlan, tp);
            // (lowering reads the planned body and the plan's tables by node; the copy goes back after)
            if (s_dump != null && m.ToString().Contains(s_dump)) Console.Error.WriteLine($"== {m}\n{flat.Dump()}");
            long tl = PhaseLog.Start();
            try { new FunctionLowering(this, flat, plan, tested, f).Run(); }
            finally { flat.Release(); }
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
