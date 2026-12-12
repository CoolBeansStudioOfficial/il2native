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
    /// (IlCompiler.ScanRoots, ArgumentUnknownNode) call.</summary>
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
/// <summary>A marked instance method's receiver is unknown (ScanRoots): no way in passed one, yet lowering lowers its body.</summary>
public sealed record ReceiverUnknownNode(MethodDesc Method) : DepNode { public override string ToString() => "receiver unknown " + Method; }
/// <summary>A marked method's argument (not `this`) is Top at the fixed point: no seen call passed a value for it, yet lowering lowers
/// its body reading that argument as Bottom (FinalView.ReadsAsBottom); ScanRoots, the closed path.</summary>
public sealed record ArgumentUnknownNode(MethodDesc Method, int Index) : DepNode { public override string ToString() => $"argument {Index} unknown " + Method; }

sealed class ShapeFacet(IlCompiler c) : IImportFacet
{
    readonly System.Collections.Concurrent.ConcurrentDictionary<MethodDesc, List<(DepNode Node, string Why)>> _seen = new();
    public void Imported(MethodDesc m, Il2Native.IL.Memory.ImportedMethod u, Il2Native.IL.Memory.MethodSummary s, IFactView facts, IDepSink sink)
    {
        if (c.DataflowNoNeeds || u.Body == null) return;
        var add = c.ShapeNeeds(u.Body);
        var all = _seen.AddOrUpdate(m, add, (_, old) => { var r = new List<(DepNode, string)>(old); foreach (var a in add) if (!r.Exists(o => o.Item1.Equals(a.Item1))) r.Add(a); return r; });
        foreach (var (node, why) in all) sink.Static(node, why);
        // (the assembly records: an import that reads them makes the kept attributes' factories, Assemblies.cs AssemblyRecordTypes)
        if (IlCompiler.ClosedPath && c.ReadsAssemblyRecords(u.Body)) c.AssemblyRecordTypes(facts, sink);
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
        // (the assembly records: lowering makes the factories of the kept assembly attributes, and their types, once the program reads the
        // records, by the intrinsics of TypeInfo.AssemblyNames and ManifestResources or Assembly.GetExecutingAssembly: Assemblies.cs AssemblyRecordTypes)
        switch (n)
        {
            case RootNode:
                // (the type records' attribute factories: each kept attribute's constructor, the ones RequestTypeAttributes asks for
                // (Assemblies.cs TypeAttributeCtors, the rule it shares with the lowering loop); the query facts are the engine's cells)
                if (ClosedPath) TypeAttributeCtors(facts, sink);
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
            case ArgumentUnknownNode { Method: var um, Index: var ui }:
                // (an argument lowering reads as Bottom, so the engine imports the body as lowering lowers it, ScanRoots)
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
                break;
            case KeyNode { Key: PlanParts }:
                foreach (var name in new[] { "PartRetainSlow", "PartReleaseSlow", "PartAttach", "PartDetach", "UpStore" }) Helper(sink, "Il2Native.Runtime", "Rt", name, "the plan's parts");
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

    /// <summary>The plan's helper families the solve picked: roots of the engine after the solve.</summary>
    IEnumerable<DepNode> PlanKeys()
    {
        if (Groups.Any) yield return new KeyNode(PlanGroups);
        if (Il2Native.IL.Memory.Pipeline.Planned) yield return new KeyNode(PlanKeepers);
        // (the plan has part pairs: Parts.cs's runtime)
        if (Groups.AnyParts) yield return new KeyNode(PlanParts);
    }
    internal const string PlanParts = "plan: parts";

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
                    // (a floating remainder is C#'s fmod: FunctionLowering.Binary calls Rt.FMod for IsFloatRem nodes; closed path only)
                    case Il2Native.IL.Ir.Opc.Bin when ClosedPath && IsFloatRem(n):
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
                        if (ClosedPath && IsMdArrayCtor(n)) H("Il2Native.Runtime", "Rt", "AllocArrayWithHeader", "a multi-dimensional array");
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
        if (x.Facts.Cache == null) { x.Facts.Cache = Facts.Cache ?? new ImportCache(); if (Facts.Cache == null) x.ConfigureImportCache(x.Facts.Cache); }
        var src = new MethodSource(h, roots);
        var o = new EngineOptions { ImportConfig = x.DataflowImportConfig(), Check = DataflowCheck is "1" or "log" or "trap" };
        // (a source that is not monotone is counted and named: the sources the other pieces own are not all yet)
        if (o.Check) { o.CheckLog = true; o.CheckPrint = DataflowCheck == "log"; }
        src.Facets.Add(new ShapeFacet(x));
        var sources = new List<IDependencySource> { src, new LoweringNeedsSource(x) };
        // (reflection's sources and facet: what reflection asks of a type is part of the fixed point lowering reads)
        // (closed path: the dependencies of shared generic code, InstantiationSource (Reach/Dataflow/Instantiation.cs), the source lowering's
        // own check holds its lowered bodies to (CanonicalSpecs.cs NoteInstDeclared, CheckInstDeclared): what a lookup node of a marked shared
        // body calls and makes (a static of a template its owner constructed, TryRdStaticAddr), and the specs and records it names)
        var inst = s_closed ? new InstantiationSource(GenericsSource.Bodies(h)) : null;
        var rf = new ReflectionSource(h, h.TypeSystem, inst);
        src.Facets.Add(rf);
        sources.AddRange(rf.Sources);
        if (inst != null) sources.Add(inst);
        // (the single-threaded build is compiled again as the threaded one once Threads.SpawnCore is reached: the engine stops when
        // it marks it rather than at the solve after it; so for the features, Threads.cs EarlyStop)
        o.OnMarked = EarlyStop();
        // (the batch's imports on several threads, their results applied in node-id order as before: the fixed point and the module do not
        // depend on it; IL2NATIVE_ENGINE_WORKERS=n that many)
        o.Executor = EngineExecutor();
        var e = new Engine(sources, o);
        e.Root(new RootNode("program"), "roots");
        // (closed path: the keepers' helpers are the plan's own, known before the solve. The solve's picks (groups, parts) and the scanner's roots still resume the engine before lowering: lowering runs once)
        if (s_closed && Il2Native.IL.Memory.Pipeline.Planned) e.Root(new KeyNode(PlanKeepers), "the memory plan");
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
        int discCount = 0, scanResumes = 0, lowerings = 0;
        // (closed path: the scan's own resumes are not lowerings; the limit is on the lowerings a compile repeats)
        bool ResumeLeft(int resume) => s_closed ? lowerings <= MaxResumes : resume - discCount < MaxResumes;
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
            c._resumeLeft = ResumeLeft(resume);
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
                // (closed path: the scan runs to its fixed point, bounded only against a rule that never settles)
                bool scanLeft = s_closed ? resume < 24 : resume - discCount < MaxResumes;
                var scanRoots = c.LightSolve || !scanLeft ? [] : c.ScanRoots(r);
                if (!c.LightSolve) keysSettled = keys.Count == 0;
                if (!c.LightSolve && keys.Count + scanRoots.Count > 0 && scanLeft)
                {
                    int marked = e.NodeCount;
                    foreach (var k in keys) e.Root(k, "the memory plan");
                    foreach (var (sn, why) in scanRoots) e.Root(sn, why);
                    r = e.Run();
                    if (trace) Report($"resume {resume + 1} (plan: {string.Join(", ", keys)}; scanner: {scanRoots.Count} nodes)");
                    // (a resume for the scanner's roots alone lowers nothing: it does not count against MaxResumes, up to three of them)
                    if (e.NodeCount != marked && keys.Count == 0 && scanResumes < 3) { scanResumes++; discCount++; }
                    if (e.NodeCount != marked) continue;
                }
                c._main = c.LowerPhase(entry);
                lowerings++;
                // (a type the engine took as preinitialized that lowering's checks refused (Lower/Preinit/Emit.cs: a cycle-capable
                // object, a written reference static) keeps its constructor, which writes its statics: the engine resumes from the
                // constructors, so that no fact reads them as unwritten defaults (c205: Array.Empty<Node>() lowered as null).
                // (the refused constructors go into one resume with what the rest of this lowering asks below (its boxes from type
                // ids, its constructions, its helpers, its late imports), rather than a resume of their own and a whole lowering
                // more only to find those again: f110 lowered three times, now twice.)
                int mergedMarked = e.NodeCount;
                string? mergedWhy = null;
                if (ResumeLeft(resume) && RefusedCctors(x, r) is { Count: > 0 } refused)
                {
                    foreach (var cc in refused) e.Root(new MethodNode(cc), "lowering: preinit refused");
                    mergedWhy = $"preinit refused: {refused.Count} types";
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
                // Request* rounds' types)
                var univMade = new List<TypeDesc>();
                var univSeen = new HashSet<TypeDesc>();
                foreach (var (mn0, _, _, _) in c.FlowMisses)
                    if (mn0 is ConstructedNode { Type: var ut } && univSeen.Add(ut)) univMade.Add(ut);
                if (trace) foreach (var (mn0, by, what, _) in c.FlowMisses) Report($"  lowering miss: {mn0} <- {by} {what}");
                univMade.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                // (IL2NATIVE_DATAFLOW_MISSES=file: each lowered construction with the request that made it, for the scanner work)
                if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_MISSES") is { Length: > 0 } missFile)
                    AppendShared(missFile, c.FlowMisses.Select(x => $"{Program(entry)}\t{resume}\t{x.Node.GetType().Name}\t{x.Primary}\t{x.What}\t{x.By}\t{x.Node}".Replace('\n', ' ')));
                // (a core method the generated code calls with arguments no seen call gives (IlCompiler.CoreCalled: a dynamic argument
                // thunk's typeCode into Delegate.DynamicValueArgument) is a root of the same resume, so that the engine takes its
                // arguments for any (f138: WidenedPrimitive's return folded to null from the seen calls' arguments, and the
                // ArgumentException after it lowered as unreachable))
                // (the closed path, SPEC 2.1 and docs/MIDDLE-END-PLAN.md ME-1.1: one engine run, one solve, one lowering. What the old path
                // would have resumed for is listed (IL2NATIVE_DATAFLOW_MISSES) and fails the compile: nothing is resumed)
                if (s_closed)
                {
                    var asks = new List<string>();
                    foreach (var k in keys) asks.Add($"PlanKey	True	plan key		{k}");
                    foreach (var cc in RefusedCctors(x, r) ?? []) asks.Add($"Refused	True	preinit refused		{cc}");
                    if (c.BoxFromIdSeeds != null) foreach (var t in c.BoxFromIdSeeds) if (!r.IsLive(new ConstructedNode(t))) asks.Add($"BoxFromId	True	box from id		{t}");
                    if (c._solver?.NeedsAnotherRound == true) foreach (var m in c._solver.LateMethods) if (!r.IsMarked(new MethodNode(m))) asks.Add($"Late	True	late import		{m}");
                    if (Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_MISSES") is { Length: > 0 } closedFile)
                        AppendShared(closedFile, asks.Select(a => $"{Program(entry)}\t0\t{a}".Replace('\n', ' ')));
                    int closedCount = asks.Count + c.FlowMisses.Count;
                    foreach (var (n0, by, what, primary) in c.FlowMisses) if (primary && asks.Count < 20) asks.Add($"{n0.GetType().Name}	{what}	{by}	{n0}");
                    // (IL2NATIVE_CLOSED=strict: an ask is the compile's error. Otherwise the engine resumes from the asks below, as the old
                    // path does, and the program is lowered again: each ask left is a lowering to remove, not a program that fails)
                    if (closedCount == 0) goto closedEmit;
                    if (s_closedStrict) throw new InvalidOperationException($"closed world: lowering asked for {closedCount} things the scan did not mark:\n" + string.Join("\n", asks.Take(20)));
                    if (trace) Report($"lowering {lowerings} asked for {closedCount} things the scan did not mark");
                }
                var helpers = new List<MethodDesc>();
                var helperSeen = new HashSet<MethodDesc>();
                foreach (var (mn0, _, _, _) in c.FlowMisses)
                    if (mn0 is RuntimeHelperNode { Helper: var hm } && helperSeen.Add(hm)) helpers.Add(hm);
                helpers.Sort((a, b) => string.CompareOrdinal(a.ToString(), b.ToString()));
                if ((c.BoxFromIdSeeds != null || univMade.Count > 0 || helpers.Count > 0) && ResumeLeft(resume))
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
                    // for the late step))
                    if (c._solver?.NeedsAnotherRound == true)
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
                if (c._solver?.NeedsAnotherRound == true && ResumeLeft(resume))
                {
                    int marked = e.NodeCount;
                    foreach (var m in c._solver.LateMethods) e.Root(new MethodNode(m), "lowering: late import");
                    r = e.Run();
                    if (trace) Report($"resume {resume + 1} (late imports){(discovery ? " [discovery]" : "")}");
                    if (e.NodeCount != marked) { discoverNext = false; continue; }
                }
                // (a discovery round that asked for nothing more: the full lowering next)
                if (discovery) { discoverNext = false; if (trace) Report($"discovery round {resume + 1} found nothing more"); continue; }
            closedEmit:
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
    /// <summary>IL2NATIVE_CLOSED=1 (a migration switch, removed by ME-1.6): the closed path.</summary>
    static readonly bool s_closedStrict = Environment.GetEnvironmentVariable("IL2NATIVE_CLOSED") == "strict";
    static readonly bool s_closed = s_closedStrict || Environment.GetEnvironmentVariable("IL2NATIVE_CLOSED") == "1";
    /// <summary>Whether this compile is the closed path (ShapeFacet's declarations that the old path must not see).</summary>
    internal static bool ClosedPath => s_closed;
    /// <summary>Lines appended to a file several compiles write at once (the gates' lists): tried again while another holds it.</summary>
    static void AppendShared(string file, IEnumerable<string> lines)
    {
        var text = lines.ToList();
        for (int i = 0; ; i++)
            try { System.IO.File.AppendAllLines(file, text); return; }
            catch (System.IO.IOException) when (i < 200) { System.Threading.Thread.Sleep(5 + i % 20); }
    }

    const int MaxResumes = 5;
    static readonly bool s_noDiscoveryRounds = Environment.GetEnvironmentVariable("IL2NATIVE_DISCOVERY_ROUNDS") != "1";
    /// <summary>Whether the lowering after one that constructed <paramref name="made"/> types outside the fixed point is a discovery
    /// round: after a discovery round, while it still finds any; after a full one, when it found many (a program that reflection
    /// makes types for: f449 857); a few (f110's 6) the next full lowering seldom adds to.
    /// IL2NATIVE_DISCOVERY_AFTER=n: after a full one that found n or more (default 50; the tests' 1).</summary>
    /// <summary>The scanner's rules over whole-program facts (2.4, lowering once): the nodes lowering's round steps will ask for that the fixed
    /// point has not marked, from the facts ReachPhase made of it. The made-types runtime: once shared code can serve instances made at run
    /// time (CanonActive), RequestDynTypes and UnivArrayConstructed's DynTypes entry points and template arrays (37 of 102 programs in f1 asked
    /// for them after the reach).</summary>
    internal List<(DepNode, string)> ScanRoots(Result r)
    {
        var roots = new List<(DepNode, string)>();
        void Add(DepNode n, string why) { if (!r.IsMarked(n)) roots.Add((n, why)); }
        // (the reflection facts as lowering's request loop reads them, from the solved type sets: MakeGenericType's definitions)
        List<MemberQuery>? queries = null;
        if (Solution != null) { PremergeFlags(); queries = ResolveMemberQueries(); }
        // (the members a library that needs unreferenced code finds by a name it or the program holds as a string literal, on the framework
        // types the program constructs or names (MemberRecords.LiteralNames, the record's rule): reflected by name, so the engine marks their
        // bodies and thunks as it does any named query's)
        // (lowering's own flow facts grow as it merges the methods it lowers: the scan resolves the flows of every method the reach imported)
        FlowSolver? scanFlow = null;
        List<MemberQuery>? scanQueries = null;
        if (queries != null && _solver != null)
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
            // (every query the records will answer, reflected by the engine as its own flow's are: the bodies, thunks and records it needs)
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
        if (Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1") Console.Error.WriteLine($"scan: canon {CanonActive} opendefs {Facts.Flow.OpenDefs.Count} unknown {Facts.Flow.OpenUnknownDef} methods {Facts.Flow.OpenMethodDefs.Count} made arrays {MadeArraysWanted()} makes solution {Solution != null}");
        if (CanonActive)
        {
            foreach (var name in s_dynTypesHelpers) if (HelperMethod("Il2Native.Runtime", "DynTypes", name) is { } hm) Add(new RuntimeHelperNode(hm), "scanner: made types' runtime");
            Add(new ConstructedNode(_ctx.CanonType.MakeArrayType()), "scanner: made arrays' template");
            Add(new ConstructedNode(_ctx.CanonType.MakePointerType().MakeArrayType()), "scanner: made pointer vectors' template");
        }
        // (the marked instance methods no receiver reached, which the engine did not import but lowering lowers (their facts' Top read as
        // Bottom): their receiver unknown, so the engine reaches what their bodies call)
        foreach (var n in r.LiveNodes)
                if (n is MethodNode { Method: var rm } && !rm.Signature.IsStatic && !rm.IsAbstract && !LoweredInline(rm) && r.Value(new Cell('a', rm, 0)).State == Val.S.Top && !NeverMade(rm))
                    roots.Add((new ReceiverUnknownNode(rm), "scanner: lowered with no receiver"));
        // (closed path: the marked methods lowered as bodies with an argument other than `this` no seen call passed, which lowering reads
        // as Bottom (FinalView.ReadsAsBottom): that argument unknown, so the engine reaches what the body calls with it, as lowering lowers it)
        if (s_closed)
            foreach (var n in r.LiveNodes)
                if (n is MethodNode { Method: var am } && !am.IsAbstract && !LoweredInline(am))
                    for (int i = am.Signature.IsStatic ? 0 : 1, k = am.Signature.Length + (am.Signature.IsStatic ? 0 : 1); i < k; i++)
                        if (FinalView.ReadsAsBottom(r, new Cell('a', am, i))) Add(new ArgumentUnknownNode(am, i), "scanner: lowered with an argument no call passed");
        // (closed path: a dispatch the final body makes on an argument whose value its propagation has Top, which the import declared no slot
        // use for, is lowered as a dispatch, which asks for the slot's use (DispatchFor): declared where the receiver is still Top at the fixed
        // point (the site's cell, MethodSource.TopReceiverSlots) while the argument's own cell is not (lowering reads that Top as Bottom, and
        // may then call a known target), and not in a method the rules above give an unknown argument (its import comes again))
        if (s_closed)
        {
            var again = new HashSet<MethodDesc>();
            foreach (var (rn, _) in roots) if (rn is ReceiverUnknownNode { Method: var um }) again.Add(um); else if (rn is ArgumentUnknownNode { Method: var am2 }) again.Add(am2);
            foreach (var o in r.Set(MethodSource.TopReceiverSlots))
                if (o is TopReceiverSlot { Method: var tm, Slot: var ts, Arg: var ta } site && !again.Contains(tm) && r.IsLive(new MethodNode(tm))
                    && r.Value(new Cell('x', site)).State == Val.S.Top && !FinalView.ReadsAsBottom(r, new Cell('a', tm, ta)))
                    Add(MethodSource.SlotUse(ts), "scanner: a dispatch on a receiver the engine has none of");
        }
        // (a box-from-id site is marked: the value types the reach found a type object can exist for (Memory/BoxesFromIds.cs), which
        // lowering constructs when it lowers the site, IlCompiler.BoxFromIdConstructed)
        if (_solver != null && s_closed)
        {
            bool boxSite = false;
            foreach (var n in r.LiveNodes) if (n is MethodNode { Method: var bm } && Il2Native.IL.Memory.Solver.IsBoxFromIdSite(bm)) { boxSite = true; break; }
            if (boxSite) foreach (var bt in _solver.BoxFromIdTypes) Add(new ConstructedNode(bt), "scanner: a box from a type id");
        }
        // (a store into a cycle-capable slot of a thread build takes its region's lock and exchanges in it: FunctionLowering.Threads.cs
        // StoreRegionEnter, Threads.cs EmitLinkedStructThreaded, MdArrays.cs, UniversalLowering.cs UnivLinkedFn; the helpers they call)
        if (s_closed && ThreadBuild && Groups.Any)
            foreach (var name in s_storeRegionHelpers) if (HelperMethod("Il2Native.Runtime", "Rt", name) is { } sm) Add(new RuntimeHelperNode(sm), "scanner: a store's region");
        // (a counted load from a shared slot takes LoadRetainFn (Threads.cs), which asks for Rt.LoadRetainSlow when there are groups: the ask
        // is the function's own, under Groups.Any alone, and LoadRetainFn is made by lowering loads, linked copies and universal copies)
        // (the slow path's body asks for RunDeferredDestroys when lowered, as the same function does)
        if (s_closed && Groups.Any)
            foreach (var name in s_retainSlowHelpers) if (HelperMethod("Il2Native.Runtime", "Rt", name) is { } rs) Add(new RuntimeHelperNode(rs), "scanner: a retain's slow path");
        // (an async state machine's catch or filter takes Rt.OnAsyncCatch (FunctionLowering.cs OnAsyncCatchFn, DebugInfo.cs): the handlers
        // lowering gives a try's catches and filters, not its finally or fault blocks)
        if (s_closed && HelperMethod("Il2Native.Runtime", "Rt", "OnAsyncCatch") is { } oac)
            foreach (var n in r.LiveNodes)
                if (n is MethodNode { Method: var am } && IsAsyncStateMachineMethod(am) && am.GetTypicalMethodDefinition() is EcmaMethod aem
                    && Internal.IL.EcmaMethodIL.Create(aem) is { } ail && ail.GetExceptionRegions().Any(x => x.Kind is Internal.IL.ILExceptionRegionKind.Catch or Internal.IL.ILExceptionRegionKind.Filter))
                {
                    Add(new RuntimeHelperNode(oac), "scanner: an async catch");
                    break;
                }
        // (a multi-dimensional array's constructor checks its total against the largest array: ThrowHelpers.OutOfMemory, MdArrays.cs MdArrayCtor,
        // which lowering runs for each constructed array that is not a vector, so the same condition: a constructed non-vector array)
        if (s_closed && HelperMethod("Il2Native.Runtime", "ThrowHelpers", "OutOfMemory") is { } oom && r.LiveNodes.Any(n => n is ConstructedNode { Type: ArrayType { IsSzArray: false } }))
            Add(new RuntimeHelperNode(oom), "scanner: a multi-dimensional array's constructor");
        // (a part list's Add, Insert, set_Item, RemoveAt, Clear and Remove, called from outside the list's type, takes Rt.PartListAttach and the
        // detach helpers (FunctionLowering.cs PartListWrap, under Parts and the list's own methods; all four are declared under the same facts)
        if (s_closed && Groups.AnyParts && Groups.PartListTypes.Any())
            foreach (var name in s_partListHelpers) if (HelperMethod("Il2Native.Runtime", "Rt", name) is { } pl) Add(new RuntimeHelperNode(pl), "scanner: a part list's attach and detach");
        if (s_closed)
        {
            void H(string cls, string name, string why) { if (HelperMethod("Il2Native.Runtime", cls, name) is { } hm) Add(new RuntimeHelperNode(hm), why); }
            // (the exports lowering wraps, IlCompiler.cs LowerPhase: AllExports, Packages.cs, which adds the event loop's host exports of a
            // single-threaded build to the export modules' that the engine roots)
            foreach (var (_, xm) in AllExports(_entryMethod)) Add(new MethodNode(xm), "scanner: an export");
            // (the live counter a test's compile names, Finish's il2native_live, as LoweringNeeds declares it for the engine's own compiler)
            if (LiveCounter != null) Add(new RuntimeHelperNode(LiveCounter), "scanner: il2native_live (Finish)");
            // (the part protocol's helpers the generated destroys call, Finish: DestroyPartHelpers, Parts.cs)
            foreach (var name in DestroyPartHelpers()) if (HelperMethod("Il2Native.Runtime", "Rt", name) is { } dh) Add(new RuntimeHelperNode(dh), "scanner: a destroy's part helper (Finish)");
            // (the canonical instances of the open definitions reflection makes types from, OpenGenerics.cs OpenGenericInstances: reflected
            // whole as lowering's member records reflect them, MemberRecords.cs RequestMemberRecords)
            if (Solution != null && scanFlow != null)
            {
                // (a function pointer shared code takes of a static method is fat, and every calli of its signature tests for one
                // (FunctionLowering's CallI): the signatures are known before any calli is lowered, from the marked shared bodies' IL)
                if (CanonActive)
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
                // (shared code's run time, asked by the lowering of canonical bodies: CanonicalLookups.cs, CanonicalSpecs.cs)
                if (CanonActive) foreach (var hn in s_sharedCodeHelpers) { var hp = hn.Split('.'); H(hp[0], hp[1], "scanner: shared code's run time"); }
                foreach (var gt in OpenGenericInstances(scanFlow))
                {
                    // (Activator makes one of a made type through its template's constructor, Activation.cs RequestActivation)
                    if (r.IsMarked(ActivationNode.Instance) && ActivationOf(gt) is { how: 0 or 3, ctor: { } actor }) Add(new MethodNode(actor), "scanner: a shared instance's constructor");
                }
            }
            // (the object-array thunks, DelegateThunks.cs RequestDelegateThunks: once CreateObjectArrayDelegate is reached, every thunkable delegate
            // type with a type id is constructed; a member record gives the types it names ids (MemberRecords.cs RecordedTypes); the records' members
            // are those whose invoke thunks are marked)
            if (HelperMethod("Internal.Runtime.Augments", "DynamicDelegateAugments", "CreateObjectArrayDelegate") is { } coad && r.IsMarked(new MethodNode(coad)))
                foreach (var n in r.LiveNodes.ToList())
                    if (n is MethodNode { Method: ReflectionThunk { What: ReflectionThunk.Kind.Method or ReflectionThunk.Kind.Ctor, Ctor: { } rm } })
                        foreach (var t in RecordedTypes(rm))
                            if (ThunkableDelegate(t, byRef: true)) Add(new ConstructedNode(t), "scanner: a delegate type a member record names (object-array thunk)");
            if (Solution != null && scanFlow != null)
                foreach (var gt in OpenGenericInstances(scanFlow))
                    Add(new ReflectedNode(gt, ReflectionSource.Members(QKind.Member, QInstance | QStatic | QPublic | QNonPublic, -1)), "scanner: an open definition's shared instance");
            // (the shared instances of the generic methods a MakeGenericMethod not followed can be made on, OpenGenerics.cs OpenGenericMethodInstances,
            // over the scan's flow and the generic methods the engine reflected: lowering's records list each (MembersOf's extras) with the query of
            // its name on its owner (MemberRecords.cs MadeMethodQuery), and its invoke thunk once the invoker is reached (ExtraThunked))
            if (Solution != null && scanFlow != null)
            {
                bool invoker = InvokerReachedIn(m => r.IsMarked(new MethodNode(m)), "RuntimeMethodInfo", "InternalInvoke");
                // (and the Enumerable methods a marked Queryable method stands for, OpenGenerics.cs QueryableCounterparts: made methods as those are)
                var queryable = new List<MethodDesc>();
                foreach (var n in r.LiveNodes) if (n is MethodNode { Method: { HasInstantiation: true } qm }) queryable.Add(qm);
                foreach (var mm in OpenGenericMethodInstances(scanFlow, r.Set(ReflectionSource.ReflectedGenericMethods).OfType<MethodDesc>()).Concat(QueryableCounterparts(queryable)).Distinct().ToList())
                {
                    if (MadeMethodQuery(mm) is not { Target: { } qt } mq || qt.IsGenericDefinition || !NotCanon(qt)) continue;
                    Add(new ReflectedNode(qt, ReflectionSource.Members(mq.Kind, mq.Scope, mq.Arity), mq.Name), "scanner: a shared generic method instance's name");
                    if (invoker && ExtraThunked(mm)) Add(new MethodNode(ReflectionThunk.ForMethod(mm)), "scanner: a shared generic method instance's invoke thunk");
                }
            }
            // (Delegate.Method is asked (Delegate.GetMethodImpl, which reads Rt.DelegateMethodEntry, is marked): the methods of the delegates the
            // marked bodies make are listed, DelegateMethods.cs DelegateMethodQueriesOf: their queries, and a generic instance's invoke thunk)
            if (_solver != null && HelperMethod("System", "Delegate", "GetMethodImpl") is { } gmi && r.IsMarked(new MethodNode(gmi)))
            {
                bool invoker = InvokerReachedIn(m => r.IsMarked(new MethodNode(m)), "RuntimeMethodInfo", "InternalInvoke");
                var constructed = r.LiveNodes.OfType<ConstructedNode>().Select(cn => cn.Type).ToList();
                var seenTargets = new HashSet<MethodDesc>();
                void Query(MemberQuery q) { if (q.Target is { } qt && !qt.IsGenericDefinition && NotCanon(qt)) Add(new ReflectedNode(qt, ReflectionSource.Members(q.Kind, q.Scope, q.Arity), q.Name), "scanner: a delegate's method"); }
                void Extra(MethodDesc xm) { if (invoker && ExtraThunked(xm)) Add(new MethodNode(ReflectionThunk.ForMethod(xm)), "scanner: a delegate's generic method's invoke thunk"); }
                foreach (var n in r.LiveNodes.ToList())
                    if (n is MethodNode { Method: var dm } && _solver.SummaryOf(dm) is { } ds)
                        foreach (var d in ds.Delegates) if (seenTargets.Add(d.Target)) DelegateMethodQueriesOf(d.Target, constructed, Query, Extra);
            }
            // (ldtoken of a field, method or constructor in a marked body (FieldInfo.GetFieldFromHandle, MethodBase.GetMethodFromHandle, the
            // expression trees the C# compiler writes over members): the handle is the record entry, DelegateMethods.cs TokenQueriesOf: its queries,
            // and a generic instance's invoke thunk)
            if (Solution != null)
            {
                bool invoker = InvokerReachedIn(m => r.IsMarked(new MethodNode(m)), "RuntimeMethodInfo", "InternalInvoke");
                void Query(MemberQuery q) { if (q.Target is { } qt && !qt.IsGenericDefinition && NotCanon(qt)) Add(new ReflectedNode(qt, ReflectionSource.Members(q.Kind, q.Scope, q.Arity), q.Name), "scanner: a member's handle"); }
                void Extra(MethodDesc xm) { if (invoker && ExtraThunked(xm)) Add(new MethodNode(ReflectionThunk.ForMethod(xm)), "scanner: a handle's generic method's invoke thunk"); }
                foreach (var n in r.LiveNodes.ToList())
                    if (n is MethodNode { Method: var tm })
                        foreach (var o in TokenMembersOf(tm)) TokenQueriesOf(o, Query, Extra);
            }
            // (a query whose Type is not followed reaches every type the program has the Type object of, as lowering's anyTarget has them
            // (MemberRecords.cs RequestMemberRecords: the constructed types and the type objects); the engine's rule follows the constructed ones
            // (Reflection.cs Reflected), so the type objects it does not construct are reflected here, by lowering's own filter, UnknownReaches)
            if (Solution != null)
            {
                var anyNodes = r.LiveNodes.OfType<ReflectedNode>().Where(rn => (rn.Members & ReflectionSource.AnyType) != 0).ToList();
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
            }
            // (a query whose Type and name are not followed keeps, on the framework types lowering's anyTarget has (the constructed types and the
            // type objects), the members whose names a library that needs unreferenced code or the program holds as literals (MemberRecords.cs
            // MembersOf, LiteralQuery and LiteralMemberNames, over LiteralNames of the scan's flow): each such name is reflected here)
            if (Solution != null && scanFlow != null && LiteralNames(scanFlow.UnknownUnnamedSinks) is { } scanLiteral)
            {
                var anyNodes = r.LiveNodes.OfType<ReflectedNode>().Where(rn => (rn.Members & ReflectionSource.AnyType) != 0 && rn.Name == null).ToList();
                if (anyNodes.Count > 0)
                    foreach (var x in r.Set(ReflectionSource.AllConstructed).OfType<TypeDesc>().Concat(r.Set(ReflectionSource.TypeObjects).OfType<TypeDesc>()).Distinct().ToList())
                        if (x is MetadataType t && !t.IsGenericDefinition && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(t))
                            foreach (var rn in anyNodes)
                            {
                                var (kind, scope, arity, _) = ReflectionSource.Decode(rn.Members);
                                if (kind == QKind.Array || !LiteralQuery(new MemberQuery(null, kind, null, scope, arity), t)) continue;
                                foreach (var nm in LiteralMemberNames(t, scanLiteral)) Add(new ReflectedNode(t, rn.Members & ~ReflectionSource.AnyType | ReflectionSource.FromAny, nm), "scanner: a literal member name");
                            }
            }
            // (the arrays reflection can make of the element types the program names, Assemblies.cs RequestArrayTypes, once a marked body reads the
            // array-of table: the same element rules over the reached summaries, the constructed types and the type objects, and the exact arrays of
            // other ranks, CanonicalArrays.cs RequestArrayTemplates)
            if (s_closed && _solver != null && r.IsMarked(IntrinsicNode("TypeInfo.ArrayOf")))
            {
                var attributeType = _ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false);
                var live = new List<TypeDesc>();
                foreach (var n in r.LiveNodes) if (n is ConstructedNode cn) live.Add(cn.Type);
                var elements = new List<TypeDesc>();
                foreach (var sm in _solver.ReachedSummaries())
                {
                    elements.AddRange(sm.ArrayElementTypes); elements.AddRange(sm.EmitTypes);
                    if (attributeType != null) foreach (var qa in sm.AttributeQueryTypes) if (IsSubclassOf(qa, attributeType)) elements.Add(qa);
                }
                if (Facts.AttributeQueryUnknownType && attributeType != null) foreach (var to in Facts.TypeObjects) if (IsSubclassOf(to, attributeType)) elements.Add(to);
                if (TryCoreMethod("System", "Delegate", "NewList") is not null)
                    foreach (var dt in live)
                        if (dt is not ArrayType && dt.IsDelegate && !dt.IsGenericDefinition && !dt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !dt.IsCanonicalSubtype(CanonicalFormKind.Any))
                            Add(new ConstructedNode(dt.MakeArrayType()), "scanner: a delegate type's list");
                if (Facts.ArrayElementUnknown)
                {
                    var seenI = new HashSet<TypeDesc>();
                    // (lowering reads the types it gave ids and its stubs' owners: here the constructed types, the type objects, and the owners of
                    // the marked methods and of the dispatched slots)
                    var owners = new List<TypeDesc>();
                    foreach (var n in r.LiveNodes) { if (n is MethodNode { Method: var om }) owners.Add(om.OwningType); else if (n is SlotUseNode { Slot: var os }) owners.Add(os.OwningType); }
                    foreach (var t in live.Concat(Facts.TypeObjects).Concat(owners).ToList())
                    {
                        if (t is MetadataType mt0 && IsCollectionInterfaceInstance(mt0) && seenI.Add(mt0)) elements.Add(mt0.Instantiation[0]);
                        if (t is ArrayType { IsSzArray: true } at0 && !at0.ElementType.IsValueType && !at0.ElementType.IsPointer) elements.Add(at0.ElementType);
                    }
                }
                var exact = new SortedSet<int>();
                bool anyExact = false;
                foreach (var cm in ArrayCreators()) if (RankTaking(cm) && r.IsMarked(new MethodNode(ReflectionThunk.ForMethod(cm)))) anyExact = true;
                foreach (var n in r.LiveNodes)
                    if (n is MethodNode { Method: var lm } && lm.GetTypicalMethodDefinition() is EcmaMethod em && em.Module != _ctx.SystemModule)
                        foreach (int k in CreatorSites(em)) { if (k < 0) anyExact = true; else exact.Add(k); }
                if (anyExact) { exact.Add(1); exact.Add(2); exact.Add(3); }
                bool canonNow = CanonActive;
                var seenE = new HashSet<TypeDesc>();
                foreach (var t in elements)
                {
                    if (!seenE.Add(t) || t.IsByRef || t.IsFunctionPointer || t.IsVoid || t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
                        || t is MetadataType { IsByRefLike: true } || t.IsCanonicalSubtype(CanonicalFormKind.Any)) continue;
                    Add(new ConstructedNode(t.MakeArrayType()), "scanner: an array reflection can make");
                    if (canonNow && !t.IsValueType) continue;
                    foreach (int k in exact) Add(new ConstructedNode(t.MakeArrayType(k)), "scanner: an array of another rank reflection can make");
                }
            }
            // (the shared templates of the arrays reflection can make, CanonicalArrays.cs RequestArrayTemplates: the ranks of
            // ReflectedArrayRanks, read from the marked methods and thunks as lowering reads them from the lowered ones)
            if (CanonActive)
            {
                var ranks = new SortedSet<int>();
                bool anyRank = false;
                foreach (var cm in ArrayCreators()) if (RankTaking(cm) && r.IsMarked(new MethodNode(ReflectionThunk.ForMethod(cm)))) anyRank = true;
                foreach (var n in r.LiveNodes)
                    if (n is MethodNode { Method: var lm } && lm.GetTypicalMethodDefinition() is EcmaMethod em && em.Module != _ctx.SystemModule)
                        foreach (int k in CreatorSites(em)) { if (k < 0) anyRank = true; else ranks.Add(k); }
                if (anyRank) for (int k = 1; k <= MaxArrayRank; k++) ranks.Add(k);
                bool univ = r.IsMarked(new ConstructedNode(_ctx.UniversalCanonType.MakeArrayType()));
                foreach (int k in ranks)
                {
                    Add(new ConstructedNode(_ctx.CanonType.MakeArrayType(k)), "scanner: a made array's template");
                    if (univ) Add(new ConstructedNode(_ctx.UniversalCanonType.MakeArrayType(k)), "scanner: a made array's universal template");
                }
            }
            // (the thread build's exports and entry, Threads.cs EmitThreadEntry)
            if (ThreadBuild)
            {
                foreach (var name in new[] { "ParkAll", "ResumeAll", "ParkedCount", "LiveCount", "Run" }) H("Threads", name, "scanner: the thread entry");
                if (Groups.Any) foreach (var name in new[] { "ArenaRetainSlow", "ArenaReleaseSlow", "RunDeferredDestroys" }) H("Rt", name, "scanner: the thread entry");
            }
            // (a constructed type with a finalizer: the finalizer and the finalizer thread's entry points, Finalizers.cs RequestFinalizers;
            // a constructed IDynamicInterfaceCastable: DynamicCasts.cs RequestDynamicCastables)
            bool fin = false, dyn = false;
            foreach (var n in r.LiveNodes)
                if (n is ConstructedNode { Type: var ct })
                {
                    if (FinalizerOf(ct) is { } fm) { Add(new MethodNode(fm), "scanner: a finalizer"); fin = true; }
                    if (ct.IsIDynamicInterfaceCastable) dyn = true;
                }
            if (fin) foreach (var name in new[] { "Enter", "Leave", "Escaped" }) H("FinalizerThread", name, "scanner: the finalizer thread");
            if (dyn) foreach (var name in new[] { "IsImplemented", "ThrowInvalidCast", "GetImplementation", "ThrowEntryPointNotFound", "StoreFits" }) H("DynamicCastable", name, "scanner: dynamic casts");
            // (a call through an interface slot on such an object calls the default method of each implementation interface the object may
            // answer, DynamicCasts.cs DynamicDefault: the interfaces marked [DynamicInterfaceCastableImplementation] the program names or constructs)
            if (dyn)
            {
                var impls = r.Set(ReflectionSource.TypeObjects).OfType<TypeDesc>().Concat(r.LiveNodes.OfType<ConstructedNode>().Select(cn => cn.Type)).Where(IsDynamicImplementation).Distinct().ToList();
                foreach (var n in r.LiveNodes.ToList())
                {
                    // (a generic virtual method's call: the slot instantiated as the call is, as lowering's stubs hold it)
                    MethodDesc? ds = n switch { SlotUseNode { Slot: var su } => su, GvmUseNode g => _ctx.GetInstantiatedMethod(g.Slot, g.Inst), _ => null };
                    if (ds != null && DynamicSlot(ds))
                        foreach (var impl in impls) if (DynamicDefault(ds, impl) is { } dim) Add(new MethodNode(dim), "scanner: a dynamic cast's default method");
                }
            }
            // (the field plans, once ValueType's Equals and GetHashCode can read them (TypeInfo.FieldPlans in ValueType.PlanOf): each boxed
            // value type's plan boxes the field types it compares by their own Equals and GetHashCode, FieldPlans.cs Walk, the rule PlanOf uses)
            if (HelperMethod("System", "ValueType", "PlanOf") is { } vplan && r.IsMarked(new MethodNode(vplan)))
                foreach (var n in r.LiveNodes.ToList())
                    if (n is ConstructedNode { Type: var bt } && !bt.IsCanonicalSubtype(CanonicalFormKind.Any) && PlanWalked(bt) is { } bmt) // (a shared form has no field offsets: t483)
                        Walk(bmt, 0, new List<PlanSeg>(), b => Add(new ConstructedNode(b), "scanner: a field plan's box"));
            // (dependent handles of a group's keys, Groups.cs RequestGroupRuntime)
            if (Groups.Any && DependentsReached() && Groups.CycleTypes.Any(Groups.VisitsDependents)) H("WeakSlots", "VisitDependents", "scanner: a group's dependents");
        }
        // (an array creator over an element the flow does not follow, with universal code: the universal array, UniversalArrays.cs UnivArraysForCreators)
        if (Facts.ArrayElementUnknown)
            Add(new ConstructedNode(_ctx.UniversalCanonType.MakeArrayType()), "scanner: the universal array");
        return roots;
    }

    static readonly string[] s_sharedCodeHelpers = ["DynDict.Fill", "DynDict.Of", "DynTypes.Allocate", "DynTypes.CastFailed", "DynTypes.ClosureContext", "DynTypes.ClosureTarget", "DynTypes.ContextFor", "DynTypes.ContextObject", "DynTypes.ContextOf", "DynTypes.FatPointer", "DynTypes.MakeClosure", "DynTypes.MethodContext", "DynTypes.NewRefArray", "DynTypes.ReleaseThreadBlocks"];
    static readonly string[] s_storeRegionHelpers = ["StoreLockIf", "StoreLockAtIf", "StoreUnlockIf", "RegionExchange"];
    static readonly string[] s_retainSlowHelpers = ["LoadRetainSlow", "RunDeferredDestroys"];
    static readonly string[] s_partListHelpers = ["PartListAttach", "PartListDetachAt", "PartListDetachAll", "PartListDetachItem"];

    static bool DiscoverAfter(bool discovery, int made) => discovery ? made > 0 : made >= s_discoverAfter;
    static readonly int s_discoverAfter = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_DISCOVERY_AFTER"), out int da) && da > 0 ? da : 50;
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
        DataflowMisses = all.Count; DataflowPrimaryMisses = misses.Count; DataflowRequests = _earlierPrimaryMisses + misses.Count; DataflowTraps = c.DataflowTraps;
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

    /// <summary>Lowering's reach (Solver.Reach): a queue's imports on the engine's threads.</summary>
    Action<IReadOnlyList<int>, Action<int>>? ReachImports()
    {
        if (EngineExecutor() is not EngineImports ex) return null;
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

