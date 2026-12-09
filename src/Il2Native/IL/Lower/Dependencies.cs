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
// - IlCompiler.CompileDataflow: the engine to its fixed point, then lowering once over its final facts; after the memory
//   solve, what lowering had to import late becomes roots of the same engine, which resumes (2.5).
using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

/// <summary>The engine's final facts as lowering reads them: a cell still Top for want of a contribution (an argument of a method
/// no seen call reached, the return of a method never imported) is read as Bottom, as a finished round's facts are, so what
/// lowering imports outside the marked set is sound. A return that is Top for a method that was imported is its fixed-point value
/// (no return of it runs) and is read as the engine read it.</summary>
sealed class FinalView(Result r) : IFactView
{
    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE") == "1";
    static readonly bool s_noArgTop = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ARG_TOP") == "1";
    static readonly bool s_noTrapNoReturn = Environment.GetEnvironmentVariable("IL2NATIVE_NO_TRAP_NO_RETURN") == "1";
    public Val Value(Cell c)
    {
        var v = r.Value(c);
        // (a return that is Top for a method that was imported: no return of it can run (it always throws), as the engine read it)
        if (v.State == Val.S.Top && c.Kind == 'r' && c.Key is MethodDesc rm && r.Value(new Cell('h', rm)).State != Val.S.Top) return v;
        // (the return of a method lowering makes a trap because no receiver reaches it (Result.NoReceiver): no call of it returns, as the engine
        // read it, so lowering does not lower the code after such a call, which the engine never found executable (its slots and constructions
        // were lowering's misses: CompileListInit's ICollection<ElementInit>.Count in f134, f218, f449). IL2NATIVE_NO_TRAP_NO_RETURN=1: Bottom)
        if (v.State == Val.S.Top && c.Kind == 'r' && c.Key is MethodDesc tm && !s_noTrapNoReturn && r.NoReceiver(tm)) return v;
        // (an argument of a marked method that no executable call passes a value to (not the receiver: NoReceiver's trap has it): the engine
        // imported the body with it Top, so the code that depends on it is dead to the engine, which declared nothing for it; lowering reads it
        // the same, rather than lowering that code and asking for what it calls (the expression programs' misses: CompileListInit's
        // initializers). IL2NATIVE_NO_ARG_TOP=1: Bottom)
        if (v.State == Val.S.Top && c.Kind == 'a' && !s_noArgTop && c.Key is MethodDesc am && (c.Index >= 1 || am.Signature.IsStatic) && r.IsMarked(new MethodNode(am))) return v;
        if (v.State == Val.S.Top && c.Kind is 'a' or 'r')
        {
            if (s_trace && r.IsMarked(c.Key is MethodDesc m ? new MethodNode(m) : new KeyNode("-"))) Console.Error.WriteLine($"dataflow: lowering reads Top as Bottom: {c}");
            return Val.Bottom;
        }
        return v;
    }
    public TypeSet Types(Cell c) { var t = r.Types(c); return t.IsTop ? TypeSet.Bottom : t; }
    public IReadOnlyCollection<object> Set(Cell c) => r.Set(c);
    public bool IsMarked(DepNode n) => r.IsMarked(n);
}

/// <summary>What each node's lowering will ask for that the IR's summaries do not show, beside
/// the import's own source (the engine runs both for the node kinds both handle).</summary>
sealed class LoweringNeedsSource(IlCompiler c) : IDependencySource
{
    public bool Handles(DepNode n) => n is MethodNode or ConstructedNode or RootNode or GeneratedNode or RuntimeHelperNode or KeyNode or ReceiverUnknownNode;
    public void Dependencies(DepNode n, IFactView facts, IDepSink sink) => c.LoweringNeeds(n, facts, sink);
}

/// <summary>The runtime helpers an import's IR shape makes lowering call:
/// the union over every import of the method, so the method's processing stays monotone when a later import's shape (under
/// weaker facts) does not contain an earlier one's; declaring more costs size, never soundness.</summary>
/// <summary>A marked instance method's receiver is unknown (ScanRoots): no way in passed one, yet lowering lowers its body.</summary>
sealed class CollectSink(List<DepNode> into) : IDepSink
{
    public void Static(DepNode target, string reason) => into.Add(target);
    public void Conditional(DepNode condition, DepNode target, string reason) => into.Add(target);
    public void Contribute(Cell c, Val v) { }
    public void ContributeTypes(Cell c, TypeSet t) { }
    public void Add(Cell c, object member) { }
}

public sealed record ReceiverUnknownNode(MethodDesc Method) : DepNode { public override string ToString() => "receiver unknown " + Method; }

sealed class ShapeFacet(IlCompiler c) : IImportFacet
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, List<(DepNode Node, string Why)>> _seen = new();
    public void Imported(MethodDesc m, Il2Native.IL.Memory.ImportedMethod u, Il2Native.IL.Memory.MethodSummary s, IFactView facts, IDepSink sink)
    {
        if (c.DataflowNoNeeds || u.Body == null) return;
        var add = c.ShapeNeeds(u.Body);
        var all = _seen.AddOrUpdate(m, add, (_, old) => { var r = new List<(DepNode, string)>(old); foreach (var a in add) if (!r.Exists(o => o.Item1.Equals(a.Item1))) r.Add(a); return r; });
        foreach (var (node, why) in all) sink.Static(node, why);
    }
}

public sealed partial class IlCompiler
{
    /// <summary>Lowering's check against the fixed point (IL2NATIVE_DATAFLOW_CHECK): "1" a miss fails the compile, "trap" only the no-receiver traps report (misses counted), "log" lists the
    /// misses, null counts them.</summary>
    public string? DataflowCheck = s_flowCheck;
    /// <summary>After a Dataflow compile: the engine's resumes after the memory solve (2.5), and lowering's requests outside the
    /// fixed point (all, and those asked by marked code or generated parts).</summary>
    public int DataflowResumes { get; private set; }
    public int DataflowMisses { get; private set; }
    public int DataflowPrimaryMisses { get; private set; }
    /// <summary>After a Dataflow compile: the primary misses of every lowering, the ones the engine resumed from included (761).</summary>
    public int DataflowRequests { get; private set; }
    int _earlierPrimaryMisses;
    /// <summary>A test's switch (761): no lowering needs are declared, so the check must find the requests.</summary>
    public bool DataflowNoNeeds;
    /// <summary>After a Dataflow compile: the methods lowered as a trap because no receiver reaches them (NoReceiver).</summary>
    public int DataflowTraps;

    /// <summary>The fixed point lowering is checked against (IL2NATIVE_DATAFLOW=1); null: the rounds.</summary>
    Result? _flow;
    /// <summary>The requests lowering made for nodes the fixed point did not mark, each once, with its requester.</summary>
    internal readonly List<(DepNode Node, MethodDesc? By, string What, bool Primary)> FlowMisses = [];
    readonly HashSet<DepNode> _flowMissed = [];
    static readonly string? s_flowCheck = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_CHECK");
    static readonly string? s_requireLog = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_REQUIRE_LOG") is { Length: > 0 } rl ? rl : null;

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
        if (DataflowNoNeeds && n is not RuntimeHelperNode) return;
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
        switch (n)
        {
            case RootNode:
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
                break;
            case ReceiverUnknownNode { Method: var rm }:
                // (a marked method no way in passed a receiver to, which lowering lowers as a body all the same (FunctionFor, the inliner), its
                // facts' Top read as Bottom: its `this` unknown, so the engine imports it as lowering lowers it, ScanRoots)
                sink.Contribute(new Cell('a', rm, 0), Val.Bottom);
                DispatchFacts.UnknownReceiver(rm, sink);
                break;
            case RuntimeHelperNode { Helper: var h }:
                // (the generated code calls it with arguments of its own)
                sink.Static(new MethodNode(h), "helper");
                Unknown(h, sink);
                break;
            case KeyNode { Key: PlanGroups }:
                // (the memory plan has cycle groups: the group fallback's runtime, Groups.cs RequestGroupRuntime and the arena stores)
                foreach (var name in s_arenaHelpers) Helper(sink, "Il2Native.Runtime", "Rt", name, "the plan's groups");
                break;
            case KeyNode { Key: PlanParts }:
                foreach (var name in new[] { "PartRetainSlow", "PartReleaseSlow", "PartAttach", "PartDetach", "UpStore" }) Helper(sink, "Il2Native.Runtime", "Rt", name, "the plan's parts");
                break;
            case KeyNode { Key: PlanThreads }:
                // (the threaded build: the worker's entry and the parking exports (Threads.cs EmitThreadEntry), and with groups the store
                // regions and the counted loads (FunctionLowering.Threads.cs StoreRegionEnter/StoreRegionExchange, LoadRetainFn, LockExit))
                foreach (var name in new[] { "ParkAll", "ResumeAll", "ParkedCount", "LiveCount", "Run" }) Helper(sink, "Il2Native.Runtime", "Threads", name, "the threaded build");
                break;
            case KeyNode { Key: PlanThreadGroups }:
                foreach (var name in new[] { "ArenaRetainSlow", "ArenaReleaseSlow", "RunDeferredDestroys", "LoadRetainSlow", "StoreLockIf", "StoreLockAtIf", "RegionExchange", "StoreUnlockIf" })
                    Helper(sink, "Il2Native.Runtime", "Rt", name, "the threaded build's groups");
                break;
            case KeyNode { Key: PlanKeepers }:
                // (the plan returns a keeper: Memory/Plan.cs's Rt.ReturnKeepers calls)
                foreach (var name in new[] { "Hold", "HoldFrom", "Take" }) Helper(sink, "Il2Native.Runtime", "Rt+ReturnKeepers", name, "the plan's keepers");
                break;
            case ConstructedNode { Type: ArrayType { IsSzArray: true } ua } when !s_noScanDynTypes && ua.ElementType == ua.Context.UniversalCanonType:
                // (the universal array is constructed: its run time, UniversalArrays.cs UnivArrayConstructed)
                foreach (var name in s_univArrayHelpers) Helper(sink, "Il2Native.Runtime", "DynTypes", name, "the universal array's run time");
                break;
            case ConstructedNode { Type: ArrayType { ElementType.IsValueType: true } at }:
                // (a value element's box is made by the runtime: Constructed's rule)
                sink.Static(new ConstructedNode(at.ElementType), "element box");
                break;
            case ConstructedNode { Type: var dt } when dt.IsDelegate && !s_noDelegateLists && !dt.IsGenericDefinition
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
    /// run its code), nor a value type's, an interface's or the core's base classes'. IL2NATIVE_NO_UNMADE_TRAP=1: lowered.</summary>
    internal bool NeverMade(MethodDesc m)
    {
        if (s_unmadeTrace != null && m.ToString()!.Contains(s_unmadeTrace)) Console.Error.WriteLine($"unmade0 {m} flow {_flow != null}");
        if (s_noUnmadeTrap || _flow == null || m.Signature.IsStatic || m.OwningType is not MetadataType owner || owner.IsValueType || owner.IsInterface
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
    static readonly bool s_noUnmadeTrap = Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNMADE_TRAP") == "1";

    /// <summary>Off until core's half is in (every way in contributes `this`, Result.NoReceiver): read from the cell alone it is
    /// unsound, a method reached by reflection, a thunk or canonical code having its `this` Top (7,530 traps, 40 more failures
    /// in the default suite). IL2NATIVE_DATAFLOW_NORECEIVER=1 turns it on.</summary>
    // (IL2NATIVE_NO_GETTYPE_NEED=1: object.GetType() declares no Type.FromId need, ShapeNeeds)
    static readonly bool s_noGetTypeNeed = Environment.GetEnvironmentVariable("IL2NATIVE_NO_GETTYPE_NEED") == "1";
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

    /// <summary>The plan's helper families the solve picked: roots of the engine after the solve.</summary>
    IEnumerable<DepNode> PlanKeys()
    {
        if (Groups.Any) yield return new KeyNode(PlanGroups);
        if (Il2Native.IL.Memory.Pipeline.Planned) yield return new KeyNode(PlanKeepers);
        // (the plan has part pairs: Parts.cs's runtime. IL2NATIVE_NO_SCAN_PARTS=1: lowering asks for it)
        if (!s_noScanParts && Groups.AnyParts) yield return new KeyNode(PlanParts);
        // (the threaded build's runtime, which Finish asks for. IL2NATIVE_NO_SCAN_THREADS=1: lowering asks for it)
        if (!s_noScanThreads && ThreadBuild) yield return new KeyNode(PlanThreads);
        if (!s_noScanThreads && ThreadBuild && Groups.Any) yield return new KeyNode(PlanThreadGroups);
    }
    internal const string PlanThreads = "plan: threads", PlanThreadGroups = "plan: threaded groups";
    static readonly bool s_noScanAsyncCatch = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_ASYNC_CATCH") == "1";
    static readonly bool s_noScanDict = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_DICT") == "1";
    static readonly bool s_noScanLookups = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_LOOKUPS") == "1";
    static readonly bool s_noScanFRem = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_FREM") == "1";
    static readonly bool s_noQuickRescan = Environment.GetEnvironmentVariable("IL2NATIVE_NO_QUICK_RESCAN") == "1";
    static readonly bool s_noScanThreads = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_THREADS") == "1";
    internal const string PlanParts = "plan: parts";
    static readonly bool s_noScanParts = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_PARTS") == "1";
    static readonly bool s_noScanFrameObjects = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_FRAME_OBJECTS") == "1";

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

    /// <summary>What an import's IR shape makes lowering ask for: the runtime
    /// helpers FunctionLowering and the rt.* parts call for its operations. Conservative where lowering's choice depends on a
    /// fact it reads later (a null or bounds check lowering may drop): declaring more costs size, never soundness.</summary>
    internal List<(DepNode, string)> ShapeNeeds(Il2Native.IL.Ir.Body b)
    {
        var r = new List<(DepNode, string)>();
        var seen = new HashSet<DepNode>();
        void H(string ns, string type, string name, string why)
        {
            if (HelperMethod(ns, type, name) is { } m && seen.Add(new RuntimeHelperNode(m))) r.Add((new RuntimeHelperNode(m), why));
        }
        // (an async state machine's catch reports through Rt.OnAsyncCatch: FunctionLowering's catch, DebugInfo.OnAsyncCatchFn.
        // IL2NATIVE_NO_SCAN_ASYNC_CATCH=1: not declared)
        if (!s_noScanAsyncCatch && IsAsyncStateMachineMethod(b.Method)) H("Il2Native.Runtime", "Rt", "OnAsyncCatch", "async catch");
        // (shared code with lookups finds its dictionary at entry and fills a slot the first time (Lower/Dictionaries.cs PrepareDict,
        // DictSlotLocal): the two helpers, as InstantiationSource declares them with the rest of a lookup's needs (opt-in there).
        // IL2NATIVE_NO_SCAN_DICT=1: not declared)
        if (!s_noScanDict && IlCompiler.DictEnabled && Il2Native.IL.Reach.Dataflow.InstantiationSource.IsShared(b.Method))
        {
            bool lookups = false;
            foreach (var bl in b.Blocks)
            {
                foreach (var n in bl.Code) if (n.I != 0 && Il2Native.IL.Reach.Dataflow.InstantiationSource.RdTypeOf(b.Method, n, Il2Native.IL.Reach.Dataflow.InstantiationSource.Expressible) != null) { lookups = true; break; }
                if (lookups) break;
            }
            if (lookups) { H("Il2Native.Runtime", "DynDict", "Of", "dictionary"); H("Il2Native.Runtime", "DynDict", "Fill", "dictionary"); }
        }
        foreach (var bl in b.Blocks)
            foreach (var n in bl.Code)
            {
                // (a delegate over an instance method with a target lowering cannot see is not null: rt.delegate_null_this throws ArgumentException,
                // Runtime2.DelegateNullThis, FunctionLowering's newobj of a delegate. IL2NATIVE_NO_SCAN_DELEGATE_NULL=1: not declared)
                if (n.Op == Il2Native.IL.Ir.Opc.NewObj && !s_noScanDelegateNull && n.X is MethodDesc { OwningType.IsDelegate: true, Signature.Length: 2 } dctor && n.A.Length == 2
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
                    // (a floating remainder is the runtime's Rt.FMod: Rt.FRem)
                    case Il2Native.IL.Ir.Opc.Bin when n.Kind is Il2Native.IL.Ir.VK.F32 or Il2Native.IL.Ir.VK.F64 && (Il2Native.IL.Ir.BinOp)n.Sub is Il2Native.IL.Ir.BinOp.Rem && !s_noScanFRem:
                        H("Il2Native.Runtime", "Rt", "FMod", "rem.f");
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
                        // (the plan may put the object in the frame: FunctionLowering.Plan.cs AllocFrame. IL2NATIVE_NO_SCAN_FRAME_OBJECTS=1: not declared)
                        if (!s_noScanFrameObjects) H("Il2Native.Runtime", "Rt", "InitFrameObject", "a frame object");
                        break;
                    case Il2Native.IL.Ir.Opc.NewObj or Il2Native.IL.Ir.Opc.Box:
                        H("Il2Native.Runtime", "Rt", "AllocObject", "allocation");
                        if (!s_noScanFrameObjects) H("Il2Native.Runtime", "Rt", "InitFrameObject", "a frame object");
                        break;
                    case Il2Native.IL.Ir.Opc.TypeOf:
                        H("System", "Type", "FromId", "typeof");
                        break;
                    // (object.GetType() is an intrinsic: Runtime2 lowers it as Type.FromId of the object's type id, a helper call no seen
                    // call gives; undeclared, the first lowering lowered FromId and RuntimeType's names outside the fixed point, with no
                    // facts, and the types that code constructs (CultureNotFoundException from a culture-aware StartsWith) stayed roots
                    // of every later resume: Console.WriteLine(42) kept the whole custom number formatter)
                    case Il2Native.IL.Ir.Opc.Call when !s_noGetTypeNeed && n.X is MethodDesc { Signature.IsStatic: false, Signature.Length: 0 } gm && gm.OwningType.IsObject && gm.GetName() == "GetType":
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

    static readonly bool s_noScanDelegateNull = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_DELEGATE_NULL") == "1";
    static readonly bool s_noLoweredConstructed = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LOWERED_CONSTRUCTED") == "1";
    static readonly bool s_noLateWithBoxes = Environment.GetEnvironmentVariable("IL2NATIVE_NO_LATE_WITH_BOXES") == "1";
    static readonly bool s_noRefusedResume = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFUSED_PREINIT_RESUME") == "1";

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

    /// <summary>IL2NATIVE_DATAFLOW=1: the program reached by the dataflow engine (Reach/Dataflow), lowered once over its final
    /// facts; the memory solve's late needs resume the engine.</summary>
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    byte[] CompileDataflow(MethodDesc? entry)
    {
        var sw = Stopwatch.StartNew();
        // (the engine's imports are a compiler of their own: what they record into its facts is the engine's, not lowering's)
        var x = new IlCompiler(_ctx) { BackEnd = BackEnd, StackSize = StackSize, MaxPages = MaxPages, Lenient = Lenient, Checked = Checked, _round = 0, FinalRound = false };
        CarryOver(x);
        x._pluginState = _pluginState;
        x.DataflowNoNeeds = DataflowNoNeeds;
        x.DataflowCheck = DataflowCheck;
        x._flowEntry = entry;
        x._flowHost = true;
        IDataflowHost h = x;
        var roots = new List<MethodDesc>();
        var rootSet = new HashSet<MethodDesc>();
        foreach (var m in h.Roots(entry)) if (rootSet.Add(m)) roots.Add(m);
        if (ImportCache.On && x.Facts.Cache == null) { x.Facts.Cache = Facts.Cache ?? new ImportCache(); if (Facts.Cache == null) x.ConfigureImportCache(x.Facts.Cache); }
        var src = new MethodSource(h, roots);
        var o = new EngineOptions { ImportConfig = x.DataflowImportConfig(), Check = DataflowCheck is "1" or "log" or "trap" };
        // (a source that is not monotone is counted and named: the sources the other pieces own are not all yet)
        if (o.Check) { o.CheckLog = true; o.CheckPrint = DataflowCheck == "log"; }
        src.Facets.Add(new ShapeFacet(x));
        var sources = new List<IDependencySource> { src, new LoweringNeedsSource(x) };
        // (reflection's sources and facet: what reflection asks of a type is part of the fixed point lowering reads;
        // IL2NATIVE_NO_DATAFLOW_REFLECTION=1: not)
        if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_DATAFLOW_REFLECTION") != "1")
        {
            // (shared code's dictionary needs (InstantiationSource, after NativeAOT's GenericLookupResult dependencies): the lookups' helpers,
            // records and expressions, declared by the import as lowering asks for them. Opt-in: the engine imports shared methods lowering never
            // lowers (its dispatch is the solve's, tighter), and their lookups' helpers and records pull in code of their own (f210 +41 KB,
            // with the helpers alone too). IL2NATIVE_ENGINE_LOOKUPS=1: all of it; =h: the helpers alone)
            var rf = new ReflectionSource(h, h.TypeSystem, s_engineLookups is not ("1" or "h") ? null : new InstantiationSource(GenericsSource.Bodies(h)) { HelpersOnly = s_engineLookups == "h" });
            src.Facets.Add(rf);
            sources.AddRange(rf.Sources);
        }
        // (the single-threaded build is compiled again as the threaded one once Threads.SpawnCore is reached: the engine stops when
        // it marks it rather than at the solve after it; so for the features, Threads.cs EarlyStop)
        o.OnMarked = EarlyStop();
        // (the batch's imports on several threads, their results applied in node-id order as before: the fixed point and the module do not
        // depend on it; IL2NATIVE_ENGINE_WORKERS=n that many, IL2NATIVE_NO_ENGINE_WORKERS=1: one after the other)
        o.Executor = EngineExecutor();
        var e = new Engine(sources, o);
        e.Root(new RootNode("program"), "roots");
        var r = e.Run();
        bool trace = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE") == "1" || Environment.GetEnvironmentVariable("IL2NATIVE_IL_ROUNDS_TRACE") == "1";
        void Report(string what) => Console.Error.WriteLine($"dataflow: {what}: {CountOf<MethodNode>(r.Nodes)} methods ({CountOf<MethodNode>(r.LiveNodes)} live), {CountOf<ConstructedNode>(r.Nodes)} constructed types, {CountOf<SlotUseNode>(r.Nodes)} slots; {src.Imports} imports, {e.Redone} redone, {e.Batches} batches{(o.Check ? $", {e.ViolationsOf.Count} not monotone" : "")}; at {sw.ElapsedMilliseconds} ms");
        if (trace) Report("fixed point");
        // (lowering's imports go to a cache of their own, which reads the engine's: the engine never takes one of lowering's)
        var lowerCache = x.Facts.Cache is { } engineCache ? new ImportCache(sameCompile: true) { ReadFrom = engineCache, HasPlugins = engineCache.HasPlugins, PluginConfig = engineCache.PluginConfig } : null;
        _earlierPrimaryMisses = 0;
        IlCompiler? earlier = null;
        // (discovery rounds: after a lowering that constructed types the fixed point did not mark, the next lowerings only find what
        // else lowering asks for (a naive plan, and once the plan keys are marked no site tokens, groups or signatures) while they find
        // constructions; then the full one.
        // Their resumes do not count against MaxResumes. Off unless IL2NATIVE_DISCOVERY_ROUNDS=1: a naive plan's lowering asks
        // for some constructions the planned one would not, and the module grows (15 of the suite's 860; f551 +7%))
        bool discoverNext = false, lastDiscovery = false, keysSettled = false;
        int discCount = 0, scanResumes = 0;
        for (int resume = 0; ; resume++)
        {
            if (lastDiscovery) discCount++;
            bool discovery = discoverNext && !s_noDiscoveryRounds;
            lastDiscovery = discovery;
            // (an earlier lowering's primary misses, which the engine resumed from: counted for DataflowRequests)
            if (earlier != null) foreach (var m in earlier.FlowMisses) if (m.Primary) _earlierPrimaryMisses++;
            var c = FreshRound(1 + resume, true);
            earlier = c;
            c.Facts.Cache = lowerCache;
            c._flow = r;
            c.Facts.NoIdioms = x.Facts.NoIdioms;
            // (lowering's own imports and fact reads see the final facts, read-only, Top read as Bottom)
            c.Facts.Previous = new RoundFacts { PreinitValue = c.Facts.PreinitStatic };
            // (the solve covers every live method and constructed type: lowering takes their imports from it)
            c._seedMethods = [];
            c._seedTypes = [];
            foreach (var n in r.LiveNodes)
                if (n is MethodNode mn) c._seedMethods.Add(mn.Method);
                else if (n is ConstructedNode cn) c._seedTypes.Add(cn.Type);
            // (the seeds with a caller the solver's reach doesn't see: a live edge into them that isn't one the reach makes too (a root,
            // lowering's late imports and plan keys, reflection, lowering's needs, a replacement: MethodSource.ReachFinds). They stay
            // external roots of lowering's solve, unknown arguments, even when the reach finds them)
            c._externalSeeds = [];
            foreach (var (_, to, why) in r.LiveEdges)
                if (to is MethodNode tm && !MethodSource.ReachFinds(why)) c._externalSeeds.Add(tm.Method);
            c._resumeLeft = resume - discCount < MaxResumes;
            c.Discovery = discovery;
            // (a discovery round's solve is light (no site tokens, groups, freeze or signatures) once a full solve found every plan key
            // marked: the plan keys' resume stays where the full rounds have it)
            c.LightSolve = discovery && keysSettled;
            var before = RoundFacts.Current;
            RoundFacts.Current = new FinalView(r);
            try
            {
                c.ReachPhase(entry);
                c.SolvePhase();
                // (the helpers the solve's plan picks are roots of the same engine, which resumes; the solve runs again only when
                // the marked set changed, 2.5)
                var keys = new List<DepNode>();
                foreach (var k in c.PlanKeys()) if (!r.IsMarked(k)) keys.Add(k);
                // (the scanner's rules over the solved program's facts (ScanRoots): what lowering's round steps will ask for, roots of the same
                // resume as the plan's keys, before anything is lowered)
                var scanRoots = c.LightSolve || resume - discCount >= MaxResumes ? [] : c.ScanRoots(r);
                // (lowering's own round steps run dry over the solved program: what they ask for, DryScan.cs)
                if (!c.LightSolve && resume - discCount < MaxResumes)
                    foreach (var gn in c.GeneratorScan(r, entry)) if (!r.IsMarked(gn)) scanRoots.Add((gn, "scanner: lowering's round steps"));
                if (!c.LightSolve) keysSettled = keys.Count == 0;
                if (!c.LightSolve && keys.Count + scanRoots.Count > 0 && resume - discCount < MaxResumes)
                {
                    int marked = e.NodeCount;
                    foreach (var k in keys) e.Root(k, "the memory plan");
                    foreach (var (sn, why) in scanRoots) e.Root(sn, why);
                    r = e.Run();
                    if (trace) Report($"resume {resume + 1} (plan: {string.Join(", ", keys)}; scanner: {scanRoots.Count} nodes)");
                    // (the scanner again over the resumed engine's marks, with this round's summaries and solve: what the roots just marked
                    // lead to, found without a whole round of reach and solve for each step. IL2NATIVE_NO_QUICK_RESCAN=1: a round each)
                    for (int q = 0; q < 4 && !s_noQuickRescan && e.NodeCount != marked; q++)
                    {
                        var again = new List<(DepNode, string)>();
                        var seenAgain = new HashSet<DepNode>();
                        foreach (var (sn, why) in c.ScanRoots(r)) if (!r.IsMarked(sn) && seenAgain.Add(sn)) again.Add((sn, why));
                        foreach (var gn in c.GeneratorScan(r, entry)) if (!r.IsMarked(gn) && seenAgain.Add(gn)) again.Add((gn, "scanner: lowering's round steps"));
                        if (again.Count == 0) break;
                        foreach (var (sn, why) in again) e.Root(sn, why);
                        r = e.Run();
                        if (trace) Report($"  rescan {q + 1}: {again.Count} nodes");
                    }
                    // (a resume for the scanner's roots alone lowers nothing: it does not count against MaxResumes, up to three of them)
                    if (e.NodeCount != marked && keys.Count == 0 && scanResumes < MaxScanResumes) { scanResumes++; discCount++; }
                    if (e.NodeCount != marked) continue;
                }
                c._main = c.LowerPhase(entry);
                // (a type the engine took as preinitialized that lowering's checks refused (Lower/Preinit/Emit.cs: a cycle-capable
                // object, a written reference static) keeps its constructor, which writes its statics: the engine resumes from the
                // constructors, so that no fact reads them as unwritten defaults (c205: Array.Empty<Node>() lowered as null).
                // IL2NATIVE_NO_REFUSED_PREINIT_RESUME=1: not)
                // (the refused constructors go into one resume with what the rest of this lowering asks below (its boxes from type
                // ids, its constructions, its helpers, its late imports), rather than a resume of their own and a whole lowering
                // more only to find those again: f110 lowered three times, now twice. IL2NATIVE_NO_MERGED_RESUMES=1: a resume
                // of their own, as before)
                int mergedMarked = e.NodeCount;
                string? mergedWhy = null;
                if (!s_noRefusedResume && resume - discCount < MaxResumes && RefusedCctors(x, r) is { Count: > 0 } refused)
                {
                    int marked = e.NodeCount;
                    foreach (var cc in refused) e.Root(new MethodNode(cc), "lowering: preinit refused");
                    if (s_noMergedResumes)
                    {
                        r = e.Run();
                        if (trace) Report($"resume {resume + 1} (preinit refused: {refused.Count} types)");
                        if (e.NodeCount != marked) continue;
                    }
                    else mergedWhy = $"preinit refused: {refused.Count} types";
                }
                // (the box-from-id round step, as Reach runs it after LowerPhase: the boxable types of lowering's reflectable closure that
                // nothing constructed are constructed, and are roots below)
                c.BoxFromIdRound();
                c._solver!.Report();
                // (the types lowering constructed for boxes from type ids are roots the engine resumes from, so
                // that the next lowering reaches, solves and dispatches them as constructed; Solver.RequestRound asked for it)
                // (the old compiler's RequestRound is satisfied by this resume: the next lowering is a fresh compiler)
                // (a type lowering constructed that the fixed point did not mark is a root of the same resume, so that the engine
                // and the solve see its objects: a universal template (UniversalLowering.cs NoteUniversalTemplate, c660), the arrays
                // reflection makes (Assemblies.cs RequestArrayTypes: Array.CreateInstance(typeof(IPlugin), n), f174), the other
                // Request* rounds' types. IL2NATIVE_NO_LOWERED_CONSTRUCTED=1: universal templates only)
                var univMade = new List<TypeDesc>();
                var univSeen = new HashSet<TypeDesc>();
                foreach (var (mn0, _, _, _) in c.FlowMisses)
                    if (mn0 is ConstructedNode { Type: var ut } && (!s_noLoweredConstructed || Il2Native.IL.Types.IlContext.IsUniversalTemplate(ut)) && univSeen.Add(ut)) univMade.Add(ut);
                if (trace) foreach (var (mn0, by, what, _) in c.FlowMisses) Report($"  lowering miss: {mn0} <- {by} {what}");
                univMade.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                // (IL2NATIVE_DATAFLOW_MISSES=file: each lowered construction with the request that made it, for the scanner work)
                if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_MISSES") is { Length: > 0 } missFile)
                    System.IO.File.AppendAllLines(missFile, c.FlowMisses.Select(x => $"{Program(entry)}\t{resume}\t{x.Node.GetType().Name}\t{x.Primary}\t{x.What}\t{x.By}\t{x.Node}".Replace('\n', ' ')));
                // (a core method the generated code calls with arguments no seen call gives (IlCompiler.CoreCalled: a dynamic argument
                // thunk's typeCode into Delegate.DynamicValueArgument) is a root of the same resume, so that the engine takes its
                // arguments for any (f138: WidenedPrimitive's return folded to null from the seen calls' arguments, and the
                // ArgumentException after it lowered as unreachable). IL2NATIVE_NO_HELPER_MISS_RESUME=1: not)
                var helpers = new List<MethodDesc>();
                if (!s_noHelperMissResume)
                {
                    var helperSeen = new HashSet<MethodDesc>();
                    foreach (var (mn0, _, _, _) in c.FlowMisses)
                        if (mn0 is RuntimeHelperNode { Helper: var hm } && helperSeen.Add(hm)) helpers.Add(hm);
                    helpers.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                }
                if ((c.BoxFromIdSeeds != null || univMade.Count > 0 || helpers.Count > 0) && resume - discCount < MaxResumes)
                {
                    var boxSeeds = c.BoxFromIdSeeds ?? [];
                    int marked = e.NodeCount;
                    bool newLive = false;
                    foreach (var ut in univMade) { var un = new ConstructedNode(ut); if (!r.IsLive(un)) newLive = true; e.Root(un, "lowering: constructed"); }
                    foreach (var hm in helpers) { var hn = new RuntimeHelperNode(hm); if (!r.IsMarked(hn)) newLive = true; e.Root(hn, "lowering: core method of generated code"); }
                    foreach (var t in boxSeeds)
                    {
                        var cn = new ConstructedNode(t);
                        if (!r.IsLive(cn)) newLive = true;
                        e.Root(cn, "lowering: box from id");
                    }
                    // (this lowering's late imports are roots of the same resume: the next lowering is a fresh compiler, which would
                    // import them late again, one resume each (f125: three box resumes, each dropping ~3,200 late methods, left none
                    // for the late step). IL2NATIVE_NO_LATE_WITH_BOXES=1: not)
                    if (!s_noLateWithBoxes && c._solver?.NeedsAnotherRound == true)
                        foreach (var m in c._solver.LateMethods) { var mn = new MethodNode(m); if (!r.IsMarked(mn)) newLive = true; e.Root(mn, "lowering: late import"); }
                    if (mergedWhy != null)
                    {
                        // (with the refused constructors rooted above: one resume for both)
                        r = e.Run();
                        if (trace) Report($"resume {resume + 1} ({mergedWhy}; boxes from type ids: {boxSeeds.Count} types, lowered constructions: {univMade.Count})");
                        if (newLive || e.NodeCount != mergedMarked) { discoverNext = DiscoverAfter(discovery, univMade.Count + boxSeeds.Count); continue; }
                        mergedWhy = null;
                    }
                    else
                    {
                        r = e.Run();
                        if (trace) Report($"resume {resume + 1} (boxes from type ids: {boxSeeds.Count} types, lowered constructions: {univMade.Count}){(discovery ? " [discovery]" : "")}");
                        if (newLive || e.NodeCount != marked) { discoverNext = DiscoverAfter(discovery, univMade.Count + boxSeeds.Count); continue; }
                    }
                }
                if (mergedWhy != null)
                {
                    // (the refused constructors alone, or with this lowering's late imports)
                    if (c._solver?.NeedsAnotherRound == true) foreach (var m in c._solver.LateMethods) e.Root(new MethodNode(m), "lowering: late import");
                    r = e.Run();
                    if (trace) Report($"resume {resume + 1} ({mergedWhy})");
                    if (e.NodeCount != mergedMarked) { discoverNext = false; continue; }
                }
                // (lowering imported late what no node declared (a miss, which the check reports): the engine resumes from it, so
                // that its solve covers it, unless no more resumes are left)
                if (c._solver?.NeedsAnotherRound == true && resume - discCount < MaxResumes)
                {
                    int marked = e.NodeCount;
                    foreach (var m in c._solver.LateMethods) e.Root(new MethodNode(m), "lowering: late import");
                    r = e.Run();
                    if (trace) Report($"resume {resume + 1} (late imports){(discovery ? " [discovery]" : "")}");
                    if (e.NodeCount != marked) { discoverNext = false; continue; }
                }
                // (a discovery round that asked for nothing more: the full lowering next)
                if (discovery) { discoverNext = false; if (trace) Report($"discovery round {resume + 1} found nothing more"); continue; }
                c.WriteLinkSites();
                c._solver?.CheckEncodable();
                var bytes = c.Emit(c._main);
                DataflowResumes = resume - discCount;
                ReportMisses(c, entry);
                c.ReportRequiresWarnings(r);
                Diagnostics.AddRange(c.Diagnostics);
                FinalTypes = c.FinalTypeMap(); FinalEscape = c._escape; SourceMap = c.SourceMap;
                if (KeepLowerer) Lowerer = c;
                if (trace) Report($"lowered after {resume} resumes, {c._functions.Count} functions");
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
            finally { RoundFacts.Current = before; }
        }
    }

    /// <summary>The engine's resumes after the memory solve.</summary>
    /// (5: with the console text rule, object[] is cycle-capable in reflection-heavy programs, and their preinit refusals come in waves:
    /// f503 took plan, refused+boxes, boxes, refused again (63 types), then needed a last one for its late imports)
    const int MaxResumes = 5;
    /// <summary>The scanner's resumes that lower nothing, which do not count against MaxResumes.</summary>
    const int MaxScanResumes = 8;
    static readonly string? s_engineLookups = Environment.GetEnvironmentVariable("IL2NATIVE_ENGINE_LOOKUPS");
    static readonly bool s_noDiscoveryRounds = Environment.GetEnvironmentVariable("IL2NATIVE_DISCOVERY_ROUNDS") != "1";
    /// <summary>Whether the lowering after one that constructed <paramref name="made"/> types outside the fixed point is a discovery
    /// round: after a discovery round, while it still finds any; after a full one, when it found many (a program that reflection
    /// makes types for: f449 857); a few (f110's 6) the next full lowering seldom adds to.
    /// IL2NATIVE_DISCOVERY_AFTER=n: after a full one that found n or more (default 50; the tests' 1).</summary>
    /// <summary>The scanner's rules over whole-program facts (2.4, lowering once): the nodes lowering's round steps will ask for that the fixed
    /// point has not marked, from the facts ReachPhase made of it. The made-types runtime: once shared code can serve instances made at run
    /// time (CanonActive), RequestDynTypes and UnivArrayConstructed's DynTypes entry points and template arrays (37 of 102 programs in f1 asked
    /// for them after the reach). IL2NATIVE_NO_SCAN_DYNTYPES=1: not.</summary>
    static bool AnyMarked(MetadataType t, string name, Result r)
    {
        foreach (var x in t.GetMethods()) if (x.GetName() == name && r.IsMarked(new MethodNode(x))) return true;
        return false;
    }

    internal List<(DepNode, string)> ScanRoots(Result r)
    {
        var roots = new List<(DepNode, string)>();
        void Add(DepNode n, string why) { if (!r.IsMarked(n)) roots.Add((n, why)); }
        // (the reflection facts as lowering's request loop reads them, from the solved type sets: MakeGenericType's definitions)
        List<MemberQuery>? queries = null;
        if (!s_noScanDynTypes && Solution != null) { if (!s_noPremerge) PremergeFlags(); queries = ResolveMemberQueries(); }
        // (the members a library that needs unreferenced code finds by a name it or the program holds as a string literal, on the framework
        // types the program constructs or names (MemberRecords.LiteralNames, the record's rule): reflected by name, so the engine marks their
        // bodies and thunks as it does any named query's. IL2NATIVE_NO_SCAN_LITERALS=1: lowering's records ask for them)
        // (lowering's own flow facts grow as it merges the methods it lowers: the scan resolves the flows of every method the reach imported)
        FlowSolver? scanFlow = null;
        List<MemberQuery>? scanQueries = null;
        if (!s_noScanLiterals && queries != null && _solver != null)
        {
            scanFlow = new FlowSolver();
            var indirect = new HashSet<MethodDesc>();
            foreach (var s in _solver.ReachedSummaries()) { if (s.Flow != null) scanFlow.Add(s.Flow); foreach (var fm in s.FunctionPointers) indirect.Add(fm); }
            scanFlow.MakeType = Facts.Flow.MakeType; scanFlow.MakeMethod = Facts.Flow.MakeMethod; scanFlow.GenericMethods = Facts.Flow.GenericMethods;
            scanFlow.ExactTypes = Facts.Flow.ExactTypes; scanFlow.TypeSetsReady = Facts.Flow.TypeSetsReady;
            var constructed = new List<TypeDesc>();
            foreach (var n in r.LiveNodes) if (n is ConstructedNode cn) constructed.Add(cn.Type);
            IEnumerable<TypeDesc> derived(TypeDesc st)
            {
                foreach (var t in constructed)
                    if (t == st || t is not ParameterizedType && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any) && st is not ParameterizedType && t.CanCastTo(st)) yield return t;
            }
            scanQueries = scanFlow.Resolve(m => indirect.Contains(m) || Facts.IsIndirect(m), FlowSolver.Annotation, derived, _ => { });
            // (the methods MakeGenericMethod makes over the solved type sets, which the records list with their invoke thunks
            // (MemberRecords AddExtra): the thunk once RuntimeMethodInfo.InternalInvoke is marked, which calls the method with Invoke's arguments)
            if (Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1") Console.Error.WriteLine($"scan: made methods {scanFlow.MadeMethods.Count}: {scanFlow.MadeMethods.Count}; lowering's {Facts.Flow.MadeMethods.Count}");
            if (!s_noScanQueries && _ctx.SystemModule.GetType("System.Reflection"u8, "RuntimeMethodInfo"u8, throwIfNotFound: false) is MetadataType rmi
                && AnyMarked(rmi, "InternalInvoke", r))
                foreach (var mm in new HashSet<MethodDesc>(scanFlow.MadeMethods))
                    if (!mm.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && ((Il2Native.IL.Memory.IReachHost)this).ReflectionThunkOf(mm) is { } mt)
                        Add(new MethodNode(mt), "scanner: a made method's invoke thunk");
            // (Delegate.Method (Delegate.GetMethodImpl's Rt.DelegateMethodEntry) lists the methods the program's delegates are over, by name, and
            // a generic one's instance itself (DelegateMethods.cs DelegateMethodQueries): the reach's ldftn targets stand for them)
            if (!s_noScanQueries && _ctx.SystemModule.GetType("System"u8, "Delegate"u8, throwIfNotFound: false) is MetadataType dlg
                && AnyMarked(dlg, "GetMethodImpl", r))
            {
                bool invoker = _ctx.SystemModule.GetType("System.Reflection"u8, "RuntimeMethodInfo"u8, throwIfNotFound: false) is MetadataType rmi2
                    && AnyMarked(rmi2, "InternalInvoke", r);
                var fps = new HashSet<MethodDesc>();
                foreach (var sm in _solver.ReachedSummaries()) foreach (var fm in sm.FunctionPointers) fps.Add(fm);
                var fpList = new List<MethodDesc>(fps);
                fpList.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                foreach (var fm in fpList)
                {
                    if (fm.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || fm.OwningType.IsCanonicalSubtype(CanonicalFormKind.Any)) continue;
                    int scope = (fm.Signature.IsStatic ? 8 : 4) | (fm.GetTypicalMethodDefinition() is EcmaMethod fem && (fem.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Public ? 16 : 32);
                    Add(new ReflectedNode(fm.OwningType, ReflectionSource.Members(QKind.Method, scope), fm.GetName()), "scanner: a delegate's method");
                    if (invoker && fm.HasInstantiation && !fm.IsGenericMethodDefinition && !fm.IsCanonicalMethod(CanonicalFormKind.Any) && ((Il2Native.IL.Memory.IReachHost)this).ReflectionThunkOf(fm) is { } ft)
                        Add(new MethodNode(ft), "scanner: a delegate's generic method's invoke thunk");
                }
            }
            // (every query the records will answer, reflected by the engine as its own flow's are: the bodies, thunks and records it needs)
            if (!s_noScanQueries)
                foreach (var q in scanQueries.Distinct())
                {
                    if (q.Target is { } qt && (qt.IsGenericDefinition || qt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))) continue;
                    int members = ReflectionSource.Members(q.Kind, q.Scope, q.Arity);
                    Add(q.Target == null ? new ReflectedNode(_ctx.GetWellKnownType(WellKnownType.Object), members | ReflectionSource.AnyType, q.Name) : new ReflectedNode(q.Target, members, q.Name), "scanner: a query the records answer");
                }
        }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1") Console.Error.WriteLine($"scan: queries {scanQueries?.Count} sinks {scanFlow?.UnknownUnnamedSinks.Count}");
        if (scanFlow != null && scanQueries != null && LiteralNames(scanFlow.UnknownUnnamedSinks) is { } lit)
        {
            var unnamed = scanQueries.Where(q => q.Target == null && q.Name == null && q.Kind is not (QKind.Ctor or QKind.Array)).Distinct().ToList();
            if (unnamed.Count > 0)
            {
                var targets = new HashSet<TypeDesc>();
                foreach (var n in r.LiveNodes) if (n is ConstructedNode cn) targets.Add(cn.Type);
                // (the Type objects the engine's imports name: lowering's own Facts.TypeObjects fill only as it merges what it lowers)
                foreach (var o in r.Set(ReflectionSource.TypeObjects)) if (o is TypeDesc tt) targets.Add(tt);
                targets.UnionWith(Facts.TypeObjects);
                foreach (var t in targets.OrderBy(t => t.ToString(), StringComparer.Ordinal))
                {
                    if (t is not MetadataType mt || mt.IsGenericDefinition || mt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || !NotCanon(mt) || !IsFrameworkModule(mt)) continue;
                    var indexer = DefaultMemberName(mt);
                    foreach (var nm in MemberNamesOf(mt))
                        if (lit.Has(mt, nm) || nm == indexer)
                            foreach (var q in unnamed) Add(new ReflectedNode(mt, ReflectionSource.Members(q.Kind, q.Scope, q.Arity) | ReflectionSource.FromAny, nm), "scanner: a member a literal names");
                }
            }
        }
        if (Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1") Console.Error.WriteLine($"scan: canon {CanonActive} enabled {Il2Native.IL.Types.IlContext.CanonEnabled} opendefs {Facts.Flow.OpenDefs.Count} unknown {Facts.Flow.OpenUnknownDef} methods {Facts.Flow.OpenMethodDefs.Count} made arrays {MadeArraysWanted()} makes solution {Solution != null}");
        // (shared code's lookups (InstantiationSource's helpers, HelpersOnly): over the solve's reach, which is lowering's, rather than every
        // shared method the engine imports (opt-in there: f210 +41 KB). IL2NATIVE_NO_SCAN_LOOKUPS=1: lowering asks for them)
        if (!s_noScanLookups && Solution is { } lsol && _solver != null && Il2Native.IL.Types.IlContext.CanonEnabled)
        {
            var collected = new List<DepNode>();
            var src = new InstantiationSource(lsol.BodyOf) { HelpersOnly = true, WithTemplates = true };
            var sink = new CollectSink(collected);
            foreach (var sm in _solver.ReachedSummaries())
                if (InstantiationSource.IsShared(sm.Method) && !NeverMade(sm.Method)) src.Dependencies(sm.Method, null!, sink);
            foreach (var n in collected) Add(n, "scanner: shared code's lookups");
        }
        if (!s_noScanDynTypes && CanonActive)
        {
            foreach (var name in s_dynTypesHelpers) if (HelperMethod("Il2Native.Runtime", "DynTypes", name) is { } hm) Add(new RuntimeHelperNode(hm), "scanner: made types' runtime");
            Add(new ConstructedNode(_ctx.CanonType.MakeArrayType()), "scanner: made arrays' template");
            Add(new ConstructedNode(_ctx.CanonType.MakePointerType().MakeArrayType()), "scanner: made pointer vectors' template");
        }
        // (Assemblies.cs RequestArrayTypes over the reach's facts: once TypeInfo.ArrayOf is called, the arrays reflection can make (of the element
        // types the code makes arrays of, Reflection.Emit's, the attribute types queries ask for) and each constructed delegate type's invocation-list
        // array. IL2NATIVE_NO_SCAN_ARRAYS=1: lowering's constructions)
        if (!s_noScanArrays && _solver != null)
        {
            var sums = new List<Il2Native.IL.Memory.MethodSummary>(_solver.ReachedSummaries());
            bool arrayOf = false;
            foreach (var sm in sums) foreach (var im in sm.Intrinsics) if (im.GetName() == "ArrayOf" && im.OwningType is MetadataType tim && tim.GetName() == "TypeInfo") arrayOf = true;
            if (arrayOf)
            {
                var attributeType = _ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false);
                var elements = new List<TypeDesc>();
                bool unknownAttr = false;
                foreach (var sm in sums)
                {
                    elements.AddRange(sm.ArrayElementTypes); elements.AddRange(sm.EmitTypes);
                    if (attributeType != null) foreach (var x in sm.AttributeQueryTypes) if (IsSubclassOf(x, attributeType)) elements.Add(x);
                    unknownAttr |= sm.AttributeQueryUnknownType;
                }
                if (unknownAttr && attributeType != null)
                    foreach (var o in r.Set(ReflectionSource.TypeObjects)) if (o is TypeDesc ot && IsSubclassOf(ot, attributeType)) elements.Add(ot);
                var built = new HashSet<TypeDesc>();
                foreach (var t in elements)
                {
                    if (t.IsByRef || t.IsFunctionPointer || t.IsVoid || t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
                        || t is MetadataType { IsByRefLike: true } || t.IsCanonicalSubtype(CanonicalFormKind.Any) || !built.Add(t)) continue;
                    Add(new ConstructedNode(t.MakeArrayType()), "scanner: an array reflection can make");
                }
                if (!s_noDelegateLists && TryCoreMethod("System", "Delegate", "NewList") is not null)
                    foreach (var n in r.LiveNodes)
                        if (n is ConstructedNode { Type: var dt } && dt is not ArrayType && dt.IsDelegate && !dt.IsGenericDefinition && !dt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !dt.IsCanonicalSubtype(CanonicalFormKind.Any))
                            Add(new ConstructedNode(dt.MakeArrayType()), "scanner: a delegate type's invocation list");
            }
        }
        // (the marked instance methods no receiver reached, which the engine did not import but lowering lowers (their facts' Top read as
        // Bottom): their receiver unknown, so the engine reaches what their bodies call. IL2NATIVE_NO_SCAN_RECEIVERS=1: lowering asks for it)
        if (!s_noScanReceivers)
            foreach (var n in r.LiveNodes)
                if (n is MethodNode { Method: var rm } && !rm.Signature.IsStatic && !rm.IsAbstract && !LoweredInline(rm) && r.Value(new Cell('a', rm, 0)).State == Val.S.Top && !NeverMade(rm))
                    roots.Add((new ReceiverUnknownNode(rm), "scanner: lowered with no receiver"));
        // (CanonicalSpecs.cs RequestDynTypes: the static constructors the made types' generated parts run, each constructed template's and those
        // of the program's instances of a template's definition)
        if (!s_noScanDynTypes && CanonActive)
        {
            var constructed = new List<TypeDesc>();
            foreach (var n in r.LiveNodes) if (n is ConstructedNode cn) constructed.Add(cn.Type);
            var templates = new List<TypeDesc>();
            var defs = new HashSet<TypeDesc>();
            foreach (var t in constructed) if (Il2Native.IL.Types.IlContext.IsCanonTemplate(t) || Il2Native.IL.Types.IlContext.IsUniversalTemplate(t)) { templates.Add(t); defs.Add(t.GetTypeDefinition()); }
            foreach (var t in templates) if (t.GetStaticConstructor() is { } cc) Add(new RuntimeHelperNode(cc), "scanner: a template's static constructor");
            foreach (var t in constructed)
                if (t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } && !Il2Native.IL.Types.IlContext.IsCanonTemplate(t) && !t.IsCanonicalSubtype(CanonicalFormKind.Any)
                    && defs.Contains(t.GetTypeDefinition()) && t.GetStaticConstructor() is { } sc)
                    Add(new RuntimeHelperNode(sc), "scanner: a made type's instance's static constructor");
        }
        // (an array creator over an element the flow does not follow, with universal code: the universal array, UniversalArrays.cs UnivArraysForCreators)
        if (!s_noScanDynTypes && Facts.ArrayElementUnknown && !s_noUnivArrays && Il2Native.IL.Types.IlContext.UniversalActive)
            Add(new ConstructedNode(_ctx.UniversalCanonType.MakeArrayType()), "scanner: the universal array");
        return roots;
    }

    static bool DiscoverAfter(bool discovery, int made) => discovery ? made > 0 : made >= s_discoverAfter;
    static readonly int s_discoverAfter = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_DISCOVERY_AFTER"), out int da) && da > 0 ? da : 50;
    static readonly bool s_noMergedResumes = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MERGED_RESUMES") == "1";
    static readonly bool s_noScanArrays = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_ARRAYS") == "1";
    static readonly bool s_noScanReceivers = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_RECEIVERS") == "1";
    static readonly bool s_noScanQueries = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_QUERIES") == "1";
    static readonly bool s_noScanLiterals = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_LITERALS") == "1";
    static readonly bool s_noScanDynTypes = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_DYNTYPES") == "1";
    static readonly string[] s_dynTypesHelpers = ["Entry", "Forward", "IsInstance", "Unsupported", "StaticBase", "EnsureStatics", "LookupOn", "ArrayStore", "NewDynArray", "CloneArray", "ArrayFor"];
    static readonly string[] s_univArrayHelpers = ["UnivTypeElemSizeImpl", "UnivRetainContents", "UnivRankCode", "UnivNoteImpl", "UnivExactId", "UnivElemSize", "UnivDestroy", "UnivCounted", "UnivCopy", "UnivClear", "UnivAssign", "UnivArenaVisit", "UnivArenaIsSlot", "UnivArenaClear"];
    static readonly bool s_noHelperMissResume = Environment.GetEnvironmentVariable("IL2NATIVE_NO_HELPER_MISS_RESUME") == "1";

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
        DataflowMisses = all.Count; DataflowPrimaryMisses = misses.Count; DataflowRequests = _earlierPrimaryMisses + misses.Count; DataflowTraps = c.DataflowTraps;
        if (s_requireLog != null)
            lock (s_requireLogLock)
                System.IO.File.AppendAllLines(s_requireLog, [$"{Program(entry)}\t{misses.Count}\t{all.Count}\t" +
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
        if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_ENGINE_WORKERS") == "1") return null;
        int n = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_ENGINE_WORKERS"), out int w) && w > 0 ? w : 0;
        if (n < 2) return null;
        lock (s_requireLogLock)
        {
            if (s_engineExec == null || s_engineExec.Workers != n) s_engineExec = new EngineImports(new Il2Native.IL.Cache.ParallelImportExecutor(n), n);
            return s_engineExec;
        }
    }
    static EngineImports? s_engineExec;

    /// <summary>Lowering's reach (Solver.Reach): a queue's imports on the engine's threads, IL2NATIVE_NO_REACH_WORKERS=1: one after the other.</summary>
    Action<IReadOnlyList<int>, Action<int>>? ReachImports()
    {
        if (Environment.GetEnvironmentVariable("IL2NATIVE_NO_REACH_WORKERS") == "1" || EngineExecutor() is not EngineImports ex) return null;
        return (items, one) => ex.RunAny(items, one);
    }

    sealed class EngineImports(Il2Native.IL.Cache.ParallelImportExecutor p, int workers) : Il2Native.IL.Reach.Dataflow.IImportExecutor
    {
        public readonly int Workers = workers;
        int _busy;
        // (a second compile of the process while one runs its batch: its batch one after the other)
        public void Run(IReadOnlyList<Il2Native.IL.Reach.Dataflow.MethodNode> batch, Action<Il2Native.IL.Reach.Dataflow.MethodNode> importOne) => RunAny(batch, importOne);
        public void RunAny<T>(IReadOnlyList<T> batch, Action<T> one)
        {
            if (System.Threading.Interlocked.Exchange(ref _busy, 1) == 1) { foreach (var n in batch) one(n); return; }
            try { p.Run(batch, one); }
            finally { System.Threading.Volatile.Write(ref _busy, 0); }
        }
    }
    static string Program(MethodDesc? entry) => entry?.OwningType.GetTypeDefinition() is MetadataType t ? t.Module.ToString() ?? "-" : "-";
}

