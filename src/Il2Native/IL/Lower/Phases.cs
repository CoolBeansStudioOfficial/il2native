#nullable enable
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Reach.Dataflow;
using Internal.IL;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// The phase split (CompileClosed, ClosedPath.cs: LoadPhase, SolvePhase, LowerPhase): what the load
// phase asks of the compiler (IReachHost), a method's import with no effect on the module, and a method's plan with
// the ownership hooks (Memory/Plan.cs, Ir/Inline.cs, Memory/Canon.cs, Memory/Verify.cs) between the solve and lowering.
public sealed partial class IlCompiler : IReachHost
{
    /// <summary>The compile's kept raw bodies (ME-B.1): the engine's host makes them, the compiler that solves and lowers reads the same
    /// table (CompileClosed hands it over), so a raw body is imported once per compile.</summary>
    internal KeptBodies Kept = new();
    KeptBodies Il2Native.IL.Reach.Dataflow.IDataflowHost.KeptBodies => Kept;

    /// <summary>The functions FunctionFor makes without IL (an array's method, a delegate's Invoke, an import; a P/Invoke or an internal
    /// call is the runtime's method that serves it): nothing to import.</summary>
    static bool NoIl(MethodDesc m)
    {
        if (m is ArrayMethod) return true;
        var typical = m.GetTypicalMethodDefinition();
        if (IsDelegateInvoke(m) && typical is EcmaMethod { IsRuntimeImplemented: true }) return true;
        return typical is EcmaMethod em && (em.IsPInvoke || em.IsInternalCall || em.HasCustomAttribute("Il2Native.Runtime", "ImportAttribute"));
    }

    KeptBody? Il2Native.IL.Reach.Dataflow.IDataflowHost.Kept(MethodDesc m) => NoIl(m) ? null : Kept.Get(m, RawImport);
    FBody? IReachHost.RawBody(MethodDesc m) => RawFlat(m);
    /// <summary>The kept raw body, flat and frozen (the constant propagation's, PureCalls, the solve's readers), or null.</summary>
    FBody? RawFlat(MethodDesc m) => NoIl(m) ? null : Kept.Get(m, RawImport).Flat;

    /// <summary>A method's raw import (ProgramFacts.ImportRaw: no fact read), with its IL or why there is none; a failure is kept for
    /// lowering to rethrow where the method is lowered. Made once per method (KeptBodies).</summary>
    KeptBody RawImport(MethodDesc m)
    {
        var k = new KeptBody(m);
        // (IL2NATIVE_SIZE_CUT=text|text..., a measurement aid only, it changes behaviour: each method whose name contains
        // one of the texts has no body (it traps), so what only it reached is not emitted)
        if (s_sizeCut != null && m.ToString() is { } mn && s_sizeCut.Any(c => mn.Contains(c, System.StringComparison.Ordinal))) return k;
        try
        {
            var typical = m.GetTypicalMethodDefinition() as EcmaMethod;
            MethodIL? il = typical != null ? EcmaMethodIL.Create(typical) : null;
            // (System.Runtime.CompilerServices.Unsafe's methods are the compiler's: a call is expanded where it is made, and the
            // function of one, for a method group or a function pointer, has NativeAOT's body for it: UnsafeIntrinsics.cs)
            if (typical is { OwningType: MetadataType { Name: var _ } uo } && uo.GetName() == "Unsafe" && uo.GetNamespace() == "System.Runtime.CompilerServices" && uo.Module == _ctx.SystemModule
                && Internal.IL.Stubs.UnsafeIntrinsics.EmitIL(typical) is { } uil) il = uil;
            if (il != null && m != typical) il = new InstantiatedMethodIL(m, il);
            // ([UnsafeAccessor]: a body made for the instantiation)
            il ??= UnsafeAccessors.Body(m);
            // (a reflection record's thunk: ReflectionThunk.cs)
            il ??= (m as Internal.IL.Stubs.ILStubMethod)?.EmitIL();
            k.Il = il;
        }
        catch (System.Exception e) when (ThrowingBodies.Applies(e)) { k.Il = ThrowingBodies.Body(m, e); k.Throws = e.Message; }
        catch (System.Exception e) { k.Error = ExceptionDispatchInfo.Capture(e); k.ErrorBeforeImport = true; return k; }
        if (k.Il == null) return k;
        // (an ILLink substitution: the stub is the body, nothing is imported)
        if (Facts.Substitutions.Method(m) is not null) { k.Substituted = true; return k; }
        // (the node hashes from the method's own seed: the body is the same whichever thread makes it first, HashSeq.Seed)
        int seq = Il2Native.IL.Ir.HashSeq.Seed(m.GetHashCode());
        // (the flat body the scan, the specialisation and the solve read)
        try { k.Flat = Facts.ImportRaw(m, k.Il); }
        catch (System.Exception e) when (k.Throws == null && ThrowingBodies.Applies(e))
        {
            // (IL .NET refuses: the body that throws what .NET throws, ThrowingBodies.cs)
            k.Il = ThrowingBodies.Body(m, e); k.Throws = e.Message; k.Flat = null;
            try { k.Flat = Facts.ImportRaw(m, k.Il); }
            catch (System.Exception e2) { k.Error = ExceptionDispatchInfo.Capture(e2); k.Flat = null; }
        }
        catch (System.Exception e) { k.Error = ExceptionDispatchInfo.Capture(e); k.Flat = null; }
        finally { Il2Native.IL.Ir.HashSeq.Restore(seq); }
        return k;
    }

    /// <summary>A method specialised to this compiler's facts (ME-B.2: after the freeze, the final view): its kept raw body solved under
    /// them and imported once more directed by the decisions (ProgramFacts.Specialise), summarized, with nothing written to the module
    /// or to this round's facts. A failure is kept for lowering to rethrow where the method is lowered.</summary>
    ImportedMethod ImportMethod(MethodDesc m)
    {
        var k = Kept.Get(m, RawImport);
        var u = new ImportedMethod(m) { Il = k.Il, Throws = k.Throws, Error = k.Error, ErrorBeforeImport = k.ErrorBeforeImport, Substituted = k.Substituted };
        if (k.Flat is not { } raw || k.Il is not { } il) return u;
        Kept.CountSpecialised();
        // (the specialised body's node hashes from the method's own seed: the same body on any worker, HashSeq.Seed; a different seed from
        // the raw body's, whose nodes it shares no set with)
        int seq = Il2Native.IL.Ir.HashSeq.Seed(Il2Native.IL.Reach.ProgramFacts.SpecialisedSeed(m));
        try
        {
            // (the engine's last evaluation of the method, its solve under the final cells: taken, so its arrays go once read, KeptBody.TakeLast)
            Facts.Specialise(m, il, raw, this, k.TakeLast(), Kept, out var summary, out u.Facts, out u.Flat);
            u.Summary = summary;
        }
        catch (System.Exception e) { u.Error = ExceptionDispatchInfo.Capture(e); }
        finally { Il2Native.IL.Ir.HashSeq.Restore(seq); }
        return u;
    }

    static readonly string[]? s_sizeCut = System.Environment.GetEnvironmentVariable("IL2NATIVE_SIZE_CUT") is { Length: > 0 } cut ? cut.Split('|') : null;

    ImportedMethod? IReachHost.Import(MethodDesc m) => NoIl(m) ? null : ImportMethod(m);

    bool IReachHost.LoweredInline(MethodDesc m)
    {
        // (called by imports on several threads at once: the answer is a function of m)
        return _inline.GetOrAdd(m, LoweredInline);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, bool> _inline = new();

    bool LoweredInline(MethodDesc m)
    {
        if (m.GetTypicalMethodDefinition() is not EcmaMethod em) return false;
        if (em.HasCustomAttribute("Il2Native.Runtime", "IntrinsicAttribute")) return true;
        if (m.OwningType is not MetadataType ot || ot.Module != _ctx.SystemModule) return false;
        // (Interlocked's Exchange and CompareExchange are expanded only for byte and ushort (TryUpstreamIntrinsic); the other overloads are
        // functions, whose bodies the engine and the solve must see: a body the solve takes for an intrinsic has no caller's address
        // (AddrParamKeys), so its atomics were lowered plain. One rule for the engine's imports and lowering's)
        if (IsUpstreamIntrinsic(m)) return !(ot.GetName() == "Interlocked" && m.GetName() is "Exchange" or "CompareExchange")
            || m.Signature[1].Category is TypeFlags.Byte or TypeFlags.UInt16;
        // (Activation.cs's RuntimeType cases)
        return ot.GetName() == "RuntimeType" && ot.GetNamespace() == "System" && m.GetName() is "CreateInstanceOfT" or "CreateInstanceMono" or "CallDefaultStructConstructor";
    }

    MethodDesc IReachHost.ConstructorTarget(MethodDesc ctor)
    {
        if (ctor.OwningType is not DefType { IsString: true } t) return ctor;
        // (string's constructors are its static Ctor methods, as NewObj lowers them)
        return t.GetMethods().FirstOrDefault(x => x.GetName() == "Ctor" && x.Signature.IsStatic && x.Signature.Length == ctor.Signature.Length
            && Enumerable.Range(0, x.Signature.Length).All(i => x.Signature[i] == ctor.Signature[i])) ?? ctor;
    }

    IEnumerable<MethodDesc> IReachHost.TypeEdges(TypeDesc constructed) => FinalizerOf(constructed) is { } fin ? [fin] : [];

    MethodDesc? IReachHost.Resolve(TypeDesc exact, MethodDesc slot) => Implementation(exact, slot);

    DispatchIndex.Defs IReachHost.DispatchDefs => _dispatchDefs;

    bool IReachHost.FinalRound => FinalRound;

    /// <summary>A method's plan, between the solve and lowering (section 1.2's per-method phase). The naive plan
    /// (Ir/Ownership.cs) only with IL2NATIVE_MEM_NAIVE=1; the planner is the default; IL2NATIVE_MEM_NAIVE=1 always means the naive
    /// plan (the baseline the removal share is measured against).</summary>
    MethodPlan PlanMethod(MethodDesc m, FBody body, Variant entry = default)
    {
        // (a variant's plan is for its own entry: IlCompiler.VariantFor)
        if (!Pipeline.Planned || Solution == null)
        {
            var info0 = Ownership.Run(body);
            if (Borrows.Stats && Solution != null) Borrows.Analyze(new PlanContext(m, body, Solution, entry), info0);
            var naive = MethodPlan.Naive(body, info0); naive.Entry = entry; return naive;
        }
        var ctx = new PlanContext(m, body, Solution, entry) { FinalRound = FinalRound };
        MethodPlan plan;
        if (ctx.FinalRound)
        {
            // (set around the inliner only: a closure left in the thread static held this whole compiler, and with it the round's
            // lowering, through the next round's reach and solve (f449: ~0.3 GB more live per round))
            Inline.PreinitedType = t => Preinit(t) != null;
            try
            {
                // (the step taken before the plan when it is the one the planned body would take: the spliced body is then planned once,
                // not planned, stripped at the splice and planned again: Inline.StepBeforePlan. Not refused (taken, or no site at all), the
                // body is final as to inlining: what inlining left is cleaned up before the plan, which is then made once, ME-S4)
                var site0 = Inline.StepBeforePlan(ctx, CalleeForInline, out var state, out bool refused);
                if (site0 != null) body.Edited();
                if (!refused)
                {
                    bool before = CleanBeforePlan(ctx, Inline.InlinedInto(state));
                    if (site0 != null) Inline.CanonClock.Start();
                    S4Probe.Kind = site0 != null ? 1 : 0;
                    plan = Plan.Build(ctx);
                    S4Probe.Kind = 0;
                    if (site0 != null) Inline.CanonClock.Stop();
                    plan.Entry = entry;
                    if (state != null) Inline.Adopt(plan, state);
                    if (!before) CleanAfterPlan(ctx, plan, promote: false);
                }
                else
                {
                    plan = Plan.Build(ctx); plan.Entry = entry;
                    // (one step does the whole method: Step on its plan after it returns null)
                    if (Inline.Step(ctx, plan, CalleeForInline) is { } site)
                    {
                        body.Edited();
                        bool before = CleanBeforePlan(ctx, Inline.InlinedInto(plan));
                        Canon.Run(ctx, plan, site);
                        if (!before) CleanAfterPlan(ctx, plan, promote: false);
                    }
                    else CleanAfterPlan(ctx, plan, promote: true);
                }
            }
            finally { Inline.PreinitedType = null; body.Edited(); }
            body.Edited();
            // (an inlined callee's facts are the caller's now: recorded as its own lowering would have recorded them. In a job at the join, in
            // the job's order: a job reads the facts merged before the jobs (LowerJobs), where a callee that is a job of its own is merged already)
            foreach (var c in Inline.InlinedInto(plan))
                if (Solution.Summary(c) is { } s)
                    Later(() => { Facts.Merge(s); Facts.AddDirectCallees(m, s.Direct); });
        }
        else { plan = Plan.Build(ctx); plan.Entry = entry; }
        if (Pipeline.Verify) Verify.Check(ctx, plan);
        return plan;
    }

    /// <summary>What inlining left, cleaned up on the body before its plan is made (ME-S4: the plan then made once, where it was made, then
    /// made again after each pass that changed the body):
    /// a local whose address now only goes into its own loads and stores, out of the frame (Ir/SlotPromotion.cs: number and pointer
    /// locals, which no plan node names, so the same before the plan as after it); then a field read twice with no write between, the
    /// second the first (RedundantLoads.cs), over the body as the plan would leave it for that pass: the plan's moved stores made first
    /// (Moves.Prepare, which the plan's own first step finds done) and its keeper takes read where it will put them (Plan.TakeSites).
    /// False, the loads not looked at, when a take depends on the entry the plan will choose for a call: then CleanAfterPlan.</summary>
    static bool CleanBeforePlan(PlanContext ctx, IReadOnlyList<MethodDesc> inlined)
    {
        // (Body.Version bumped after each pass whatever it reports: a planned body is never its solve's again, Plan.Build)
        Il2Native.IL.Ir.SlotPromotion.Run(ctx.Body);
        ctx.Body.Edited();
        Moves.Prepare(ctx);
        if (Plan.TakeSites(ctx, out var take) is not { } sites) return false;
        RedundantLoads.BeforePlan(ctx, inlined, sites, take);
        ctx.Body.Edited();
        return true;
    }

    /// <summary>The same passes on the planned body, the plan made again after each that changed it (a take that depends on the entry
    /// chosen, or a body the inliner's step on its plan left alone: CleanBeforePlan).</summary>
    static void CleanAfterPlan(PlanContext ctx, MethodPlan plan, bool promote)
    {
        if (promote)
        {
            int promoted = Il2Native.IL.Ir.SlotPromotion.Run(ctx.Body);
            ctx.Body.Edited();
            if (promoted > 0) { S4Probe.Kind = 3; Canon.Replan(ctx, plan); S4Probe.Kind = 0; }
        }
        if (RedundantLoads.Run(ctx, plan) > 0) { S4Probe.Kind = 4; Canon.Replan(ctx, plan); S4Probe.Kind = 0; }
        ctx.Body.Edited();
    }

    /// <summary>The inliner's prototypes, made before the jobs (Ir/Inline.cs MakeProtos), around the same hook PlanMethod sets.</summary>
    void MakeInlinePrototypes()
    {
        if (!Pipeline.Planned || Solution == null || !FinalRound) return;
        Inline.PreinitedType = t => Preinit(t) != null;
        try { Inline.MakeProtos(Solution, CalleeForInline); }
        finally { Inline.PreinitedType = null; }
    }

    /// <summary>A callee's planned body for the IR inliner (Ir/Inline.cs) when the solution keeps none: imported (import is
    /// deterministic), a copy of its specialised body planned for the convention the call site uses; null when it is not to be inlined
    /// (no IL, a substitution, a failure).</summary>
    (FBody Body, MethodPlan Plan)? CalleeForInline(MethodDesc callee, Variant variant)
    {
        if (Solution == null || !Solution.Covers(callee)) return null;
        // (a method of a class no object is made of is a trap, not inlined: Dependencies.cs NeverMade)
        if (NeverMade(callee)) return null;
        var u = ImportMethod(callee);
        if (u.Flat == null || u.Error != null) return null;
        var body = u.Flat.Thaw(held: false);
        var ctx = new PlanContext(callee, body, Solution, variant) { FinalRound = FinalRound };
        return (body, Plan.Build(ctx));
    }

    /// <summary>The [UnmanagedCallersOnly(EntryPoint = ...)] methods of the module, with their export names.</summary>
    static IEnumerable<(string Name, MethodDesc Method)> ExportMethods(EcmaModule module)
    {
        foreach (var t in module.GetAllTypes())
        {
            if (t.HasInstantiation) continue;
            foreach (var x in ExportMethodsOf(t)) yield return x;
        }
    }

    /// <summary>The [UnmanagedCallersOnly(EntryPoint = ...)] methods of one type.</summary>
    static IEnumerable<(string Name, MethodDesc Method)> ExportMethodsOf(TypeDesc t)
    {
        foreach (var m in t.GetMethods())
        {
            if (m is not EcmaMethod em || !m.Signature.IsStatic || m.HasInstantiation) continue;
            if (em.GetDecodedCustomAttribute("System.Runtime.InteropServices", "UnmanagedCallersOnlyAttribute") is not { } a) continue;
            if (a.NamedArguments.FirstOrDefault(x => x.Name == "EntryPoint").Value is not string name) continue;
            yield return (name, m);
        }
    }
}
