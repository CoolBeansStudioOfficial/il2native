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

// The phase split (IlCompiler.Reach: ReachPhase, SolvePhase, LowerPhase): what the reach
// phase asks of the compiler (IReachHost), a method's import with no effect on the module, and a method's plan with
// the ownership hooks (Memory/Plan.cs, Ir/Inline.cs, Memory/Canon.cs, Memory/Verify.cs) between the solve and lowering.
public sealed partial class IlCompiler : IReachHost
{
    /// <summary>A method's IL imported (the importer, the constant propagation, the import with its facts) and
    /// summarized, with nothing written to the module or to this round's facts: the reach phase does it in an order of
    /// its own. A failure is kept for lowering to rethrow where the method is lowered.</summary>
    ImportedMethod ImportMethod(MethodDesc m, bool observe = false)
    {
        var observations = observe ? new ImportObservations() : null;
        var u = new ImportedMethod(m, Facts.Substitutions.IntrinsicInputs) { Resources = Facts.Resources, Sources = _attempt.Sources, Observations = observations };
        // (IL2NATIVE_SIZE_CUT=text|text..., a measurement aid only, it changes behaviour: each method whose name contains
        // one of the texts has no body (it traps), so what only it reached is not emitted)
        if (s_sizeCut != null && m.ToString() is { } mn && s_sizeCut.Any(c => mn.Contains(c, System.StringComparison.Ordinal))) return u;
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
            u.Il = il;
        }
        catch (System.Exception e) when (ThrowingBodies.Applies(e)) { u.Il = ThrowingBodies.Body(m, e); u.Throws = e.Message; }
        catch (System.Exception e) { u.Error = ExceptionDispatchInfo.Capture(e); u.ErrorBeforeImport = true; return u; }
        if (u.Il == null) return u;
        // (an ILLink substitution: the stub is the body, nothing is imported)
        if (Facts.Substitutions.Method(m) is not null) { u.Substituted = true; return u; }
        try
        {
            u.Body = Facts.Import(m, u.Il, this, out u.Summary, out u.Facts, observations);
            // The dataflow route reuses the immutable Scan publication in Solve.
            // The legacy reach-only route obtains the same lexical record here.
            if (_scanReachInputs == null)
                u.GuardSource = _attempt.Sources.Read(u.Il).GuardCandidate(u.Il);
        }
        catch (System.Exception e) when (u.Throws == null && ThrowingBodies.Applies(e))
        {
            // (IL .NET refuses: the body that throws what .NET throws, ThrowingBodies.cs)
            u.Il = ThrowingBodies.Body(m, e); u.Throws = e.Message;
            try { u.Body = Facts.Import(m, u.Il, this, out u.Summary, out u.Facts, observations); }
            catch (System.Exception e2) { u.Error = ExceptionDispatchInfo.Capture(e2); }
        }
        catch (System.Exception e) { u.Error = ExceptionDispatchInfo.Capture(e); }
        return u;
    }

    /// <summary>IL2NATIVE_MEM_REIMPORT=1: the reach phase keeps only each method's summary and its import decisions, and
    /// lowering imports the body again (less memory held between the phases, one more import per method).</summary>
    static readonly string[]? s_sizeCut = System.Environment.GetEnvironmentVariable("IL2NATIVE_SIZE_CUT") is { Length: > 0 } cut ? cut.Split('|') : null;
    static readonly bool s_reimport =System.Environment.GetEnvironmentVariable("IL2NATIVE_MEM_REIMPORT") == "1";

    ImportedMethod? IReachHost.Import(MethodDesc m) => ImportForReach(m, observe: false);

    ImportedMethod? IDataflowHost.ImportObserved(MethodDesc m) => ImportForReach(m, observe: true);

    ImportedMethod? ImportForReach(MethodDesc m, bool observe)
    {
        // (the functions FunctionFor makes without IL: an array's method, a delegate's Invoke, an import; a P/Invoke
        // or an internal call is the runtime's method that serves it, or, when none does, imported late)
        if (m is ArrayMethod) return null;
        var typical = m.GetTypicalMethodDefinition();
        if (IsDelegateInvoke(m) && typical is EcmaMethod { IsRuntimeImplemented: true }) return null;
        if (typical is EcmaMethod em && (em.IsPInvoke || em.IsInternalCall || em.HasCustomAttribute("Il2Native.Runtime", "ImportAttribute"))) return null;
        var u = ImportMethod(m, observe);
        if (s_reimport) u.Body = null;
        return u;
    }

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
        // (the engine's host: Interlocked's Exchange and CompareExchange are expanded only for byte and ushort (TryUpstreamIntrinsic);
        // the other overloads are functions, whose bodies the engine must see. The rounds keep their rule: Dependencies.cs)
        if (IsUpstreamIntrinsic(m)) return !_flowHost || !(ot.GetName() == "Interlocked" && m.GetName() is "Exchange" or "CompareExchange")
            || m.Signature[1].Category is TypeFlags.Byte or TypeFlags.UInt16;
        // (Activation.cs's RuntimeType cases)
        return ot.GetName() == "RuntimeType" && ot.GetNamespace() == "System" && m.GetName() is "CreateInstanceOfT" or "CreateInstanceMono" or "CallDefaultStructConstructor";
    }

    Dictionary<MethodDesc, MethodDesc[]?>? IReachHost.SeedNeeds => _seedNeeds;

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
    MethodPlan PlanMethod(MethodDesc m, Body body, Variant entry = default)
    {
        // (a variant's plan is for its own entry: IlCompiler.VariantFor)
        if (!Pipeline.Planned || Solution == null || Discovery)
        {
            var info0 = Ownership.Run(body);
            if (Borrows.Stats && Solution != null) Borrows.Analyze(new PlanContext(m, body, Solution, entry), info0);
            var naive = MethodPlan.Naive(body, info0); naive.Entry = entry; return naive;
        }
        var ctx = new PlanContext(m, body, Solution, entry) { FinalRound = FinalRound };
        var plan = Plan.Build(ctx);
        plan.Entry = entry;
        if (Pipeline.Inline && ctx.FinalRound)
        {
            // (set around the inliner only: a closure left in the thread static held this whole compiler, and with it the round's
            // lowering, through the next round's reach and solve (f449: ~0.3 GB more live per round))
            Inline.PreinitedType = s_noPreinitInline ? null : t => Preinit(t) != null;
            try
            {
                for (int step = 0; Inline.Step(ctx, plan, CalleeForInline) is { } site; step++)
                {
                    Canon.Run(ctx, plan, site);
                    if (Pipeline.Verify) Verify.Check(ctx, plan);
                }
            }
            finally { Inline.PreinitedType = null; }
            // (what inlining left: a local whose address now only goes into its own loads and stores, out of the frame: Ir/SlotPromotion.cs)
            if (Il2Native.IL.Ir.SlotPromotion.Run(body) > 0) Canon.Replan(ctx, plan);
            // (what inlining left: a field read twice with no write between, the second is the first: RedundantLoads.cs)
            if (RedundantLoads.Run(ctx, plan) > 0) Canon.Replan(ctx, plan);
            // (an inlined callee's facts are the caller's now: recorded as its own lowering would have recorded them)
            foreach (var c in Inline.InlinedInto(plan))
                if (Solution.Summary(c) is { } s)
                {
                    // (F2: merged here too in a wave, whose plans are made one at a time in queue order, as the serial loop merges them)
                    Facts.Merge(s); Facts.AddDirectCallees(m, s.Direct);
                }
        }
        if (Pipeline.Verify) Verify.Check(ctx, plan);
        return plan;
    }

    /// <summary>A callee's planned body for the IR inliner (Ir/Inline.cs): imported afresh (import is deterministic)
    /// and planned for the convention the call site uses; null when it is not to be inlined (no IL, a substitution, a
    /// failure).</summary>
    (Body Body, MethodPlan Plan)? CalleeForInline(MethodDesc callee, Variant variant)
    {
        if (Solution == null || !Solution.Covers(callee)) return null;
        // (a method of a class no object is made of is a trap, not inlined: Dependencies.cs NeverMade)
        if (NeverMade(callee)) return null;
        var u = ImportMethod(callee);
        // (F2: on a wave thread a failed import may be a request the wave cannot make: the method is lowered again serially, where the
        // import gives the serial answer)
        if (u.Error != null && InWave) u.Error.Throw();
        if (u.Body == null || u.Error != null) return null;
        var ctx = new PlanContext(callee, u.Body, Solution, variant) { FinalRound = FinalRound };
        return (u.Body, Plan.Build(ctx));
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
