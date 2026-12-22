#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection.Metadata;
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
    public bool Handles(DepNode n) => n is MethodNode or ConstructedNode or RootNode or GeneratedNode or RuntimeHelperNode or KeyNode or ReceiverUnknownNode or DynamicDelegateStorageNode or AssemblyAttributeRowsNode or AssemblyAttributeDataDefinitionNode or AssemblyAttributeMemberDemandNode or LiteralMemberTypeNode or AssemblyAttributeFactoryCandidateNode or ReflectedInvocationNode or ReflectedAddressNode;
    public void Dependencies(DepNode n, IFactView facts, IDepSink sink) => c.LoweringNeeds(n, facts, sink);
}

/// <summary>The runtime helpers an import's IR shape makes lowering call:
/// the union over every import of the method, so the method's processing stays monotone when a later import's shape (under
/// weaker facts) does not contain an earlier one's; declaring more costs size, never soundness.</summary>
/// <summary>A positively named or constructed candidate for a literal-expanded reflection query.</summary>
internal sealed record LiteralMemberTypeNode(MetadataType Type) : DepNode
{
    public override string ToString() => "literal reflection of " + Type;
}

/// <summary>A marked instance method's receiver is unknown (ScanRoots): no way in passed one, yet lowering lowers its body.</summary>
public sealed record ReceiverUnknownNode(MethodDesc Method) : DepNode { public override string ToString() => "receiver unknown " + Method; }

sealed record DynamicDelegateStorageNode(TypeDesc Delegate, bool Invokes) : DepNode
{
    public override string ToString() => (Invokes ? "dynamic call storage " : "dynamic argument storage ") + Delegate;
}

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
    /// <summary>Every reentry into the scanner within the published attempt, including discovery-only runs.</summary>
    public int ScanReentriesInAttempt { get; private set; }
    /// <summary>Literal-expanded reflection edges in the initial Scan result, before Solve.</summary>
    internal int InitialScanLiteralMemberEdges { get; private set; }
    public int DataflowMisses { get; private set; }
    public int DataflowPrimaryMisses { get; private set; }
    /// <summary>After a Dataflow compile: the primary misses of every lowering, the ones the engine resumed from included (761).</summary>
    public int DataflowRequests { get; private set; }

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
    static readonly Cell ReachableModules = new('x', "reachable modules");
    // Owned by the scanner. Reprocessing a node cannot recreate a value with
    // different embedded array identities or reopen Front's bound payload.
    readonly Dictionary<Il2Native.IL.Types.AttributeDefinition, AssemblyAttributeFactoryRow> _scanAttributeRecipes = new();

    static EcmaModule? DefinitionModule(TypeDesc type)
    {
        while (type is ParameterizedType parameterized) type = parameterized.ParameterType;
        return (type.GetTypeDefinition() as MetadataType)?.Module as EcmaModule;
    }

    const string LiteralMemberTargets = "literal reflection targets";
    static readonly Cell LiteralQueryModules = new('x', "unresolved queries' annotated lexical sources");
    static readonly Cell LiteralQueryKinds = new('x', "unresolved literal reflection kinds");

    void DeclareUnresolvedLiteralQuery(FlowSink query, IDepSink sink)
    {
        if (s_noScanLiterals || s_noLiteralMembers || query.Name != null) return;
        if (query.Kind is not (QKind.Ctor or QKind.Array))
            sink.Add(LiteralQueryKinds, ReflectionSource.Members(query.Kind, query.Scope, query.Arity));
        if (query.At is not { } site || _attempt.Sources.ReadUnreferencedCodeSource(site) is not { } module) return;
        sink.Add(LiteralQueryModules, module);
        sink.Static(new KeyNode(LiteralMemberTargets), "annotated unresolved reflection may consume literal names");
    }

    LiteralReflectionNames? FreezeLiteralNames(Result scan) => scan.IsLive(new KeyNode(LiteralMemberTargets))
        ? LiteralNames(scan.Set(LiteralQueryModules).OfType<EcmaModule>(), scan.Set(ReachableModules).OfType<EcmaModule>())
        : null;

    static bool LiteralTarget(object candidate, out MetadataType type)
    {
        if (candidate is MetadataType mt && !mt.IsGenericDefinition &&
            !mt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(mt) && IsFrameworkModule(mt))
        {
            type = mt;
            return true;
        }
        type = null!;
        return false;
    }

    internal void LoweringNeeds(DepNode n, IFactView facts, IDepSink sink)
    {
        if (DataflowNoNeeds && n is not RuntimeHelperNode) return;
        // Positive sources of observable assembly identities. A metadata-read
        // declaration subscribes to this cell rather than to the loader's cache.
        if (n is MethodNode { Method.OwningType: var owner } && DefinitionModule(owner) is { } methodModule)
            sink.Add(ReachableModules, methodModule);
        if (n is ConstructedNode { Type: var constructedType } && DefinitionModule(constructedType) is { } typeModule)
            sink.Add(ReachableModules, typeModule);
        if (n is GeneratedNode { Kind: GenKind.ReflectionRecord, Key: TypeDesc reflected } && DefinitionModule(reflected) is { } reflectionModule)
            sink.Add(ReachableModules, reflectionModule);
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
            case ReflectedInvocationNode or ReflectedAddressNode:
                var creator = n is ReflectedInvocationNode invocation ? invocation.Method : ((ReflectedAddressNode)n).Method;
                if (ArrayTypeNameFacts.IsRankedCreateInstance(creator))
                    sink.Static(new ReflectiveArrayRankDemandNode(creator, ReflectiveArrayRankUse.Allocation), "an indirect reflective allocation with unknown array rank");
                else if (ArrayTypeNameFacts.IsTypeGetType(creator) || ArrayTypeNameFacts.IsMakeArrayType(creator))
                    sink.Static(new ReflectiveArrayRankDemandNode(creator, ReflectiveArrayRankUse.Metadata), "an indirect metadata lookup with unknown array rank");
                break;
            case AssemblyAttributeRowsNode { MetadataOnly: false }:
                var attributeType = _ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false);
                var attributeTypes = facts.Set(ReflectionSource.TypeObjects).OfType<TypeDesc>().ToHashSet();
                bool allAttributes = Il2Native.IL.Reach.ProgramFacts.Off ||
                    attributeType != null && attributeTypes.Contains(attributeType);
                foreach (var module in facts.Set(ReachableModules).OfType<EcmaModule>()
                    .OrderBy(m => m.Assembly.GetName().Name, StringComparer.Ordinal))
                    foreach (var definition in _attempt.Sources.ReadModule(module).AssemblyAttributes)
                    {
                        if (definition.Constructor is not { } constructor) continue;
                        if (!allAttributes && !Il2Native.IL.Reach.ProgramFacts.ContainsInChain(
                            attributeTypes, constructor.OwningType, attributeType)) continue;
                        var key = new AssemblyAttributeMetadataKey(definition.Module, definition.RowNumber);
                        sink.Static(new AssemblyAttributePresenceNode(key, constructor.OwningType), "assembly attribute type can be queried");
                        sink.Static(new GeneratedNode(GenKind.ReflectionRecord, constructor.OwningType), "attribute type in an assembly presence query");
                        sink.Conditional(AssemblyAttributeInstantiationNode.Instance, new AssemblyAttributeFactoryCandidateNode(definition),
                            "a reachable assembly attribute factory may run");
                    }
                break;
            case AssemblyAttributeFactoryCandidateNode { Definition: var factoryDefinition }:
                if (factoryDefinition.Constructor is not { } factoryConstructor) break;
                if (!_scanAttributeRecipes.TryGetValue(factoryDefinition, out var factoryRow))
                {
                    AttributeFactoryRecipe? recipe = null;
                    string? diagnostic = null;
                    try { recipe = BindAttributeFactory(factoryDefinition.Read()); }
                    catch (Exception ex) when (ex is BadImageFormatException or TypeSystemException)
                    {
                        diagnostic = ex.GetType().Name;
                    }
                    factoryRow = new(new(factoryDefinition.Module, factoryDefinition.RowNumber), factoryConstructor, recipe, diagnostic);
                    _scanAttributeRecipes.Add(factoryDefinition, factoryRow);
                }
                sink.Static(new AssemblyAttributeRecipeNode(factoryRow), "the bound assembly factory declaration");
                if (factoryRow.Recipe is { } factoryRecipe) DeclareAttributeFactoryEffects(factoryRecipe, sink);
                break;
            case AssemblyAttributeRowsNode { MetadataOnly: true }:
                foreach (var module in facts.Set(ReachableModules).OfType<EcmaModule>()
                    .OrderBy(m => m.Assembly.GetName().Name, StringComparer.Ordinal))
                    foreach (var definition in _attempt.Sources.ReadModule(module).AssemblyAttributes)
                    {
                        if (definition.Constructor is not { } ctor) continue;
                        Il2Native.IL.Types.AttributeSource? source = null;
                        string? decodeError = null;
                        try { source = definition.Read(); }
                        catch (Exception ex) when (ex is BadImageFormatException or TypeSystemException)
                        {
                            decodeError = ex.GetType().Name;
                        }
                        sink.Static(new AssemblyAttributeDataDefinitionNode(definition, ctor, source, decodeError),
                            "metadata read of a reachable assembly");
                    }
                break;
            case AssemblyAttributeDataDefinitionNode { Definition: var attributeDefinition, Source: { } source }:
                foreach (var metadataType in AttributeMetadataTypes(source))
                    for (var required = metadataType; ; )
                    {
                        sink.Static(new GeneratedNode(GenKind.ReflectionRecord, required), "type named by assembly attribute data");
                        if (required is not ParameterizedType parameterized) break;
                        required = parameterized.ParameterType;
                    }
                foreach (var (type, mask, byName) in AttributeArgumentDemands(source.Module, source.Constructor,
                    (DefType)source.Constructor.OwningType, source.Arguments))
                    sink.Static(new AssemblyAttributeMemberDemandNode(attributeDefinition, type, mask, byName),
                        "assembly attribute argument has a trimming annotation");
                break;
            case AssemblyAttributeMemberDemandNode annotatedDemand:
                sink.Static(new GeneratedNode(GenKind.ReflectionRecord, annotatedDemand.Type), "type named by an annotated attribute argument");
                if (annotatedDemand.ByName) sink.Add(ReflectionSource.TypeObjects, annotatedDemand.Type);
                FlowSolver.DamQueries(annotatedDemand.Type, annotatedDemand.Mask, q => sink.Static(
                    new ReflectedNode(annotatedDemand.Type, ReflectionSource.Members(q.Kind, q.Scope, q.Arity), q.Name),
                    "members required by an annotated assembly attribute argument"));
                break;
            case KeyNode { Key: LiteralMemberTargets }:
                if (facts.Set(LiteralQueryModules).Count == 0 || facts.Set(LiteralQueryKinds).Count == 0) break;
                // Construction and explicit type-object uses may arrive in either
                // order relative to the unresolved query. A declaration creates
                // no new construction witness just by naming a type.
                foreach (var item in facts.Set(MethodSource.AllConstructed))
                    if (LiteralTarget(item, out var constructed))
                        sink.Conditional(new ConstructedNode(constructed), new LiteralMemberTypeNode(constructed), "constructed literal reflection target");
                foreach (var item in facts.Set(ReflectionSource.TypeObjects))
                    if (LiteralTarget(item, out var named))
                        sink.Static(new LiteralMemberTypeNode(named), "named literal reflection target");
                break;
            case LiteralMemberTypeNode target:
                var kinds = facts.Set(LiteralQueryKinds);
                if (kinds.Count == 0 || LiteralNames(facts.Set(LiteralQueryModules).OfType<EcmaModule>(),
                    facts.Set(ReachableModules).OfType<EcmaModule>()) is not { } names) break;
                var memberSource = _attempt.Sources.ReadTypeMembers(target.Type);
                foreach (var name in memberSource.Names)
                    if (names.Has(target.Type, name) || name == memberSource.DefaultMember)
                        foreach (var kind in kinds)
                            if (kind is int members)
                                sink.Static(new ReflectedNode(target.Type, members | ReflectionSource.FromAny, name),
                                    "literal reflection of an unresolved member");
                break;
            case RootNode:
                if (_programModule != null) sink.Add(ReachableModules, _programModule);
                if (_ctx.SystemModule is EcmaModule coreModule) sink.Add(ReachableModules, coreModule);
                foreach (var module in ExportModules) sink.Add(ReachableModules, module);
                // A planned build can use this family regardless of what ownership proves.
                // Declare it in scan, not by returning from solve to add it as a root.
                if (Il2Native.IL.Memory.Pipeline.Planned)
                {
                    DeclareFamily(sink, PlanKeepers, "Rt+ReturnKeepers", s_keeperHelpers);
                    sink.Static(new KeyNode(PlanKeepers), "ownership keeper alternatives");
                }
                if (!Il2Native.IL.Memory.StoreKinds.Off && HelperMethod("Il2Native.Runtime", "Rt", "ArenaLink") != null)
                {
                    // Bind the alternatives now without treating their declarations as live calls or constructions.
                    DeclareFamily(sink, PlanGroups, "Rt", s_arenaHelpers);
                    if (!s_noScanParts) DeclareFamily(sink, PlanParts, "Rt", s_partHelpers);
                }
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
                if (LiveCounterRoot is { } liveCounter) RuntimeHelper(sink, liveCounter, "il2native_live");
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
            case KeyNode { Key: DynamicDelegateArgumentsKey or DynamicDelegateInvokeKey } key:
                foreach (var candidate in facts.Set(MethodSource.AllConstructed))
                    if (candidate is TypeDesc type && ThunkableDelegate(type, byRef: false))
                        sink.Conditional(new ConstructedNode(type), new DynamicDelegateStorageNode(type, key.Key == DynamicDelegateInvokeKey),
                            "storage for a constructed delegate");
                break;
            case DynamicDelegateStorageNode recipe:
                var demand = recipe.Invokes ? DynamicDelegateDemand.Invoke : DynamicDelegateDemand.Arguments;
                foreach (var (made, _) in DynamicThunkStorage(recipe.Delegate, demand))
                    sink.Static(new ConstructedNode(made), "dynamic delegate thunk storage");
                if (!recipe.Invokes)
                {
                    Helper(sink, "System", "Delegate", "DynamicValueArgument", "dynamic delegate argument conversion");
                    Helper(sink, "System", "Delegate", "DynamicArgumentFailed", "dynamic delegate argument conversion");
                }
                break;
            case KeyNode { Key: PlanGroups or PlanParts or PlanKeepers } family:
                var reason = family.Key switch
                {
                    PlanGroups => "the plan's groups",
                    PlanParts => "the plan's parts",
                    _ => "the plan's keepers",
                };
                foreach (var candidate in facts.Set(FamilyDeclarations(family.Key)))
                {
                    if (candidate is not MethodDesc method) throw new InvalidOperationException($"Invalid scan declaration for {family.Key}");
                    RuntimeHelper(sink, method, reason);
                }
                break;
            case ConstructedNode { Type: ArrayType { IsSzArray: true } ua } when !ArrayTypeNameFacts.ScanDynamicTypesDisabled && ua.ElementType == ua.Context.UniversalCanonType:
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
    void DeclareAttributeFactoryEffects(AttributeFactoryRecipe recipe, IDepSink sink)
    {
        var (_, constructor, _) = recipe.Source;
        sink.Static(new ConstructedNode(constructor.OwningType), "a reflected attribute instance");
        RuntimeHelper(sink, constructor, "constructor called by a reflected attribute factory");
        sink.Static(new InitNode(constructor.OwningType), "attribute constructor initialization");
        for (TypeDesc? t = constructor.OwningType; t != null && !t.IsObject; t = t.BaseType)
            sink.Static(new ConstructedNode(t.MakeArrayType()), "results of attribute lookup");
        if (_ctx.SystemModule.GetType("System"u8, "AttributeUsageAttribute"u8, throwIfNotFound: false) is { } usage)
            sink.Static(new ConstructedNode(usage.MakeArrayType()), "results of attribute usage lookup");
        void Value(AttributeValueRecipe value)
        {
            switch (value.Kind)
            {
                case AttributeValueKind.Type:
                    sink.Static(new GeneratedNode(GenKind.ReflectionRecord, value.Type!), "type named by an attribute value");
                    Helper(sink, "System", "Type", "FromId", "type value of a reflected attribute");
                    break;
                case AttributeValueKind.Array:
                    sink.Static(new ConstructedNode(value.Type!), "array value of a reflected attribute");
                    foreach (var element in value.Elements) Value(element);
                    break;
                case AttributeValueKind.Box:
                    sink.Static(new ConstructedNode(value.Type!), "boxed value of a reflected attribute");
                    Value((AttributeValueRecipe)value.Value!);
                    break;
            }
        }
        foreach (var parameter in recipe.Parameters) Value(parameter);
        foreach (var assignment in recipe.Assignments)
        {
            Value(assignment.Value);
            if (assignment.Field is { } field)
                sink.Contribute(new Cell('f', field), Val.Bottom);
            else if (assignment.Setter is { } setter)
            {
                RuntimeHelper(sink, setter, "named setter called by a reflected attribute factory");
                Helper(sink, "Il2Native.Runtime", "Meta", "AttributeSetter", "reflected attribute setter error context");
            }
        }
    }

    static MethodDesc? DefaultConstructor(DefType t)
    {
        foreach (var x in t.GetMethods()) if (x.IsConstructor && x.Signature.Length == 0) return x;
        return null;
    }

    internal const string PlanGroups = "plan: groups", PlanKeepers = "plan: keepers";
    static readonly string[] s_arenaHelpers = ["ArenaRetain", "ArenaRelease", "AllocObjectArena", "FreeObjectArena", "ArenaVisit", "ArenaVisitElement",
        "ArenaArrayCopy", "ArenaArrayClear", "ArenaLink", "ArenaUnlink", "ArenaLinkAt", "ArenaUnlinkAt", "ArenaPin", "ArenaPinElements", "ArenaLinkFresh",
        "ArenaUnlinkFresh", "ArenaMove", "ArenaLinkDependent", "ArenaUnlinkDependent", "ArenaRetainSlow", "ArenaReleaseSlow", "LinkSite"];

    static readonly string[] s_partHelpers = ["PartRetainSlow", "PartReleaseSlow", "PartAttach", "PartDetach", "UpStore"];
    static readonly string[] s_keeperHelpers = ["Hold", "HoldFrom", "Take"];

    internal static Cell FamilyDeclarations(string family) => new('P', family);

    void DeclareFamily(IDepSink sink, string family, string runtimeType, IReadOnlyList<string> alternatives)
    {
        var cell = FamilyDeclarations(family);
        foreach (var name in alternatives)
            if (HelperMethod("Il2Native.Runtime", runtimeType, name) is { } method) sink.Add(cell, method);
    }

    /// <summary>The group families selected from scan declarations. Activation still resumes the legacy engine.</summary>
    IEnumerable<KeyNode> PlanKeys()
    {
        if (Groups.Any) yield return new KeyNode(PlanGroups);
        // (the plan has part pairs: Parts.cs's runtime. IL2NATIVE_NO_SCAN_PARTS=1: lowering asks for it)
        if (!s_noScanParts && Groups.AnyParts) yield return new KeyNode(PlanParts);
    }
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
        bool attributeFactoryCaller = b.Method.GetName() == "Attributes" &&
            b.Method.OwningType is MetadataType type && type.Module == _ctx.SystemModule &&
            type.GetName() == "Meta" && type.GetNamespace() == "Il2Native.Runtime";
        void H(string ns, string type, string name, string why)
        {
            if (HelperMethod(ns, type, name) is { } m && seen.Add(new RuntimeHelperNode(m))) r.Add((new RuntimeHelperNode(m), why));
        }
        foreach (var bl in b.Blocks)
            foreach (var n in bl.Code)
            {
                if (n.Op == Il2Native.IL.Ir.Opc.Call && n.X is MethodDesc table &&
                    table.GetName() is "AssemblyAttributeRows" or "AssemblyAttributeFactoryRows" or "AssemblyAttributeDataRows" &&
                    table.OwningType is MetadataType owner && owner.Module == _ctx.SystemModule)
                {
                    var rows = IntrinsicKey(table) switch
                    {
                        "TypeInfo.AssemblyAttributeRows" or "TypeInfo.AssemblyAttributeFactoryRows" => AssemblyAttributeRowsNode.Factories,
                        "TypeInfo.AssemblyAttributeDataRows" => AssemblyAttributeRowsNode.Metadata,
                        _ => null,
                    };
                    if (rows != null && seen.Add(rows)) r.Add((rows, "an assembly attribute table lookup"));
                    if (IntrinsicKey(table) == "TypeInfo.AssemblyAttributeFactoryRows" &&
                        seen.Add(AssemblyAttributeInstantiationNode.Instance))
                        r.Add((AssemblyAttributeInstantiationNode.Instance, "runtime code instantiates assembly attributes"));
                }
                if (attributeFactoryCaller && n.Op == Il2Native.IL.Ir.Opc.Call &&
                    n.X is MethodDesc invoke && IntrinsicKey(invoke) == "TypeInfo.Invoke" &&
                    seen.Add(AttributeInstantiationNode.Instance))
                    r.Add((AttributeInstantiationNode.Instance, "runtime code invokes an attribute factory"));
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
    LoweredProgram CompileDataflow(MethodDesc? entry)
    {
        var sw = Stopwatch.StartNew();
        // (the engine's imports are a compiler of their own: what they record into its facts is the engine's, not lowering's)
        var x = new IlCompiler(_ctx, _attempt) { StackSize = StackSize, LiveCounter = LiveCounterRoot, Lenient = Lenient, _round = 0, FinalRound = false };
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
        using var ownedScanCache = ImportCache.On && x.Facts.Cache == null && Facts.Cache == null ? new ImportCache(_attempt.Substitutions.FeatureKey, _attempt.Substitutions.IntrinsicInputs) : null;
        if (ImportCache.On && x.Facts.Cache == null) x.Facts.Cache = Facts.Cache ?? ownedScanCache;
        if (ownedScanCache != null) x.ConfigureImportCache(ownedScanCache);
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
            var rf = new ReflectionSource(h, h.TypeSystem) { DeclareUnresolvedQuery = x.DeclareUnresolvedLiteralQuery };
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
        // scratch-early-group-roots: diagnostic experiment only.
        if (Environment.GetEnvironmentVariable("IL2NATIVE_SCRATCH_EARLY_GROUP_ROOTS") == "1")
        {
            e.Root(new KeyNode(PlanGroups), "diagnostic eager group family");
            e.Root(new KeyNode(PlanParts), "diagnostic eager part family");
        }
        var r = e.Run();
        foreach (var obj in r.Nodes)
        {
            if (obj is not MethodNode { Method: var method } || method.OwningType is not MetadataType owner ||
                (owner.GetName(), method.GetName()) is not (
                    ("DebugInfoExpression", "get_Document") or ("SwitchExpression", "get_Cases") or
                    ("LoopExpression", "get_ContinueLabel" or "get_BreakLabel") or
                    ("LightCompiler", "CompileListInit" or "CompileMemberInit" or "DefineLabel" or "EnsureLabel" or "ReferenceLabel")))
                continue;
            Val a0 = r.Value(new Cell('a', method, 0)), a1 = r.Value(new Cell('a', method, 1)), ret = r.Value(new Cell('r', method));
            Console.Error.WriteLine($"initial receiver producer {method}: live {r.IsLive(obj)} this={a0.State}:{a0} arg1={a1.State}:{a1} result={ret.State}:{ret} made={r.Set(new Cell('c', owner)).Count} impls={r.Set(new Cell('i', method)).Count}");
        }
        int initialLiteralMemberEdges = r.IsLive(new KeyNode(LiteralMemberTargets)) ?
            r.LiveEdgesWithOrigins.Count(edge => edge.Item1 is LiteralMemberTypeNode && edge.Item2 is ReflectedNode) : 0;
        bool trace = Environment.GetEnvironmentVariable("IL2NATIVE_DATAFLOW_TRACE") == "1" || Environment.GetEnvironmentVariable("IL2NATIVE_IL_ROUNDS_TRACE") == "1";
        void Report(string what) => Console.Error.WriteLine($"dataflow: {what}: {CountOf<MethodNode>(r.Nodes)} methods ({CountOf<MethodNode>(r.LiveNodes)} live), {CountOf<ConstructedNode>(r.Nodes)} constructed types, {CountOf<SlotUseNode>(r.Nodes)} slots; {src.Imports} imports, {e.Redone} redone, {e.Batches} batches{(o.Check ? $", {e.ViolationsOf.Count} not monotone" : "")}; at {sw.ElapsedMilliseconds} ms");
        if (trace) Report("fixed point");
        // (lowering's imports go to a cache of their own, which reads the engine's: the engine never takes one of lowering's)
        using var lowerCache = x.Facts.Cache is { } engineCache ? new ImportCache(engineCache) { HasPlugins = engineCache.HasPlugins, PluginConfig = engineCache.PluginConfig } : null;
        int earlierPrimaryMisses = 0;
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
            var c = FreshRound(1 + resume, true);
            c.Facts.Cache = lowerCache;
            c._flow = r;
            c.Facts.NoIdioms = x.Facts.NoIdioms;
            // (lowering's own imports and fact reads see the final facts, read-only, Top read as Bottom)
            if (c.Facts.PreinitStatic != null)
                c.Facts.PreinitStatic = x.PreMgr.FreezeStaticValues().Read;
            c.Facts.Previous = RoundFacts.FromScanResult(r, c.Facts.PreinitStatic);
            c._scanReachInputs = new ScanReachInputs(r, x.FreezeLiteralNames(r));
            c._resumeLeft = resume - discCount < MaxResumes;
            c.Discovery = discovery;
            // (a discovery round's solve is light (no site tokens, groups, freeze or signatures) once a full solve found every plan key
            // marked: the plan keys' resume stays where the full rounds have it)
            c.LightSolve = discovery && keysSettled;
            // A legacy resume can change live guards without adding a node.
            // Carry every declared method's source uses, then select live warnings.
            var diagnosticInputs = RequiresWarnings.Prepare(r.NodesOf<MethodNode>().Select(n => n.Method),
                m => m != _ctx.SystemModule && !IsFrameworkName(m.Assembly.GetName().Name ?? ""), _attempt.Sources);
            var before = RoundFacts.Current;
            RoundFacts.Current = new FinalView(r);
            bool published = false;
            try
            {
                c.ReachPhase(entry);
                c.SolvePhase();
                // (the helpers the solve's plan picks are roots of the same engine, which resumes; the solve runs again only when
                // the marked set changed, 2.5)
                var keys = new List<DepNode>();
                foreach (var k in c.PlanKeys())
                {
                    if (r.IsMarked(k)) continue;
                    if (!DataflowNoNeeds && r.Set(FamilyDeclarations(k.Key)).Count == 0)
                        throw new InvalidOperationException($"The memory solution selected {k.Key}, but scan declared no runtime alternatives for it.");
                    keys.Add(k);
                }
                // (the scanner's rules over the solved program's facts (ScanRoots): what lowering's round steps will ask for, roots of the same
                // resume as the plan's keys, before anything is lowered)
                var scanRoots = c.LightSolve || resume - discCount >= MaxResumes ? [] : c.ScanRoots(r);
                if (!c.LightSolve) keysSettled = keys.Count == 0;
                if (!c.LightSolve && keys.Count + scanRoots.Count > 0 && resume - discCount < MaxResumes)
                {
                    var planBefore = trace && keys.Count > 0 ? r : null;
                    int marked = e.NodeCount;
                    foreach (var k in keys) e.Root(k, "the memory plan");
                    foreach (var (sn, why) in scanRoots) e.Root(sn, why);
                    r = e.Run();
                    if (planBefore != null)
                    {
                        var planAddedNodes = r.LiveNodes.Where(n => !planBefore.IsLive(n)).ToHashSet();
                        foreach (var group in planAddedNodes.GroupBy(n => n.GetType().Name).OrderBy(g => g.Key))
                            Console.Error.WriteLine($"plan new kind: {group.Key} {group.Count()}");
                        foreach (var (from, to, reason, origin) in r.LiveEdgesWithOrigins)
                            if (planAddedNodes.Contains(to))
                                Console.Error.WriteLine($"plan new edge: {to} <- {from}, {origin}, {reason}");
                    }
                    if (trace)
                    {
                        Report($"resume {resume + 1} (plan: {string.Join(", ", keys)}; scanner: {scanRoots.Count} nodes)");
                        foreach (var group in scanRoots.GroupBy(root => root.Item2).OrderBy(group => group.Key, StringComparer.Ordinal))
                            Console.Error.WriteLine($"dataflow:   scan reentry declaration: {group.Count()} {group.Key}");
                    }
                    // (a resume for the scanner's roots alone lowers nothing: it does not count against MaxResumes, up to three of them)
                    if (e.NodeCount != marked && keys.Count == 0 && scanResumes < 3) { scanResumes++; discCount++; }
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
                var lowered = c.SealLowProgram();
                DataflowResumes = resume - discCount;
                ScanReentriesInAttempt = e.Resumes;
                InitialScanLiteralMemberEdges = initialLiteralMemberEdges;
                ReportMisses(c, entry, earlierPrimaryMisses);
                c.ReportRequiresWarnings(diagnosticInputs, r);
                Diagnostics.AddRange(c.Diagnostics);
                FinalTypes = c.FinalTypeMap(); FinalEscape = c._escape;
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
                published = true;
                return lowered;
            }
            finally
            {
                RoundFacts.Current = before;
                if (!published)
                {
                    // Retain the audit count, not a compiler, solution or live
                    // scan projection from an abandoned legacy round.
                    foreach (var m in c.FlowMisses) if (m.Primary) earlierPrimaryMisses++;
                    c._solver = null;
                    c.Solution = null;
                    c._flow = null;
                    c._scanReachInputs = null;
                    c.Facts.Previous = null;
                }
            }
        }
    }

    /// <summary>The engine's resumes after the memory solve.</summary>
    /// (5: with the console text rule, object[] is cycle-capable in reflection-heavy programs, and their preinit refusals come in waves:
    /// f503 took plan, refused+boxes, boxes, refused again (63 types), then needed a last one for its late imports)
    const int MaxResumes = 5;
    static readonly bool s_noDiscoveryRounds = Environment.GetEnvironmentVariable("IL2NATIVE_DISCOVERY_ROUNDS") != "1";
    /// <summary>Whether the lowering after one that constructed <paramref name="made"/> types outside the fixed point is a discovery
    /// round: after a discovery round, while it still finds any; after a full one, when it found many (a program that reflection
    /// makes types for: f449 857); a few (f110's 6) the next full lowering seldom adds to.
    /// IL2NATIVE_DISCOVERY_AFTER=n: after a full one that found n or more (default 50; the tests' 1).</summary>
    /// <summary>The scanner's rules over whole-program facts (2.4, lowering once): the nodes lowering's round steps will ask for that the fixed
    /// point has not marked, from the facts ReachPhase made of it. The made-types runtime: once shared code can serve instances made at run
    /// time (CanonActive), RequestDynTypes and UnivArrayConstructed's DynTypes entry points and template arrays (37 of 102 programs in f1 asked
    /// for them after the reach). IL2NATIVE_NO_SCAN_DYNTYPES=1: not.</summary>
    internal List<(DepNode, string)> ScanRoots(Result r)
    {
        var roots = new List<(DepNode, string)>();
        void Add(DepNode n, string why) { if (!r.IsMarked(n)) roots.Add((n, why)); }
        // (the reflection facts as lowering's request loop reads them, from the solved type sets: MakeGenericType's definitions)
        List<MemberQuery>? queries = null;
        if (!ArrayTypeNameFacts.ScanDynamicTypesDisabled && Solution != null) { if (!s_noPremerge) PremergeFlags(); queries = ResolveMemberQueries(); }
        // The legacy query reconciliation still needs the lowered flow's types;
        // literal member dependencies are declared by Scan, not this resumption.
        FlowSolver? scanFlow = null;
        List<MemberQuery>? scanQueries = null;
        if (!s_noScanQueries && queries != null && _solver != null)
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
        if (Environment.GetEnvironmentVariable("IL2NATIVE_SCAN_TRACE") == "1") Console.Error.WriteLine($"scan: canon {CanonActive} enabled {Il2Native.IL.Types.IlContext.CanonEnabled} opendefs {Facts.Flow.OpenDefs.Count} unknown {Facts.Flow.OpenUnknownDef} methods {Facts.Flow.OpenMethodDefs.Count} made arrays {MadeArraysWanted()} makes solution {Solution != null}");
        if (!ArrayTypeNameFacts.ScanDynamicTypesDisabled && CanonActive)
        {
            foreach (var name in s_dynTypesHelpers) if (HelperMethod("Il2Native.Runtime", "DynTypes", name) is { } hm) Add(new RuntimeHelperNode(hm), "scanner: made types' runtime");
            Add(new ConstructedNode(_ctx.CanonType.MakeArrayType()), "scanner: made arrays' template");
            // The generic class/array runtime alone cannot produce pointer vectors.
            // Its pointer representation is selected only by an actual PointerOf
            // intrinsic (RuntimeType.MakePointerType, including the runtime name parser).
            if (HelperMethod("Il2Native.Runtime", "TypeInfo", "PointerOf") is { } pointerOf &&
                (r.IsMarked(new MethodNode(pointerOf)) || r.IsMarked(new RuntimeHelperNode(pointerOf))))
                Add(new ConstructedNode(_ctx.CanonType.MakePointerType().MakeArrayType()), "scanner: made pointer vectors' template");
        }
        // (the marked instance methods no receiver reached, which the engine did not import but lowering lowers (their facts' Top read as
        // Bottom): their receiver unknown, so the engine reaches what their bodies call. IL2NATIVE_NO_SCAN_RECEIVERS=1: lowering asks for it)
        if (!s_noScanReceivers)
            foreach (var n in r.LiveNodes)
                if (n is MethodNode { Method: var rm } && !rm.Signature.IsStatic && !rm.IsAbstract && !LoweredInline(rm) && r.Value(new Cell('a', rm, 0)).State == Val.S.Top && !NeverMade(rm))
                    roots.Add((new ReceiverUnknownNode(rm), "scanner: lowered with no receiver"));
        // (an array creator over an element the flow does not follow, with universal code: the universal array, UniversalArrays.cs UnivArraysForCreators)
        if (!ArrayTypeNameFacts.ScanDynamicTypesDisabled && Facts.ArrayElementUnknown && !s_noUnivArrays && Il2Native.IL.Types.IlContext.UniversalActive)
            Add(new ConstructedNode(_ctx.UniversalCanonType.MakeArrayType()), "scanner: the universal array");
        return roots;
    }

    static bool DiscoverAfter(bool discovery, int made) => discovery ? made > 0 : made >= s_discoverAfter;
    static readonly int s_discoverAfter = int.TryParse(Environment.GetEnvironmentVariable("IL2NATIVE_DISCOVERY_AFTER"), out int da) && da > 0 ? da : 50;
    static readonly bool s_noMergedResumes = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MERGED_RESUMES") == "1";
    static readonly bool s_noScanReceivers = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_RECEIVERS") == "1";
    static readonly bool s_noScanQueries = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_QUERIES") == "1";
    static readonly bool s_noScanLiterals = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_LITERALS") == "1";

    static readonly string[] s_dynTypesHelpers = ["Entry", "Forward", "IsInstance", "Unsupported", "StaticBase", "EnsureStatics", "LookupOn", "ArrayStore", "NewDynArray", "CloneArray", "ArrayFor"];
    static readonly string[] s_univArrayHelpers = ["UnivTypeElemSizeImpl", "UnivRetainContents", "UnivRankCode", "UnivNoteImpl", "UnivExactId", "UnivElemSize", "UnivDestroy", "UnivCounted", "UnivCopy", "UnivClear", "UnivAssign", "UnivArenaVisit", "UnivArenaIsSlot", "UnivArenaClear"];
    static readonly bool s_noHelperMissResume = Environment.GetEnvironmentVariable("IL2NATIVE_NO_HELPER_MISS_RESUME") == "1";

    /// <summary>Lowering's requests outside the fixed point (2.4): a hard error under IL2NATIVE_DATAFLOW_CHECK=1, listed with
    /// =log; counted on stderr and in IL2NATIVE_DATAFLOW_REQUIRE_LOG (one line per compile).</summary>
    void ReportMisses(IlCompiler c, MethodDesc? entry, int earlierPrimaryMisses)
    {
        var all = c.FlowMisses;
        var misses = new List<(DepNode Node, MethodDesc? By, string What, bool Primary)>();
        foreach (var m in all) if (m.Primary) misses.Add(m);
        var shown = new List<string>(misses.Count);
        foreach (var m in misses) shown.Add((m.Node + " <- " + (m.By?.ToString() ?? "") + " " + m.What).Replace('\t', ' ').Replace('\n', ' '));
        var listed = new List<string>(misses.Count);
        foreach (var m in misses) listed.Add($"  {m.Node} <- {(m.By != null ? m.By + " " : "")}{m.What}");
        DataflowMisses = all.Count; DataflowPrimaryMisses = misses.Count; DataflowRequests = earlierPrimaryMisses + misses.Count; DataflowTraps = c.DataflowTraps;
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

