#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

// What lowering needs, declared to the whole-program fixed point, after
// NativeAOT's scanner/codegen split (dotnet/runtime src/coreclr/tools/aot/ILCompiler: ILScanner declares every dependency
// codegen will have, and codegen's requests are checked against the scanner's result; MIT, (c) .NET Foundation and
// Contributors). il2native's code, written to that design:
// - LoweringNeedsSource: an IDependencySource beside the import's own (MethodSource; the engine runs every source that
//   handles a node) that adds, per node, what lowering of that node will ask for that the IR does not show (generated
//   parts, runtime helpers, the memory plan's helpers);
// - ShapeFacet: an IImportFacet that adds, per import, the runtime helpers its IR's shape makes lowering call;
// - IlCompiler.Require: every request lowering makes (a function, a variant, a constructed type, a dispatch stub) is
//   checked against the result; a request for an unmarked node is a compiler bug: IL2NATIVE_DATAFLOW_CHECK=1 fails the
//   compile naming it and its requester, a shipped compile serves it soundly (imported with every fact it reads at Bottom:
//   the final view reads Top as Bottom) and counts it;
// - IlCompiler.CompileClosed (ClosedPath.cs): the engine to its fixed point (with the request passes and the scan's steps, ScanSteps),
//   the solve once over its live set, then lowering once over its final facts; a request lowering makes outside the fixed point is the
//   compile's error.
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

/// <summary>The engine's final facts as lowering reads them: a cell still Top for want of a contribution (an argument of a method
/// no seen call reached, the return of a method never imported) is read as Bottom, as a finished round's facts are, so what
/// lowering imports outside the marked set is sound. A return that is Top for a method that was imported is its fixed-point value
/// (no return of it runs) and is read as the engine read it.</summary>
sealed class FinalView(Result r) : IFactView
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE") == "1";
    public Val Value(Cell c)
    {
        var v = r.Value(c);
        // (a return that is Top for a method that was imported: no return of it can run (it always throws), as the engine read it)
        if (v.State == Val.S.Top && c.Kind == 'r' && c.Key is MethodDesc rm && r.Value(new Cell('h', rm)).State != Val.S.Top) return v;
        if (ReadsAsBottom(r, c))
        {
            if (s_trace && r.IsMarked(c.Key is MethodDesc m ? new MethodNode(m) : new KeyNode("-"))) Console.Error.WriteLine($"dataflow: lowering reads Top as Bottom: {c}");
            return Val.Bottom;
        }
        return v;
    }
    /// <summary>Whether lowering reads the cell as Bottom where the engine's fixed point has it Top: an argument no seen call
    /// contributed to, or a return, as Value reads them. The one rule both this view and the scan's declaration of unknown arguments
    /// (IlCompiler.ScanSteps, ArgumentUnknownNode) call.</summary>
    internal static bool ReadsAsBottom(Result r, Cell c) => c.Kind is 'a' or 'r' && r.Value(c).State == Val.S.Top;
    public TypeSet Types(Cell c) { var t = r.Types(c); return t.IsTop ? TypeSet.Bottom : t; }
    public IReadOnlyCollection<object> Set(Cell c) => r.Set(c);
    public bool IsMarked(DepNode n) => r.IsMarked(n);
}

/// <summary>What each node's lowering will ask for that the IR's summaries do not show, beside
/// the import's own source (the engine runs both for the node kinds both handle).</summary>
sealed class LoweringNeedsSource(IlCompiler c) : IDependencySource
{
    public bool Handles(DepNode n) => n is MethodNode or ConstructedNode or RootNode or GeneratedNode or RuntimeHelperNode or KeyNode or ReceiverUnknownNode or ArgumentUnknownNode;
    public void Dependencies(DepNode n, IFactView facts, IDepSink sink) => c.LoweringNeeds(n, facts, sink);
}

/// <summary>The runtime helpers an import's IR shape makes lowering call:
/// the union over every import of the method, so the method's processing stays monotone when a later import's shape (under
/// weaker facts) does not contain an earlier one's; declaring more costs size, never soundness.</summary>
/// <summary>A marked instance method's receiver is unknown (ScanSteps): no way in passed one, yet lowering lowers its body.</summary>
public sealed record ReceiverUnknownNode(MethodDesc Method) : DepNode { public override string ToString() => "receiver unknown " + Method; }
/// <summary>A marked method's argument (not `this`) is Top at the fixed point: no seen call passed a value for it, yet lowering lowers
/// its body reading that argument as Bottom (FinalView.ReadsAsBottom); ScanSteps, before the solve.</summary>
public sealed record ArgumentUnknownNode(MethodDesc Method, int Index) : DepNode { public override string ToString() => $"argument {Index} unknown " + Method; }

sealed class ShapeFacet(IlCompiler c) : IImportFacet
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, List<(DepNode Node, string Why)>> _seen = new();
    public void Imported(MethodDesc m, Il2Native.IL.Memory.ImportedMethod u, Il2Native.IL.Memory.MethodSummary s, IFactView facts, IDepSink sink)
    {
        var add = u.Body != null ? c.ShapeNeeds(u.Body) : new List<(DepNode, string)>();
        // (an array creator over an element the flow does not follow, with universal code: the universal array, UniversalArrays.cs
        // UnivArraysForCreators; lowering reads the merged flag, Facts.ArrayElementUnknown, of which this import's summary is one part)
        if (s.ArrayElementUnknown) add.Add((c.UniversalArrayNode, "the universal array"));
        if (u.Body == null && add.Count == 0) return;
        var all = _seen.AddOrUpdate(m, add, (_, old) => { var r = new List<(DepNode, string)>(old); foreach (var a in add) if (!r.Exists(o => o.Item1.Equals(a.Item1))) r.Add(a); return r; });
        foreach (var (node, why) in all) sink.Static(node, why);
        // (the assembly records: an import that reads them makes the kept attributes' factories, Assemblies.cs AssemblyRecordTypes)
        if (u.Body != null && c.ReadsAssemblyRecords(u.Body)) c.AssemblyRecordTypes(facts, sink);
    }
}

public sealed partial class IlCompiler
{
    /// <summary>Lowering's check against the fixed point (IL2NATIVE_DATAFLOW_CHECK): "1" a miss fails the compile, "trap" only the no-receiver traps report (misses counted), "log" lists the
    /// misses, null counts them.</summary>
    public string? DataflowCheck = s_flowCheck;
    /// <summary>After a Dataflow compile: lowering's requests outside the fixed point (all, and those asked by marked code or generated
    /// parts). (The engine is never resumed after the solve: ME-A.3.)</summary>
    public int DataflowMisses { get; private set; }
    public int DataflowPrimaryMisses { get; private set; }
    /// <summary>After a Dataflow compile: the methods lowered as a trap because no receiver reaches them (NoReceiver).</summary>
    public int DataflowTraps;

    /// <summary>The fixed point lowering is checked against (IL2NATIVE_DATAFLOW=1); null: the rounds.</summary>
    Result? _flow;
    /// <summary>The requests lowering made for nodes the fixed point did not mark, each once, with its requester.</summary>
    internal readonly List<(DepNode Node, MethodDesc? By, string What, bool Primary)> FlowMisses = [];
    readonly HashSet<DepNode> _flowMissed = [];
    static readonly string? s_flowCheck = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_CHECK");
    static readonly string? s_requireLog = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_REQUIRE_LOG") is { Length: > 0 } rl ? rl : null;

    /// <summary>The requests of lowering the fixed point did not mark that no lowering is repeated for yet (a type made reflectable
    /// with no record node): listed with the closed path's asks (kind Soft), so that the engine's rule for each is written before a rule reads the nodes.</summary>
    internal readonly List<(DepNode Node, MethodDesc? By, string What)> SoftMisses = [];
    readonly HashSet<DepNode> _softMissed = [];
    internal void Soft(DepNode n, string what)
    {
        if (_flow == null || _flow.IsMarked(n) || !_softMissed.Add(n)) return;
        SoftMisses.Add((n, _compiling, _compiling != null ? what : what + " " + Asker()));
    }

    /// <summary>A type's record: the type is reflectable (its name and table entries are the program's to read, Runtime2.cs Reflectable).</summary>
    internal static DepNode RecordNode(TypeDesc t) => new GeneratedNode(GenKind.ReflectionRecord, t);

    static readonly (string Table, string Intrinsic)[] s_recordRelations =
        [("base", "TypeInfo.BaseId"), ("element", "TypeInfo.ElementId"), ("interfaces", "TypeInfo.Interfaces"), ("generic_args", "TypeInfo.GenericArgs"), ("declaring", "TypeInfo.DeclaringId")];

    /// <summary>The records a type's record leads to: ReflectableClosure's relations (TypeObjectRelations), each once a marked body reads its
    /// table (the intrinsic's node), and the generic definition once one reads the instances.</summary>
    void RecordNeeds(TypeDesc t, IDepSink sink)
    {
        foreach (var (table, intrinsic) in s_recordRelations)
            TypeObjectRelations(t, k => k == table, false, () => [], x => sink.Conditional(IntrinsicNode(intrinsic), RecordNode(x), "a record's " + table));
        TypeObjectRelations(t, _ => false, true, () => [], x => sink.Conditional(IntrinsicNode("TypeInfo.Instances"), RecordNode(x), "a record's definition"));
    }

    const string ConstructedRecord = "a constructed type's record";

    /// <summary>An edge to a record that is ReflectableClosure's (a constructed type's, or one a record's tables lead to: RecordNeeds), not
    /// one that code or a generator asks for. Lowering computes the closure after its generators (CloseTypeIds).</summary>
    internal static bool IsClosureRecord(string why) => why == ConstructedRecord || why.StartsWith("a record's ", StringComparison.Ordinal);

    /// <summary>Lowering's check: the node a request maps to must be marked.</summary>
    internal void Require(DepNode n, string what)
    {
        if (_flow == null || _flow.IsMarked(n) || !_flowMissed.Add(n)) return;
        // (primary: asked by marked code or by the generated parts; else it follows from a miss before it)
        // (a dispatch's implementation is primary only when its slot is used and its type constructed in the fixed point: else the
        // slot's use or the type's construction is the miss before it)
        bool primary = _dispatchWhy.slot != null
            ? _flow.IsMarked(_dispatchWhy.slot.HasInstantiation && !_dispatchWhy.slot.IsGenericMethodDefinition ? new GvmUseNode(_dispatchWhy.slot.GetMethodDefinition(), _dispatchWhy.slot.Instantiation) : new SlotUseNode(_dispatchWhy.slot)) && _flow.IsMarked(new ConstructedNode(_dispatchWhy.type))
            : _compiling == null || _flow.IsMarked(new MethodNode(_compiling));
        FlowMisses.Add((n, _compiling, _compiling != null ? what : what + " " + Asker(), primary));
    }

    /// <summary>For a request no method's lowering made: the compiler's methods that made it, innermost first.</summary>
    static string Asker()
    {
        var names = new List<string>();
        foreach (var fr in new StackTrace(2, false).GetFrames())
        {
            var mb = fr.GetMethod();
            if (mb == null || mb.Name is "FunctionFor" or "VariantFor" or "Constructed" or "DispatchFor" or "Require" or "CoreMethod" or "TryCoreMethod") continue;
            names.Add(mb.DeclaringType?.Name + "." + mb.Name);
            if (names.Count == 3) break;
        }
        return "(gen " + string.Join(" < ", names) + ")";
    }

    /// <summary>What lowering of a node will ask for that the IR does not show. The node's
    /// lowering is this compiler's (the engine's host); requests are named by the node they map to (Require).</summary>
    internal void LoweringNeeds(DepNode n, IFactView facts, IDepSink sink)
    {
        // (a constructed type's finalizer: the generated destroy runs it on a dying object, through no recorded call
        // (RequestFinalizers, Finalizers.cs), so its argument is unknown)
        if (n is ConstructedNode { Type: var ft } && FinalizerOf(ft) is { } fin)
        {
            sink.Static(new MethodNode(fin), "finalizer");
            Unknown(fin, sink);
            // (the finalizer runs as the finalizer thread: FinalizerThread.Enter, Escaped when it throws, Leave; EmitFinalizerCall)
            if (HelperMethod("Il2Native.Runtime", "FinalizerThread", "Enter") != null)
                foreach (var name in new[] { "Enter", "Leave", "Escaped" }) Helper(sink, "Il2Native.Runtime", "FinalizerThread", name, "the finalizer thread");
        }
        // (a constructed type is reflectable, and a record leads to the records its tables name: ReflectableClosure)
        if (n is ConstructedNode { Type: var rct }) sink.Static(RecordNode(rct), ConstructedRecord);
        if (n is GeneratedNode { Kind: GenKind.ReflectionRecord, Key: TypeDesc rt }) RecordNeeds(rt, sink);
        if (n is ConstructedNode { Type: var ct })
        {
            // (the memory plan's helper families, which the solve picks: declared by the types that make them possible, a superset the scan
            // knows without the solve (ME-A.3); a family the solve does not pick leaves its helpers unused)
            if (GroupCapable(ct)) sink.Static(new KeyNode(PlanGroups), "a type a cycle group can hold");
            if (PartCapable(ct)) sink.Static(new KeyNode(PlanParts), "a type a part pair can hold");
            // (a multi-dimensional array's constructor checks its total against the largest array: ThrowHelpers.OutOfMemory, MdArrays.cs
            // MdArrayCtor, which lowering runs for each constructed array that is not a vector)
            if (ct is ArrayType { IsSzArray: false }) Helper(sink, "Il2Native.Runtime", "ThrowHelpers", "OutOfMemory", "a multi-dimensional array's constructor");
            // (the field plans, once ValueType's Equals and GetHashCode can read them (TypeInfo.FieldPlans in ValueType.PlanOf): each boxed
            // value type's plan boxes the field types it compares by their own Equals and GetHashCode, FieldPlans.cs Walk, the rule PlanOf uses;
            // a shared form has no field offsets: t483)
            if (!ct.IsCanonicalSubtype(CanonicalFormKind.Any) && PlanWalked(ct) is { } pmt && HelperMethod("System", "ValueType", "PlanOf") is { } vplan)
                Walk(pmt, 0, new List<PlanSeg>(), b => sink.Conditional(new MethodNode(vplan), new ConstructedNode(b), "a field plan's box"));
        }
        // (the assembly records: lowering makes the factories of the kept assembly attributes, and their types, once the program reads the
        // records, by the intrinsics of TypeInfo.AssemblyNames and ManifestResources or Assembly.GetExecutingAssembly: Assemblies.cs AssemblyRecordTypes)
        switch (n)
        {
            case RootNode:
                // (the type records' attribute factories: each kept attribute's constructor, the ones RequestTypeAttributes asks for
                // (Assemblies.cs TypeAttributeCtors, the rule it shares with the lowering loop); the query facts are the engine's cells)
                TypeAttributeCtors(facts, sink);
                // (the runtime's entry points the generated code always calls: Finish, MainExport, the throw hook and catch, Filters.cs, DebugInfo.cs)
                Helper(sink, "Il2Native.Runtime", "Rt", "FreeObject", "destroy's free (Finish)");
                Helper(sink, "Il2Native.Runtime", "ThrowHelpers", "NullReference", "rt.non_null (Finish)");
                Helper(sink, "Il2Native.Runtime", "Rt", "OnThrow", "rt.throw_hook (Finish)");
                Helper(sink, "Il2Native.Runtime", "Rt", "OnCatch", "rt.on_catch (Finish)");
                if (_flowEntry != null)
                {
                    Helper(sink, "Il2Native.Runtime", "Rt", "ReportUnhandled", "main export");
                    if (!_flowEntry.Signature.ReturnType.IsWellKnownType(WellKnownType.Int32)) Helper(sink, "System", "Environment", "get_ExitCode", "main export");
                    if (_flowEntry.Signature.Length == 1) Helper(sink, "Il2Native.Runtime", "CommandLine", "MainArgs", "main export's args");
                }
                if (LiveCounter != null) RuntimeHelper(sink, LiveCounter, "il2native_live");
                if (Ir.Constants.MemStats) Helper(sink, "Il2Native.Runtime", "Rt", "MemStatsReport", "il2native_memstats");
                if (DataflowCheck is "1" or "trap" && FailFastMethod() is { } ff) RuntimeHelper(sink, ff, "the no-receiver trap's report");
                // (the exports lowering wraps, IlCompiler.cs LowerPhase: AllExports, Packages.cs, which adds the event loop's host exports of a
                // single-threaded build to the export modules' that the engine roots; called from outside, with arguments of their own)
                foreach (var (_, xm) in AllExports(_flowEntry)) RuntimeHelper(sink, xm, "an export");
                // (the thread build's exports and entry, Threads.cs EmitThreadEntry)
                if (ThreadBuild) foreach (var name in new[] { "ParkAll", "ResumeAll", "ParkedCount", "LiveCount", "Run" }) Helper(sink, "Il2Native.Runtime", "Threads", name, "the thread entry");
                break;
            case ReceiverUnknownNode { Method: var rm }:
                // (a marked method no way in passed a receiver to, which lowering lowers as a body all the same (FunctionFor, the inliner), its
                // facts' Top read as Bottom: its `this` unknown, so the engine imports it as lowering lowers it, ScanSteps)
                sink.Contribute(new Cell('a', rm, 0), Val.Bottom);
                DispatchFacts.UnknownReceiver(rm, sink);
                break;
            case ArgumentUnknownNode { Method: var um, Index: var ui }:
                // (an argument lowering reads as Bottom, so the engine imports the body as lowering lowers it, ScanSteps)
                sink.Contribute(new Cell('a', um, ui), Val.Bottom);
                break;
            case RuntimeHelperNode { Helper: var h }:
                // (the generated code calls it with arguments of its own)
                sink.Static(new MethodNode(h), "helper");
                Unknown(h, sink);
                break;
            case KeyNode { Key: PlanGroups }:
                // (the memory plan has cycle groups: the group fallback's runtime, Groups.cs RequestGroupRuntime and the arena stores)
                foreach (var name in s_arenaHelpers) Helper(sink, "Il2Native.Runtime", "Rt", name, "the plan's groups");
                // (a counted load from a shared slot takes LoadRetainFn (Threads.cs), which asks for Rt.LoadRetainSlow when there are groups: the
                // ask is the function's own, under Groups.Any alone; the slow path's body asks for RunDeferredDestroys when lowered)
                foreach (var name in s_retainSlowHelpers) Helper(sink, "Il2Native.Runtime", "Rt", name, "a retain's slow path");
                // (a store into a cycle-capable slot of a thread build takes its region's lock and exchanges in it: FunctionLowering.Threads.cs
                // StoreRegionEnter, Threads.cs EmitLinkedStructThreaded, MdArrays.cs, UniversalLowering.cs UnivLinkedFn; the thread entry's
                // ArenaRetainSlow, ArenaReleaseSlow and RunDeferredDestroys are in the lists above)
                if (ThreadBuild) foreach (var name in s_storeRegionHelpers) Helper(sink, "Il2Native.Runtime", "Rt", name, "a store's region");
                // (dependent handles of a group's keys, Groups.cs RequestGroupRuntime: once a dependent handle's setter is marked, which is
                // DependentsReached's condition over the marked methods)
                if (HelperMethod("Il2Native.Runtime", "WeakSlots", "VisitDependents") is { } vd)
                    foreach (var name in new[] { "LinkDependent", "ExchangeDependent" })
                        if (HelperMethod("Il2Native.Runtime", "WeakSlots", name) is { } dm) sink.Conditional(new MethodNode(dm), new RuntimeHelperNode(vd), "a group's dependents");
                break;
            case KeyNode { Key: PlanParts }:
                foreach (var name in new[] { "PartRetainSlow", "PartReleaseSlow", "PartAttach", "PartDetach", "UpStore" }) Helper(sink, "Il2Native.Runtime", "Rt", name, "the plan's parts");
                // (the part protocol's helpers the generated destroys call, Finish: DestroyPartHelpers, Parts.cs; a part list's detach)
                Helper(sink, "Il2Native.Runtime", "Rt", "PartListSlotDetach", "a destroy's part helper (Finish)");
                // (a part list's Add, Insert, set_Item, RemoveAt, Clear and Remove, called from outside the list's type, take Rt.PartListAttach and
                // the detach helpers, FunctionLowering.cs PartListWrap)
                foreach (var name in s_partListHelpers) Helper(sink, "Il2Native.Runtime", "Rt", name, "a part list's attach and detach");
                break;
            case KeyNode { Key: PlanKeepers }:
                // (the plan returns a keeper: Memory/Plan.cs's Rt.ReturnKeepers calls)
                foreach (var name in new[] { "Hold", "HoldFrom", "Take" }) Helper(sink, "Il2Native.Runtime", "Rt+ReturnKeepers", name, "the plan's keepers");
                break;
            case ConstructedNode { Type: ArrayType { IsSzArray: true } ua } when ua.ElementType == ua.Context.UniversalCanonType:
                // (the universal array is constructed: its run time, UniversalArrays.cs UnivArrayConstructed)
                foreach (var name in s_univArrayHelpers) Helper(sink, "Il2Native.Runtime", "DynTypes", name, "the universal array's run time");
                break;
            case ConstructedNode { Type: ArrayType { ElementType.IsValueType: true } at }:
                // (a value element's box is made by the runtime: Constructed's rule)
                sink.Static(new ConstructedNode(at.ElementType), "element box");
                break;
            case ConstructedNode { Type: var dt } when dt.IsDelegate && !dt.IsGenericDefinition
                && !dt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !dt.IsCanonicalSubtype(CanonicalFormKind.Any)
                && TryCoreMethod("System", "Delegate", "NewList") is not null:
                // (a delegate type's invocation lists are arrays of the type itself: RequestArrayTypes, Assemblies.cs)
                sink.Static(new ConstructedNode(dt.MakeArrayType()), "invocation list");
                break;
            case MethodNode { Method: var m }:
            {
                // (once an object can be marked, the destroy and finalize hooks of the marks, and the weak handles' clear for a group:
                // RequestFinalizers; conservative for the group's two, which a program without groups leaves unused)
                if (m.Equals(HelperMethod("Il2Native.Runtime", "ObjectMarks", "SetAt")))
                    foreach (var name in new[] { "OnDestroy", "OnFinalize", "Any", "WeakDying" }) Helper(sink, "Il2Native.Runtime", "ObjectMarks", name, "the marks' hooks");
                if (m.GetTypicalMethodDefinition() is EcmaMethod em)
                {
                    // (a P/Invoke or an internal call: the runtime's method that serves it, FunctionFor's NativeFunction)
                    if ((em.IsPInvoke || em.IsInternalCall) && NativeMethod(m) is { } server) RuntimeHelper(sink, server, "native server");
                    // (an internal call no runtime method serves, or a member that needs a missing capability: it throws PlatformNotSupportedException, FunctionFor)
                    else if (ThrowsNotSupported(em)) Helper(sink, "Il2Native.Runtime", "ThrowHelpers", "PlatformNotSupported", "a member .NET's platform lacks");
                    // (an async state machine's catch or filter takes Rt.OnAsyncCatch (FunctionLowering.cs OnAsyncCatchFn, DebugInfo.cs): the
                    // handlers lowering gives a try's catches and filters, not its finally or fault blocks)
                    if (IsAsyncStateMachineMethod(m) && Internal.IL.EcmaMethodIL.Create(em) is { } ail
                        && ail.GetExceptionRegions().Any(x => x.Kind is Internal.IL.ILExceptionRegionKind.Catch or Internal.IL.ILExceptionRegionKind.Filter))
                        Helper(sink, "Il2Native.Runtime", "Rt", "OnAsyncCatch", "an async catch");
                }
                break;
            }
        }
    }

    /// <summary>A marked instance method whose receiver is Top at the fixed point: no way in passes a value for `this`
    /// (a call on null passes Null, a callvirt on null throws in its caller), so its body cannot run
    /// (with core's half: MethodSource imports it only once `this` descends).</summary>
    bool NoReceiver(MethodDesc m) => s_noReceiverTrap && _flow != null && !m.Signature.IsStatic && _flow.IsMarked(new MethodNode(m))
        && _flow.Value(new Cell('a', m, 0)).State == Val.S.Top;
    /// <summary>A marked instance method of a class no object is ever made of (nor of a class deriving from it, nor one Unsafe.As views):
    /// its body cannot run, as the engine reads it (RoundFacts.ArgCore: `this` Top; its fields Top), though lowering's view reads those Top as
    /// Bottom and would lower its calls, which the engine never marked. Constructions outside the engine's are lowering's misses, which
    /// resume it (or fail the compile when the resumes run out), so the final round's set is whole. Not a canonical template's (made types
    /// run its code), nor a value type's, an interface's or the core's base classes'.</summary>
    internal bool NeverMade(MethodDesc m)
    {
        if (s_unmadeTrace != null && m.ToString()!.Contains(s_unmadeTrace)) Console.Error.WriteLine($"unmade0 {m} flow {_flow != null}");
        if (_flow == null || m.Signature.IsStatic || m.OwningType is not MetadataType owner || owner.IsValueType || owner.IsInterface
            || owner.IsCanonicalSubtype(CanonicalFormKind.Any) || owner.IsDelegate || owner.IsString || owner.IsArray
            || owner.GetNamespace().StartsWith("Il2Native.Runtime", StringComparison.Ordinal)
            || owner.GetNamespace() == "System" && owner.GetName() is "Object" or "ValueType" or "Enum" or "Delegate" or "MulticastDelegate" or "Array" or "String")
            return false;
        if (s_unmadeTrace != null && m.ToString()!.Contains(s_unmadeTrace)) Console.Error.WriteLine($"unmade? {m}: marked {_flow.IsMarked(new MethodNode(m))}, made {string.Join(",", _flow.Set(new Cell('c', owner)).Take(5))}");
        if (!_flow.IsMarked(new MethodNode(m))) return false;
        foreach (var a in _flow.Set(RoundFacts.AliasedCell)) if (a is TypeDesc at && (at == owner || at.CanCastTo(owner) || owner.CanCastTo(at))) return false;
        foreach (var t in _flow.Set(new Cell('c', owner))) if (t is MetadataType { IsValueType: false } && !((TypeDesc)t).IsArray) return false;
        return true;
    }
    static readonly string? s_unmadeTrace = Environment.GetEnvironmentVariable("IL2NATIVE_UNMADE_TRACE") is { Length: > 0 } ut ? ut : null;

    /// <summary>Off until core's half is in (every way in contributes `this`, Result.NoReceiver): read from the cell alone it is
    /// unsound, a method reached by reflection, a thunk or canonical code having its `this` Top (7,530 traps, 40 more failures
    /// in the default suite). IL2NATIVE_DATAFLOW_NORECEIVER=1 turns it on.</summary>
    static readonly bool s_noReceiverTrap = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_NORECEIVER") == "1";

    /// <summary>The body of a method no receiver reaches: unreachable, and with IL2NATIVE_DATAFLOW_CHECK=1 a report first
    /// (Environment.FailFast, declared at the root under the check), counted in DataflowTraps.</summary>
    Il2Native.IL.Ir.LowFunction NoReceiverTrap(MethodDesc m)
    {
        DataflowTraps++;
        var f = Module.AddFunction(m.ToString()!, Sig(m));
        var e = new Il2Native.IL.Ir.LowBuilder(f);
        if (DataflowCheck is "1" or "trap" && FailFastMethod() is { } ff)
        {
            e.I32Addr(StringLiteral("dataflow: method with no receiver entered: " + m));
            e.Call(FunctionFor(ff));
        }
        e.Unreachable();
        return f;
    }

    MethodDesc? FailFastMethod()
    {
        if (_ctx.SystemModule.GetType("System"u8, "Environment"u8, throwIfNotFound: false) is not MetadataType env) return null;
        foreach (var x in env.GetMethods()) if (x.GetName() == "FailFast" && x.Signature.IsStatic && x.Signature.Length == 1 && x.Signature[0].IsString) return x;
        return null;
    }

    /// <summary>The type's constructor without parameters, or null.</summary>
    static MethodDesc? DefaultConstructor(DefType t)
    {
        foreach (var x in t.GetMethods()) if (x.IsConstructor && x.Signature.Length == 0) return x;
        return null;
    }

    internal const string PlanGroups = "plan: groups", PlanKeepers = "plan: keepers";
    static readonly string[] s_arenaHelpers = ["ArenaRetain", "ArenaRelease", "AllocObjectArena", "FreeObjectArena", "ArenaVisit", "ArenaVisitElement",
        "ArenaArrayCopy", "ArenaArrayClear", "ArenaLink", "ArenaUnlink", "ArenaLinkAt", "ArenaUnlinkAt", "ArenaPin", "ArenaPinElements", "ArenaLinkFresh",
        "ArenaUnlinkFresh", "ArenaMove", "ArenaLinkDependent", "ArenaUnlinkDependent", "ArenaRetainSlow", "ArenaReleaseSlow", "LinkSite"];

    /// <summary>The plan's helper families the solve picked. The scan declares each before the solve (the keepers at the root, FlowEngine; the
    /// groups and the parts from the constructed types that make them possible, GroupCapable and PartCapable): one the solve picked that the
    /// scan did not mark is the scan's gap, the compile's error (CompileClosed), never a resume.</summary>
    IEnumerable<DepNode> PlanKeys()
    {
        if (Groups.Any) yield return new KeyNode(PlanGroups);
        if (Il2Native.IL.Memory.Pipeline.Planned) yield return new KeyNode(PlanKeepers);
        // (the plan has part pairs: Parts.cs's runtime)
        if (Groups.AnyParts) yield return new KeyNode(PlanParts);
    }
    internal const string PlanParts = "plan: parts";

    /// <summary>Objects of the type can be in a cycle group: a member type of the groups (Memory/Groups.cs GroupFactsAdapter.IsMemberType)
    /// with a counted slot of its own (a class's counted field, its own or a base's; a vector's counted elements; a counted struct's box). A
    /// type without one has no edge out and is on no cycle. A superset of the solve's cycle types (Groups.Any), which the scan evaluates
    /// without the solve; only the group helpers' reachability is over-approximated.</summary>
    internal static bool GroupCapable(TypeDesc t)
    {
        if (t is ArrayType at) return CountedSlot(at.ElementType);
        if (t is not DefType { IsInterface: false } dt || t.IsString) return false;
        if (dt.IsValueType) return !dt.IsNullable && CountedSlot(dt);
        for (DefType? b = dt; b != null; b = b.BaseType)
            foreach (var f in b.GetFields())
                if (!f.IsStatic && CountedSlot(f.FieldType)) return true;
        return false;
    }

    /// <summary>A slot of the type holds a counted reference (Kinds.Counted); an open type may (a type variable says nothing: counted).</summary>
    static bool CountedSlot(TypeDesc t) => t.IsGenericParameter || t.IsSignatureVariable || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || Il2Native.IL.Ir.Kinds.Counted(t);

    /// <summary>Objects of the type can be a part or an owner of a part pair or a part list: a class with an instance field of a class type (the
    /// Up field and the slot are such fields, Memory/Groups.cs DetectParts and DetectPartLists). A superset of the solve's pairs
    /// (Groups.AnyParts), which the scan evaluates without the solve; only the part helpers' reachability is over-approximated.</summary>
    internal static bool PartCapable(TypeDesc t)
    {
        if (t is not DefType { IsValueType: false, IsInterface: false } dt || t.IsString || t.IsArray) return false;
        for (DefType? b = dt; b != null; b = b.BaseType)
            foreach (var f in b.GetFields())
                if (!f.IsStatic && f.FieldType is DefType { IsValueType: false, IsInterface: false } && !f.FieldType.IsString) return true;
        return false;
    }

    /// <summary>The universal array's node (an array creator over an element the flow does not follow, with universal code).</summary>
    internal DepNode UniversalArrayNode => new ConstructedNode(_ctx.UniversalCanonType.MakeArrayType());

    /// <summary>The entry of the program the engine reaches (its host's), for the main export's needs.</summary>
    MethodDesc? _flowEntry;
    /// <summary>This compiler is the dataflow engine's host (its imports are the engine's): LoweredInline's narrower rule.</summary>
    bool _flowHost;

    static void Unknown(MethodDesc m, IDepSink sink)
    {
        int n = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        for (int i = 0; i < n; i++) sink.Contribute(new Cell('a', m, i), Val.Bottom);
    }

    void RuntimeHelper(IDepSink sink, MethodDesc m, string why) => sink.Static(new RuntimeHelperNode(m), why);

    /// <summary>A method without IL that lowering lowers as a throw of PlatformNotSupportedException: an internal call (one the natives table
    /// does not serve) or a member that needs a capability the module lacks. One rule, two users: FunctionFor and LoweringNeeds.</summary>
    internal static bool ThrowsNotSupported(EcmaMethod? typical) => typical is { IsInternalCall: true } || typical?.HasCustomAttribute("Il2Native.Runtime", "MissingCapabilityAttribute") == true;

    void Helper(IDepSink sink, string ns, string type, string name, string why)
    {
        if (HelperMethod(ns, type, name) is { } m) sink.Static(new RuntimeHelperNode(m), why);
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<(string, string, string), MethodDesc?> _helpers = new();

    /// <summary>A CoreLib method by namespace, type ("Outer+Nested") and name, as CoreMethod finds it (without its indirect mark).</summary>
    MethodDesc? HelperMethod(string ns, string type, string name) => _helpers.GetOrAdd((ns, type, name), k =>
    {
        var parts = k.Item2.Split('+');
        MetadataType? t = _ctx.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(k.Item1), System.Text.Encoding.UTF8.GetBytes(parts[0]), throwIfNotFound: false) as MetadataType;
        for (int i = 1; i < parts.Length && t != null; i++) t = t.GetNestedType(System.Text.Encoding.UTF8.GetBytes(parts[i]));
        if (t != null) foreach (var m in t.GetMethods()) if (m.GetName() == k.Item3) return m;
        return null;
    });

    /// <summary>The IR test both the scan's declaration (ShapeNeeds) and lowering's floating remainder (FunctionLowering.Binary) use:
    /// a float's Rem is Rt.FMod.</summary>
    internal static bool IsFloatRem(Il2Native.IL.Ir.Node n) => n.Kind is Il2Native.IL.Ir.VK.F32 or Il2Native.IL.Ir.VK.F64 && (Il2Native.IL.Ir.BinOp)n.Sub == Il2Native.IL.Ir.BinOp.Rem;

    /// <summary>The IR test both the scan's declaration (ShapeNeeds) and lowering's newobj of an array (FunctionLowering.NewObj, the MdArrayCtor
    /// of a non-vector array) use: the constructor's owning type is an array type.</summary>
    internal static bool IsMdArrayCtor(Il2Native.IL.Ir.Node n) => n.Op == Il2Native.IL.Ir.Opc.NewObj && n.X is MethodDesc { OwningType: ArrayType };

    /// <summary>What an import's IR shape makes lowering ask for: the runtime
    /// helpers FunctionLowering and the rt.* parts call for its operations. Conservative where lowering's choice depends on a
    /// fact it reads later (a null or bounds check lowering may drop): declaring more costs size, never soundness.</summary>
    /// <summary>A marked body calls the intrinsic (its key: "TypeInfo.ArrayOf"). Lowering's state that follows from lowering such a call (a
    /// type table, a records flag) is read by the engine's rules as this node, and lowering requires it where it lowers the call.</summary>
    internal static KeyNode IntrinsicNode(string key) => new("intrinsic: " + key);

    /// <summary>A type test of t lowering lowers (rt.isinst; none for a canonical base type, which every object is): its state is NoteTypeTest's.</summary>
    internal static DepNode? TypeTestNode(TypeDesc t) => t is CanonBaseType ? null : new GeneratedNode(GenKind.TypeTest, t);

    internal List<(DepNode, string)> ShapeNeeds(Il2Native.IL.Ir.Body b)
    {
        var r = new List<(DepNode, string)>();
        var seen = new HashSet<DepNode>();
        void H(string ns, string type, string name, string why)
        {
            if (HelperMethod(ns, type, name) is { } m && seen.Add(new RuntimeHelperNode(m))) r.Add((new RuntimeHelperNode(m), why));
        }
        foreach (var bl in b.Blocks)
            foreach (var n in bl.Code)
            {
                // (an intrinsic the body calls: the tables and records lowering makes for it are decided by the engine from this node, IntrinsicNode)
                if (n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc im && IntrinsicKey(im) is { } ik && seen.Add(IntrinsicNode(ik))) r.Add((IntrinsicNode(ik), "intrinsic"));
                // (a cast or type test: lowering's rt.isinst gives the type an id under shared code (NoteTypeTest), and the generators read the ids:
                // FunctionLowering's castclass and isinst, the same type)
                if (n.Op is Il2Native.IL.Ir.Opc.CastClass or Il2Native.IL.Ir.Opc.IsInst && n.X is TypeDesc ct
                    && TypeTestNode(ct.IsNullable ? ct.Instantiation[0] : ct) is { } ttn && seen.Add(ttn)) r.Add((ttn, "a type test"));
                // (a delegate over an instance method with a target lowering cannot see is not null: rt.delegate_null_this throws ArgumentException,
                // Runtime2.DelegateNullThis, FunctionLowering's newobj of a delegate)
                if (n.Op == Il2Native.IL.Ir.Opc.NewObj && n.X is MethodDesc { OwningType.IsDelegate: true, Signature.Length: 2 } dctor && n.A.Length == 2
                    && n.A[1].Op == Il2Native.IL.Ir.Opc.LdFtn && n.A[1].X is MethodDesc { Signature.IsStatic: false } dfm && n.A[0].Kind == Il2Native.IL.Ir.VK.Ref
                    && !IsOpenInstanceDelegate(dfm, dctor.OwningType) && _ctx.SystemModule.GetType("System"u8, "ArgumentException"u8, throwIfNotFound: false) is DefType ae
                    && ae.GetMethods().FirstOrDefault(x => x.IsConstructor && x.Signature.Length == 1 && x.Signature[0].IsString) is { } aec && seen.Add(new RuntimeHelperNode(aec)))
                {
                    r.Add((new ConstructedNode(ae), "rt.delegate_null_this"));
                    r.Add((new RuntimeHelperNode(aec), "rt.delegate_null_this"));
                }
                switch (n.Op)
                {
                    case Il2Native.IL.Ir.Opc.LdElem or Il2Native.IL.Ir.Opc.LdElemA or Il2Native.IL.Ir.Opc.StElem:
                        H("Il2Native.Runtime", "ThrowHelpers", "IndexOutOfRange", "rt.elem_addr");
                        if (n.Op == Il2Native.IL.Ir.Opc.StElem && n.A.Length > 2 && n.A[2].Kind == Il2Native.IL.Ir.VK.Ref) H("Il2Native.Runtime", "Rt", "StoreCheck", "stelem.ref");
                        if (n.Op == Il2Native.IL.Ir.Opc.LdElemA) H("System", "ThrowHelper", "ThrowArrayTypeMismatchException", "ldelema");
                        break;
                    // (a floating remainder is C#'s fmod: FunctionLowering.Binary calls Rt.FMod for IsFloatRem nodes)
                    case Il2Native.IL.Ir.Opc.Bin when IsFloatRem(n):
                        H("Il2Native.Runtime", "Rt", "FMod", "float remainder");
                        break;
                    case Il2Native.IL.Ir.Opc.Bin when n.Kind is Il2Native.IL.Ir.VK.I32 or Il2Native.IL.Ir.VK.I64 or Il2Native.IL.Ir.VK.Ptr:
                        if ((Il2Native.IL.Ir.BinOp)n.Sub is Il2Native.IL.Ir.BinOp.Div or Il2Native.IL.Ir.BinOp.DivUn or Il2Native.IL.Ir.BinOp.Rem or Il2Native.IL.Ir.BinOp.RemUn)
                        { H("Il2Native.Runtime", "ThrowHelpers", "DivideByZero", "rt.checked"); H("Il2Native.Runtime", "ThrowHelpers", "Overflow", "rt.checked"); }
                        if (n.Ovf) H("Il2Native.Runtime", "ThrowHelpers", "Overflow", "rt.checked");
                        break;
                    case Il2Native.IL.Ir.Opc.Conv when n.Ovf:
                        H("Il2Native.Runtime", "ThrowHelpers", "Overflow", "rt.conv_ovf");
                        break;
                    case Il2Native.IL.Ir.Opc.CheckFinite:
                        H("Il2Native.Runtime", "ThrowHelpers", "Overflow", "rt.ckfinite");
                        break;
                    case Il2Native.IL.Ir.Opc.NewArr:
                        H("Il2Native.Runtime", "Rt", "AllocArray", "newarr");
                        // (the plan may put the object in the frame: FunctionLowering.Plan.cs AllocFrame)
                        H("Il2Native.Runtime", "Rt", "InitFrameObject", "a frame object");
                        break;
                    case Il2Native.IL.Ir.Opc.NewObj or Il2Native.IL.Ir.Opc.Box:
                        H("Il2Native.Runtime", "Rt", "AllocObject", "allocation");
                        H("Il2Native.Runtime", "Rt", "InitFrameObject", "a frame object");
                        // (a multi-dimensional array's constructor: FunctionLowering.NewObj's MdArrayCtor, MdArrays.cs; the same test: IsMdArrayCtor)
                        if (IsMdArrayCtor(n)) H("Il2Native.Runtime", "Rt", "AllocArrayWithHeader", "a multi-dimensional array");
                        break;
                    case Il2Native.IL.Ir.Opc.TypeOf:
                        H("System", "Type", "FromId", "typeof");
                        break;
                    // (object.GetType() is an intrinsic: Runtime2 lowers it as Type.FromId of the object's type id, a helper call no seen
                    // call gives; undeclared, the first lowering lowered FromId and RuntimeType's names outside the fixed point, with no
                    // facts, and the types that code constructs (CultureNotFoundException from a culture-aware StartsWith) stayed roots
                    // of every later resume: Console.WriteLine(42) kept the whole custom number formatter)
                    case Il2Native.IL.Ir.Opc.Call when n.X is MethodDesc { Signature.IsStatic: false, Signature.Length: 0 } gm && gm.OwningType.IsObject && gm.GetName() == "GetType":
                        H("System", "Type", "FromId", "GetType");
                        break;
                    case Il2Native.IL.Ir.Opc.CastClass or Il2Native.IL.Ir.Opc.UnboxAny or Il2Native.IL.Ir.Opc.Unbox:
                        H("Il2Native.Runtime", "ThrowHelpers", "InvalidCast", "cast");
                        break;
                    case Il2Native.IL.Ir.Opc.RefAnyVal:
                        // (rt.throw_new InvalidCastException, Runtime2.ThrowNew: the exception made and its constructor called by
                        // generated code, so the constructor's receiver is unknown)
                        if (_ctx.SystemModule.GetType("System"u8, "InvalidCastException"u8, throwIfNotFound: false) is DefType ice
                            && DefaultConstructor(ice) is { } icec && seen.Add(new RuntimeHelperNode(icec)))
                        {
                            r.Add((new ConstructedNode(ice), "rt.throw_new"));
                            r.Add((new RuntimeHelperNode(icec), "rt.throw_new"));
                        }
                        break;
                    case Il2Native.IL.Ir.Opc.LdSFld or Il2Native.IL.Ir.Opc.StSFld or Il2Native.IL.Ir.Opc.LdSFldA when n.X is FieldDesc { OwningType: MetadataType { HasStaticConstructor: true } }:
                        H("Il2Native.Runtime", "ThrowHelpers", "TypeInitFailed", "static constructor check (Statics.cs)");
                        break;
                    case Il2Native.IL.Ir.Opc.Call or Il2Native.IL.Ir.Opc.NewObj when n.X is MethodDesc { OwningType: MetadataType { HasStaticConstructor: true } } cm && cm.Signature.IsStatic || n.Op == Il2Native.IL.Ir.Opc.NewObj:
                        H("Il2Native.Runtime", "ThrowHelpers", "TypeInitFailed", "static constructor check (Statics.cs)");
                        break;
                }
            }
        return r;
    }


    /// <summary>The static constructors of the types the engine's host answered as preinitialized and the preinit manager
    /// refused since, which the engine has not marked; sorted by name (lowering's refusals may come from parallel waves).</summary>
    static List<MethodDesc> RefusedCctors(IlCompiler host, Result r)
    {
        var list = new List<MethodDesc>();
        if (host.PreinitOff) return list;
        List<MetadataType> refusals;
        lock (host.PreMgr.Refusals) refusals = new List<MetadataType>(host.PreMgr.Refusals);
        foreach (var t in refusals)
        {
            bool seen;
            lock (host._preinitSeen) seen = host._preinitSeen.TryGetValue(t, out var pre) && pre != null;
            if (seen && t.GetStaticConstructor() is { } cc && !r.IsMarked(new MethodNode(cc))) list.Add(cc);
        }
        list.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
        return list;
    }

    /// <summary>The engine of a compile, its roots set and nothing run: the host compiler its imports record into, and the sources
    /// (the methods' imports, lowering's needs, reflection, shared generic code).</summary>
    (IlCompiler Host, Engine Engine, MethodSource Source, EngineOptions Options) FlowEngine(MethodDesc? entry)
    {
        // (the engine's imports are a compiler of their own: what they record into its facts is the engine's, not lowering's)
        var x = new IlCompiler(_ctx) { BackEnd = BackEnd, StackSize = StackSize, MaxPages = MaxPages, Lenient = Lenient, Checked = Checked, _round = 0, FinalRound = false };
        CarryOver(x);
        x._pluginState = _pluginState;
        // (the plugin pass's analysis imports with no preinitialization, Preinit/Emit.cs PreinitOff)
        x._pluginAnalysis = _pluginAnalysis;
        x.DataflowCheck = DataflowCheck;
        x._flowEntry = entry;
        x._flowHost = true;
        IDataflowHost h = x;
        var roots = new List<MethodDesc>();
        var rootSet = new HashSet<MethodDesc>();
        foreach (var m in h.Roots(entry)) if (rootSet.Add(m)) roots.Add(m);
        if (x.Facts.Cache == null) { x.Facts.Cache = Facts.Cache ?? new ImportCache(); if (Facts.Cache == null) x.ConfigureImportCache(x.Facts.Cache); }
        var src = new MethodSource(h, roots);
        var o = new EngineOptions { ImportConfig = x.DataflowImportConfig(), Check = DataflowCheck is "1" or "log" or "trap" };
        // (a source that is not monotone is counted and named: the sources the other pieces own are not all yet)
        if (o.Check) { o.CheckLog = true; o.CheckPrint = DataflowCheck == "log"; }
        src.Facets.Add(new ShapeFacet(x));
        var sources = new List<IDependencySource> { src, new LoweringNeedsSource(x) };
        // (reflection's sources and facet: what reflection asks of a type is part of the fixed point lowering reads)
        // (the dependencies of shared generic code, InstantiationSource (Reach/Dataflow/Instantiation.cs), the source lowering's
        // own check holds its lowered bodies to (CanonicalSpecs.cs NoteInstDeclared, CheckInstDeclared): what a lookup node of a marked shared
        // body calls and makes (a static of a template its owner constructed, TryRdStaticAddr), and the specs and records it names)
        var inst = new InstantiationSource(GenericsSource.Bodies(h));
        var rf = new ReflectionSource(h, h.TypeSystem, inst);
        src.Facets.Add(rf);
        sources.AddRange(rf.Sources);
        sources.Add(inst);
        // (the single-threaded build is compiled again as the threaded one once Threads.SpawnCore is reached: the engine stops when
        // it marks it rather than at the solve after it; so for the features, Threads.cs EarlyStop)
        o.OnMarked = EarlyStop();
        // (the batch's imports on several threads, their results applied in node-id order as before: the fixed point and the module do not
        // depend on it; IL2NATIVE_ENGINE_WORKERS=n that many)
        o.Executor = EngineExecutor();
        var e = new Engine(sources, o);
        e.Root(new RootNode("program"), "roots");
        // (the keepers' helpers are the plan's own, known before the solve; the groups' and the parts' are declared by the constructed types
        // that make them possible (LoweringNeeds): the engine is never resumed after the solve)
        if (Il2Native.IL.Memory.Pipeline.Planned) e.Root(new KeyNode(PlanKeepers), "the memory plan");
        return (x, e, src, o);
    }

    /// <summary>The module of a lowered program and the compile's reports.</summary>
    byte[] FlowEmit(IlCompiler c, Result r, MethodDesc? entry, bool trace, Action<string> report)
    {
                c.WriteLinkSites();
                c._solver?.CheckEncodable();
                var bytes = c.Emit(c._main);
                if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_MISSES") is { Length: > 0 } softFile)
                    AppendShared(softFile, c.SoftMisses.Select(x => $"{Program(entry)}	0	Soft	False	{x.What}	{x.By}	{x.Node}".Replace('\n', ' ')));
                ReportMisses(c, entry);
                c.ReportRequiresWarnings(r);
                Diagnostics.AddRange(c.Diagnostics);
                FinalTypes = c.FinalTypeMap(); FinalEscape = c._escape; SourceMap = c.SourceMap;
                if (KeepLowerer) Lowerer = c;
                if (trace) report($"lowered once, {c._functions.Count} functions");
                // (IL2NATIVE_DATAFLOW_READS=text: each node whose name contains text, its arguments' cells and its last reads, as MethodSource.Probe)
                if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_READS") is { Length: > 0 } rt)
                    foreach (var n in r.Nodes)
                        if (n.ToString()!.Contains(rt, StringComparison.Ordinal))
                        {
                            var argTexts = new List<string>();
                            if (n is MethodNode { Method: var mm })
                                for (int i = 0; i < mm.Signature.Length + (mm.Signature.IsStatic ? 0 : 1); i++) argTexts.Add(r.Value(new Cell('a', mm, i)).ToString());
                            var args = string.Join(", ", argTexts);
                            Console.Error.WriteLine($"dataflow reads: {n}{(r.IsLive(n) ? "" : " (not live)")} args({args}) :: {string.Join(" | ", r.Reads(n))}");
                        }
                if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_GRAPH") is { Length: > 0 } g) { using var w = new System.IO.StreamWriter(g); r.WriteGraph(w); }
                return bytes;
    }

    /// <summary>Lines appended to a file several compiles write at once (the gates' lists): tried again while another holds it.</summary>
    static void AppendShared(string file, IEnumerable<string> lines)
    {
        var text = lines.ToList();
        for (int i = 0; ; i++)
            try { System.IO.File.AppendAllLines(file, text); return; }
            catch (System.IO.IOException) when (i < 200) { System.Threading.Thread.Sleep(5 + i % 20); }
    }

    /// <summary>The scan's steps that read the fixed point whole (ME-A.3), run by the request pass (RequestPass.cs) each time the engine stops,
    /// before the solve: what they find that the fixed point has not marked is rooted and the engine resumes, as for a generator's request. No
    /// step reads the solve. Three kinds, none of which a source can declare as its node is processed:
    /// - the final view's rules: a cell Top at the fixed point that lowering reads as Bottom (FinalView.ReadsAsBottom). "Is Top" is not
    ///   monotone (a later contribution makes it false), so it is asked of the fixed point, not of a node's processing;
    /// - the closures over the program's reflection flow: the records' queries and what they make, resolved once over every live summary. An
    ///   object the flow asks the Type of is any constructed type its static type admits (FlowSolver's fallback), never fewer than the type
    ///   sets give lowering's records after the solve;
    /// - the box-from-id closure (Memory/BoxesFromIds.cs, the rule the solver's load uses).
    /// The made-types runtime: once shared code can serve instances made at run time (CanonActive), RequestDynTypes and UnivArrayConstructed's
    /// DynTypes entry points and template arrays.</summary>
    internal List<(DepNode, string)> ScanSteps(Result r)
    {
        var roots = new List<(DepNode, string)>();
        void Add(DepNode n, string why) { if (!r.IsMarked(n)) roots.Add((n, why)); }
        var live = new List<DepNode>(r.LiveNodes);
        var summaries = new List<Il2Native.IL.Memory.MethodSummary>();
        foreach (var n in live) if (n is MethodNode { Method: var lm } && r.Summary(lm) is { } ls) summaries.Add(ls);
        var constructed = new List<TypeDesc>();
        foreach (var n in live) if (n is ConstructedNode cn) constructed.Add(cn.Type);
        // (lowering's flow wired as its records wire it (MakeType, MakeMethod, GenericMethods: MemberRecords.cs ResolveMemberQueries) over the
        // summaries the request pass merged)
        ResolveMemberQueries();
        // (the scan's flow: every live method's, resolved once)
        var scanFlow = new FlowSolver();
        var indirect = new HashSet<MethodDesc>();
        foreach (var s in summaries) { if (s.Flow != null) scanFlow.Add(s.Flow); foreach (var fm in s.FunctionPointers) indirect.Add(fm); }
        scanFlow.MakeType = Facts.Flow.MakeType; scanFlow.MakeMethod = Facts.Flow.MakeMethod; scanFlow.GenericMethods = Facts.Flow.GenericMethods;
        // (no solve: an object's types are its static type's constructed cone (FlowSolver.Merge's fallback), a superset of the type sets')
        scanFlow.ExactTypes = (_, _) => null; scanFlow.TypeSetsReady = () => true;
        IEnumerable<TypeDesc> derived(TypeDesc st)
        {
            foreach (var t in constructed)
                if (t == st || t is not ParameterizedType && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any) && st is not ParameterizedType && t.CanCastTo(st)) yield return t;
        }
        var scanQueries = scanFlow.Resolve(m => indirect.Contains(m) || Facts.IsIndirect(m), FlowSolver.Annotation, derived, _ => { });
        // (every query the records will answer, reflected by the engine as its own flow's are: the bodies, thunks and records it needs)
        foreach (var q in scanQueries.Distinct())
        {
            if (q.Target is { } qt && (qt.IsGenericDefinition || qt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))) continue;
            int members = ReflectionSource.Members(q.Kind, q.Scope, q.Arity);
            Add(q.Target == null ? new ReflectedNode(_ctx.GetWellKnownType(WellKnownType.Object), members | ReflectionSource.AnyType, q.Name) : new ReflectedNode(q.Target, members, q.Name), "scanner: a query the records answer");
        }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1") Console.Error.WriteLine($"scan: queries {scanQueries.Count} sinks {scanFlow.UnknownUnnamedSinks.Count}");
        // (the members a library that needs unreferenced code finds by a name it or the program holds as a string literal, on the framework
        // types the program constructs or names (MemberRecords.LiteralNames, the record's rule): reflected by name, so the engine marks their
        // bodies and thunks as it does any named query's)
        var scanLiteral = LiteralNames(scanFlow.UnknownUnnamedSinks);
        if (scanLiteral != null)
        {
            var unnamed = scanQueries.Where(q => q.Target == null && q.Name == null && q.Kind is not (QKind.Ctor or QKind.Array)).Distinct().ToList();
            if (unnamed.Count > 0)
            {
                var targets = new HashSet<TypeDesc>(constructed);
                targets.UnionWith(Facts.TypeObjects);
                foreach (var t in targets.OrderBy(t => t.ToString(), StringComparer.Ordinal))
                {
                    if (t is not MetadataType mt || mt.IsGenericDefinition || mt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || !NotCanon(mt) || !IsFrameworkModule(mt)) continue;
                    var indexer = DefaultMemberName(mt);
                    foreach (var nm in MemberNamesOf(mt))
                        if (scanLiteral.Has(mt, nm) || nm == indexer)
                            foreach (var q in unnamed) Add(new ReflectedNode(mt, ReflectionSource.Members(q.Kind, q.Scope, q.Arity) | ReflectionSource.FromAny, nm), "scanner: a member a literal names");
                }
            }
        }
        bool canon = CanonActive;
        if (Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1") Console.Error.WriteLine($"scan: canon {canon} opendefs {Facts.Flow.OpenDefs.Count} unknown {Facts.Flow.OpenUnknownDef} methods {Facts.Flow.OpenMethodDefs.Count} made arrays {MadeArraysWanted()}");
        if (canon)
        {
            foreach (var name in s_dynTypesHelpers) if (HelperMethod("Il2Native.Runtime", "DynTypes", name) is { } hm) Add(new RuntimeHelperNode(hm), "scanner: made types' runtime");
            Add(new ConstructedNode(_ctx.CanonType.MakeArrayType()), "scanner: made arrays' template");
            Add(new ConstructedNode(_ctx.CanonType.MakePointerType().MakeArrayType()), "scanner: made pointer vectors' template");
            // (shared code's run time, asked by the lowering of canonical bodies: CanonicalLookups.cs, CanonicalSpecs.cs)
            foreach (var hn in s_sharedCodeHelpers) { var hp = hn.Split('.'); if (HelperMethod("Il2Native.Runtime", hp[0], hp[1]) is { } sh) Add(new RuntimeHelperNode(sh), "scanner: shared code's run time"); }
        }
        // (the marked instance methods no receiver reached, which the engine did not import but lowering lowers (their facts' Top read as
        // Bottom): their receiver unknown, so the engine reaches what their bodies call)
        foreach (var n in live)
            if (n is MethodNode { Method: var rm } && !rm.Signature.IsStatic && !rm.IsAbstract && !LoweredInline(rm) && r.Value(new Cell('a', rm, 0)).State == Val.S.Top && !NeverMade(rm))
                roots.Add((new ReceiverUnknownNode(rm), "scanner: lowered with no receiver"));
        // (the marked methods lowered as bodies with an argument other than `this` no seen call passed, which lowering reads
        // as Bottom (FinalView.ReadsAsBottom): that argument unknown, so the engine reaches what the body calls with it, as lowering lowers it)
        foreach (var n in live)
            if (n is MethodNode { Method: var am } && !am.IsAbstract && !LoweredInline(am))
                for (int i = am.Signature.IsStatic ? 0 : 1, k = am.Signature.Length + (am.Signature.IsStatic ? 0 : 1); i < k; i++)
                    if (FinalView.ReadsAsBottom(r, new Cell('a', am, i))) Add(new ArgumentUnknownNode(am, i), "scanner: lowered with an argument no call passed");
        // (a dispatch the final body makes on an argument whose value its propagation has Top, which the import declared no slot
        // use for, is lowered as a dispatch, which asks for the slot's use (DispatchFor): declared where the receiver is still Top at the fixed
        // point (the site's cell, MethodSource.TopReceiverSlots) while the argument's own cell is not (lowering reads that Top as Bottom, and
        // may then call a known target), and not in a method the rules above give an unknown argument (its import comes again))
        {
            var again = new HashSet<MethodDesc>();
            foreach (var (rn, _) in roots) if (rn is ReceiverUnknownNode { Method: var um }) again.Add(um); else if (rn is ArgumentUnknownNode { Method: var am2 }) again.Add(am2);
            foreach (var o in r.Set(MethodSource.TopReceiverSlots))
                if (o is TopReceiverSlot { Method: var tm, Slot: var ts, Arg: var ta } site && !again.Contains(tm) && r.IsLive(new MethodNode(tm))
                    && r.Value(new Cell('x', site)).State == Val.S.Top && !FinalView.ReadsAsBottom(r, new Cell('a', tm, ta)))
                    Add(MethodSource.SlotUse(ts), "scanner: a dispatch on a receiver the engine has none of");
        }
        // (a box-from-id site is marked: the value types a type object can exist for (Memory/BoxesFromIds.cs, the closure the solver's load
        // computes), which lowering constructs when it lowers the site, IlCompiler.BoxFromIdConstructed)
        bool boxSite = false;
        foreach (var n in live) if (n is MethodNode { Method: var bm } && Il2Native.IL.Memory.Solver.IsBoxFromIdSite(bm)) { boxSite = true; break; }
        if (boxSite) foreach (var bt in Il2Native.IL.Memory.Solver.BoxFromIdTypesOf(summaries, constructed)) Add(new ConstructedNode(bt), "scanner: a box from a type id");
        // (the canonical instances of the open definitions reflection makes types from, OpenGenerics.cs OpenGenericInstances: reflected
        // whole as lowering's member records reflect them, MemberRecords.cs RequestMemberRecords)
        foreach (var gt in OpenGenericInstances(scanFlow))
        {
            // (Activator makes one of a made type through its template's constructor, Activation.cs RequestActivation)
            if (r.IsMarked(ActivationNode.Instance) && ActivationOf(gt) is { how: 0 or 3, ctor: { } actor }) Add(new MethodNode(actor), "scanner: a shared instance's constructor");
            Add(new ReflectedNode(gt, ReflectionSource.Members(QKind.Member, QInstance | QStatic | QPublic | QNonPublic, -1)), "scanner: an open definition's shared instance");
        }
        bool invoker = InvokerReachedIn(m => r.IsMarked(new MethodNode(m)), "RuntimeMethodInfo", "InternalInvoke");
        // (the shared instances of the generic methods a MakeGenericMethod not followed can be made on, OpenGenerics.cs OpenGenericMethodInstances,
        // over the scan's flow and the generic methods the engine reflected: lowering's records list each (MembersOf's extras) with the query of
        // its name on its owner (MemberRecords.cs MadeMethodQuery), and its invoke thunk once the invoker is reached (ExtraThunked))
        {
            // (and the Enumerable methods a marked Queryable method stands for, OpenGenerics.cs QueryableCounterparts: made methods as those are)
            var queryable = new List<MethodDesc>();
            foreach (var n in live) if (n is MethodNode { Method: { HasInstantiation: true } qm }) queryable.Add(qm);
            foreach (var mm in OpenGenericMethodInstances(scanFlow, r.Set(ReflectionSource.ReflectedGenericMethods).OfType<MethodDesc>()).Concat(QueryableCounterparts(queryable)).Distinct().ToList())
            {
                if (MadeMethodQuery(mm) is not { Target: { } qt } mq || qt.IsGenericDefinition || !NotCanon(qt)) continue;
                Add(new ReflectedNode(qt, ReflectionSource.Members(mq.Kind, mq.Scope, mq.Arity), mq.Name), "scanner: a shared generic method instance's name");
                if (invoker && ExtraThunked(mm)) Add(new MethodNode(ReflectionThunk.ForMethod(mm)), "scanner: a shared generic method instance's invoke thunk");
            }
        }
        // (Delegate.Method is asked (Delegate.GetMethodImpl, which reads Rt.DelegateMethodEntry, is marked): the methods of the delegates the
        // marked bodies make are listed, DelegateMethods.cs DelegateMethodQueriesOf: their queries, and a generic instance's invoke thunk)
        if (HelperMethod("System", "Delegate", "GetMethodImpl") is { } gmi && r.IsMarked(new MethodNode(gmi)))
        {
            var seenTargets = new HashSet<MethodDesc>();
            void Query(MemberQuery q) { if (q.Target is { } qt && !qt.IsGenericDefinition && NotCanon(qt)) Add(new ReflectedNode(qt, ReflectionSource.Members(q.Kind, q.Scope, q.Arity), q.Name), "scanner: a delegate's method"); }
            void Extra(MethodDesc xm) { if (invoker && ExtraThunked(xm)) Add(new MethodNode(ReflectionThunk.ForMethod(xm)), "scanner: a delegate's generic method's invoke thunk"); }
            foreach (var s in summaries)
                foreach (var d in s.Delegates) if (seenTargets.Add(d.Target)) DelegateMethodQueriesOf(d.Target, constructed, Query, Extra);
        }
        // (ldtoken of a field, method or constructor in a marked body (FieldInfo.GetFieldFromHandle, MethodBase.GetMethodFromHandle, the
        // expression trees the C# compiler writes over members): the handle is the record entry, DelegateMethods.cs TokenQueriesOf: its queries,
        // and a generic instance's invoke thunk)
        {
            void Query(MemberQuery q) { if (q.Target is { } qt && !qt.IsGenericDefinition && NotCanon(qt)) Add(new ReflectedNode(qt, ReflectionSource.Members(q.Kind, q.Scope, q.Arity), q.Name), "scanner: a member's handle"); }
            void Extra(MethodDesc xm) { if (invoker && ExtraThunked(xm)) Add(new MethodNode(ReflectionThunk.ForMethod(xm)), "scanner: a handle's generic method's invoke thunk"); }
            foreach (var n in live)
                if (n is MethodNode { Method: var tm })
                    foreach (var o in TokenMembersOf(tm)) TokenQueriesOf(o, Query, Extra);
        }
        // (a query whose Type is not followed reaches every type the program has the Type object of, as lowering's anyTarget has them
        // (MemberRecords.cs RequestMemberRecords: the constructed types and the type objects); the engine's rule follows the constructed ones
        // (Reflection.cs Reflected), so the type objects it does not construct are reflected here, by lowering's own filter, UnknownReaches)
        var anyNodes = live.OfType<ReflectedNode>().Where(rn => (rn.Members & ReflectionSource.AnyType) != 0).ToList();
        if (anyNodes.Count > 0)
        {
            var constructedSet = r.Set(ReflectionSource.AllConstructed).OfType<TypeDesc>().ToHashSet();
            foreach (var x in r.Set(ReflectionSource.TypeObjects).OfType<TypeDesc>().ToList())
                if (x is MetadataType t && !constructedSet.Contains(t) && !t.IsGenericDefinition && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(t))
                    foreach (var rn in anyNodes)
                    {
                        var (kind, scope, arity, _) = ReflectionSource.Decode(rn.Members);
                        if (UnknownReaches(t, new MemberQuery(null, kind, rn.Name, scope, arity)))
                            Add(new ReflectedNode(t, rn.Members & ~ReflectionSource.AnyType | ReflectionSource.FromAny, rn.Name), "scanner: a query not followed, on a type object");
                    }
        }
        // (a query whose Type and name are not followed keeps, on the framework types lowering's anyTarget has (the constructed types and the
        // type objects), the members whose names a library that needs unreferenced code or the program holds as literals (MemberRecords.cs
        // MembersOf, LiteralQuery and LiteralMemberNames, over LiteralNames of the scan's flow): each such name is reflected here)
        if (scanLiteral != null)
        {
            var unnamedNodes = anyNodes.Where(rn => rn.Name == null).ToList();
            if (unnamedNodes.Count > 0)
                foreach (var x in r.Set(ReflectionSource.AllConstructed).OfType<TypeDesc>().Concat(r.Set(ReflectionSource.TypeObjects).OfType<TypeDesc>()).Distinct().ToList())
                    if (x is MetadataType t && !t.IsGenericDefinition && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(t))
                        foreach (var rn in unnamedNodes)
                        {
                            var (kind, scope, arity, _) = ReflectionSource.Decode(rn.Members);
                            if (kind == QKind.Array || !LiteralQuery(new MemberQuery(null, kind, null, scope, arity), t)) continue;
                            foreach (var nm in LiteralMemberNames(t, scanLiteral)) Add(new ReflectedNode(t, rn.Members & ~ReflectionSource.AnyType | ReflectionSource.FromAny, nm), "scanner: a literal member name");
                        }
        }
        return roots;
    }

    /// <summary>Lowering's state that the scan decides and that no node stands for (ME-A.3: once, after the solve and before lowering; the
    /// scan is not touched): a function pointer shared code takes of a static method is fat, and every calli of its signature tests for one
    /// (FunctionLowering's CallI), so the signatures are known before any calli is lowered, from the marked shared bodies' IL. CanonActive is
    /// the compilation's (CanonState.Known), which the scan's steps settled.</summary>
    internal void NoteFatSignatures(Result r)
    {
        if (!CanonActive) return;
        foreach (var n in r.LiveNodes)
            if (n is MethodNode { Method: var sm } && sm.IsSharedByGenericInstantiations && sm.GetTypicalMethodDefinition() is EcmaMethod sem && Internal.IL.EcmaMethodIL.Create(sem) is { } sil0)
            {
                // (the tokens read in the shared body's own instantiation: a method of the definition's has !!0 in its signature (f199))
                Internal.IL.MethodIL sil = sm != sem ? new Internal.IL.InstantiatedMethodIL(sm, sil0) : sil0;
                var rd = new Internal.IL.ILReader(sil.GetILBytes());
                while (rd.HasNext)
                {
                    var op = rd.ReadILOpcode();
                    if (op == Internal.IL.ILOpcode.ldftn) { if (sil.GetObject(rd.ReadILToken()) is MethodDesc { Signature.IsStatic: true } fat) NoteFatSigOf(fat); }
                    else rd.Skip(op);
                }
            }
    }

    static readonly string[] s_sharedCodeHelpers = ["DynDict.Fill", "DynDict.Of", "DynTypes.Allocate", "DynTypes.CastFailed", "DynTypes.ClosureContext", "DynTypes.ClosureTarget", "DynTypes.ContextFor", "DynTypes.ContextObject", "DynTypes.ContextOf", "DynTypes.FatPointer", "DynTypes.MakeClosure", "DynTypes.MethodContext", "DynTypes.NewRefArray", "DynTypes.ReleaseThreadBlocks"];
    static readonly string[] s_storeRegionHelpers = ["StoreLockIf", "StoreLockAtIf", "StoreUnlockIf", "RegionExchange"];
    static readonly string[] s_retainSlowHelpers = ["LoadRetainSlow", "RunDeferredDestroys"];
    static readonly string[] s_partListHelpers = ["PartListAttach", "PartListDetachAt", "PartListDetachAll", "PartListDetachItem"];

    static readonly string[] s_dynTypesHelpers = ["Entry", "Forward", "IsInstance", "Unsupported", "StaticBase", "EnsureStatics", "LookupOn", "ArrayStore", "NewDynArray", "CloneArray", "ArrayFor"];
    static readonly string[] s_univArrayHelpers = ["UnivTypeElemSizeImpl", "UnivRetainContents", "UnivRankCode", "UnivNoteImpl", "UnivExactId", "UnivElemSize", "UnivDestroy", "UnivCounted", "UnivCopy", "UnivClear", "UnivAssign", "UnivArenaVisit", "UnivArenaIsSlot", "UnivArenaClear"];

    /// <summary>Lowering's requests outside the fixed point (2.4): a hard error under IL2NATIVE_DATAFLOW_CHECK=1, listed with
    /// =log; counted on stderr and in IL2NATIVE_DATAFLOW_REQUIRE_LOG (one line per compile).</summary>
    void ReportMisses(IlCompiler c, MethodDesc? entry)
    {
        var all = c.FlowMisses;
        var misses = new List<(DepNode Node, MethodDesc? By, string What, bool Primary)>();
        foreach (var m in all) if (m.Primary) misses.Add(m);
        var shown = new List<string>(misses.Count);
        foreach (var m in misses) shown.Add((m.Node + " <- " + (m.By?.ToString() ?? "") + " " + m.What).Replace('\t', ' ').Replace('\n', ' '));
        var listed = new List<string>(misses.Count);
        foreach (var m in misses) listed.Add($"  {m.Node} <- {(m.By != null ? m.By + " " : "")}{m.What}");
        DataflowMisses = all.Count; DataflowPrimaryMisses = misses.Count; DataflowTraps = c.DataflowTraps;
        if (s_requireLog != null)
            lock (s_requireLogLock)
                AppendShared(s_requireLog, [$"{Program(entry)}\t{misses.Count}\t{all.Count}\t" +
                    string.Join(" | ", shown) + $"\t{c.DataflowTraps}"]);
        if (all.Count == 0) return;
        var text = string.Join("\n", listed);
        if (DataflowCheck == "1") throw new InvalidOperationException($"dataflow: lowering asked for {all.Count} nodes the fixed point did not mark ({misses.Count} by marked code or generated parts):\n{text}");
        Console.Error.WriteLine($"dataflow: lowering asked for {all.Count} nodes the fixed point did not mark, {misses.Count} by marked code or generated parts{(DataflowCheck == "log" ? ":\n" + text : "")}");
    }

    /// <summary>How many of the nodes are a T.</summary>
    static int CountOf<T>(IEnumerable<DepNode> nodes) where T : DepNode
    {
        int k = 0;
        foreach (var n in nodes) if (n is T) k++;
        return k;
    }

    static readonly object s_requireLogLock = new();

    /// <summary>The engine's import executor (one per process: its threads are kept for the next compile): IL2NATIVE_ENGINE_WORKERS=n
    /// workers (0 or unset: serial, null). Off by default: ci on 42dd4f25 found imports that are not thread-safe (f125: a
    /// collection changed concurrently; f208: an invalid module; wrong output in f197, f504 and others).</summary>
    static Il2Native.IL.Reach.Dataflow.IImportExecutor? EngineExecutor()
    {
        int n = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_ENGINE_WORKERS"), out int w) && w > 0 ? w : 0;
        if (n < 2) return null;
        lock (s_requireLogLock)
        {
            if (s_engineExec == null || s_engineExec.Workers != n) s_engineExec = new EngineImports(new Il2Native.IL.Cache.ParallelImportExecutor(n), n);
            return s_engineExec;
        }
    }
    static EngineImports? s_engineExec;

    sealed class EngineImports(Il2Native.IL.Cache.ParallelImportExecutor p, int workers) : Il2Native.IL.Reach.Dataflow.IImportExecutor
    {
        public readonly int Workers = workers;
        int _busy;
        // (a second compile of the process while one runs its batch: its batch one after the other)
        public void Run(IReadOnlyList<Il2Native.IL.Reach.Dataflow.MethodNode> batch, Action<Il2Native.IL.Reach.Dataflow.MethodNode> importOne)
        {
            if (System.Threading.Interlocked.Exchange(ref _busy, 1) == 1) { foreach (var n in batch) importOne(n); return; }
            try { p.Run(batch, importOne); }
            finally { System.Threading.Volatile.Write(ref _busy, 0); }
        }
    }
    static string Program(MethodDesc? entry) => entry?.OwningType.GetTypeDefinition() is MetadataType t ? t.Module.ToString() ?? "-" : "-";
}

