#nullable enable
using System.Collections.Generic;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// The request pass (docs/MIDDLE-END-PLAN.md ME-A.1): lowering's generators as sources of the engine.
//
// A generator (RequestMemberRecords, RequestArrayTypes, RequestActivation, ...) decides what else the program needs from
// lowering's state: the types constructed, the types with records, the tables and records the code reads, the methods
// lowered, the slots dispatched, the summaries merged. Every one of those is a set of the fixed point. So before the
// solve, a compiler that lowers no body takes that state from the engine's result (Seed) and runs the same generators
// (one rule, not a copy in the scan). What they ask for that the fixed point has not marked is rooted, the engine
// resumes, and the pass runs again on the new result, until it asks for nothing: the generators' fixed point is the
// engine's own. The scan's steps that read the fixed point whole (Dependencies.cs ScanSteps) run in the same pass. The solve and
// lowering then run once, and lowering's generators ask only for what is marked.
//
// The pass's compiler is thrown away: the code its generators emit (thunks, factories) is made again by lowering, from
// the solved program.
public sealed partial class IlCompiler
{
    /// <summary>This compiler runs the request pass: it lowers no body, and a request is a node the engine is asked for.</summary>
    bool _requesting;

    const string IntrinsicPrefix = "intrinsic: ";

    /// <summary>Lowering's state that follows from the fixed point, before any generator runs: the summaries merged, the intrinsics'
    /// tables and flags, the type objects, the types with records, the constructed types, the methods and the dispatched slots.</summary>
    void Seed(Result r)
    {
        _compiling = null;
        var live = new List<DepNode>();
        foreach (var n in r.LiveNodes) live.Add(n);
        foreach (var n in live)
            if (n is MethodNode { Method: var m } && r.Summary(m) is { } s) Facts.Merge(s);
        foreach (var n in live)
            if (n is KeyNode { Key: var k } && k.StartsWith(IntrinsicPrefix, System.StringComparison.Ordinal)) SeedIntrinsic(k[IntrinsicPrefix.Length..]);
        foreach (var t in new List<TypeDesc>(Facts.TypeObjects)) NoteTypeOf(t);
        // (a record lowering makes reflectable as it lowers: one some code or generator asks for. The records of the constructed types and
        // what their tables lead to are ReflectableClosure's, which lowering computes after its generators (CloseTypeIds): seeded, they give
        // ids to every interface of every constructed type, and the generators that read the ids (the arrays of collection interfaces'
        // elements, RequestArrayTypes) ask for far more than lowering does (f174: KeyValuePair<nint, Dir>[], then date formatting))
        var asked = new HashSet<DepNode>();
        foreach (var (_, to, why) in r.LiveEdges)
            if (to is GeneratedNode { Kind: GenKind.ReflectionRecord } && !IsClosureRecord(why)) asked.Add(to);
        foreach (var n in live)
            switch (n)
            {
                case ConstructedNode { Type: var t }: Constructed(t); break;
                case GeneratedNode { Kind: GenKind.ReflectionRecord, Key: TypeDesc t } when asked.Contains(n): Reflectable(t); break;
                // (a type test a marked body makes: the id lowering's rt.isinst gives the type, f155's MethodBase[] cast in DefaultBinder that
                // RequestArrayTypes makes the array of)
                case GeneratedNode { Kind: GenKind.TypeTest, Key: TypeDesc t }: NoteTypeTest(t); break;
                // (Activator's switch is made: what lowering RuntimeType's CreateInstanceOfT, CreateInstanceMono or CallDefaultStructConstructor
                // leaves, Activation.cs TryActivation; RequestActivation reads it)
                case ActivationNode: NoteActivation(); break;
                case MethodNode { Method: var m }: SeedFunction(m); break;
                case SlotUseNode { Slot: var slot }: SeedStub(slot); break;
                case GvmUseNode { Slot: var def, Inst: var inst }: SeedStub(_ctx.GetInstantiatedMethod(def, inst)); break;
            }
    }

    /// <summary>A marked method is one lowering has a function for (the generators read the set, _functions): declared, never compiled.</summary>
    void SeedFunction(MethodDesc m)
    {
        if (_functions.ContainsKey(m) || m is ArrayMethod) return;
        if (m.IsGenericMethodDefinition || m.OwningType.IsGenericDefinition) return;
        _functions[m] = Module.AddFunction(m.ToString(), Sig(m));
    }

    void SeedStub(MethodDesc slot)
    {
        if (_stubs.ContainsKey(slot)) return;
        _stubs[slot] = Module.AddFunction("dispatch " + slot, Sig(slot));
    }

    /// <summary>The state lowering an intrinsic's call leaves (TryIntrinsic, TryTypeInfo): the table by type id it reads, the records it
    /// asks for. The generators read these; the engine has them as the intrinsic's node (Dependencies.cs IntrinsicNode).</summary>
    void SeedIntrinsic(string key)
    {
        if (key.StartsWith("TypeInfo.", System.StringComparison.Ordinal))
        {
            var name = key[9..];
            if (name == "MdArrays") _ = MdArraysTable;
            else if (TypeInfoTable(name) is { } kind) TypeTable(kind);
        }
        switch (key)
        {
            case "InternPool.Literals": _internWanted = true; break;
            case "TypeInfo.AssemblyNames": _assembliesWanted = true; break;
            case "TypeInfo.ManifestResources": _assembliesWanted = true; _resourcesWanted = true; break;
            case "TypeInfo.FieldPlans": _fieldPlansWanted = true; break;
            case "TypeInfo.Instances": _ = InstancesTable; break;
            case "TypeInfo.AttributeData": _ = AttributeDataTable; break;
            case "TypeInfo.NameTable": _ = NameTableBlob; break;
            case "TypeInfo.ProgramTypes": _ = ProgramTypesBlob; break;
            case "TypeInfo.MemberTokens": _ = MemberTokensBlob; break;
            case "Rt.DelegateMethodEntry": _delegateMethodUsed = true; break;
            case "Rt.ObjectArrayDelegate": _objectArrayUsed = true; break;
            case "Rt.DelegateArity": case "Rt.DynamicInvokeRaw": case "Rt.DynamicArguments": _dynamicUsed = true; break;
            case "Il2NativeArrays.BoxesElements": _boxesElements = true; break;
        }
    }

    /// <summary>The generators run over the fixed point's state, lowering nothing: what they ask for that the fixed point has not
    /// marked, as the nodes the engine resumes from, in the order asked. Empty: the generators' needs are in the fixed point.</summary>
    internal List<(DepNode Node, string Why)> RequestPass(MethodDesc? entry, Result r)
    {
        _requesting = true;
        _entryMethod = entry;
        _programModule = entry?.OwningType is MetadataType emt ? emt.Module as EcmaModule : ProgramModule;
        Seed(r);
        // (each generator reads what the ones before it made: to their own fixed point over this result. What a new method's body
        // or a new type's dispatch adds is the engine's, on the next result)
        for (int i = 0; i < 64; i++)
        {
            _compiling = null;
            bool any = RequestFinalizers();
            any |= RequestActivation();
            any |= RequestDynTypes();
            any |= RequestDynamicCastables();
            any |= RequestBoxedElements();
            any |= RequestArrayTypes();
            any |= RequestAttributeData();
            any |= RequestAssemblyRecords();
            any |= RequestDelegateThunks();
            any |= RequestProgramTypes();
            any |= RequestMemberTokens();
            any |= RequestTypeAttributes();
            any |= RequestMarshalRecords();
            any |= RequestMemberRecords();
            any |= RequestBoxesFromIds();
            any |= RequestSharedDispatch();
            if (!any) break;
        }
        var asks = new List<(DepNode, string)>();
        var seen = new HashSet<DepNode>();
        void Ask(DepNode n, string why) { if (!r.IsMarked(n) && seen.Add(n)) asks.Add((n, why)); }
        foreach (var (n, _, what, _) in FlowMisses)
            // (a method the generated code calls is called with arguments of its own: a helper's node, every argument unknown)
            Ask(n is MethodNode { Method: var m } ? new RuntimeHelperNode(m) : n, "generated: " + what);
        foreach (var (n, _, what) in SoftMisses) Ask(n, "generated: " + what);
        // (the scan's steps that read the fixed point whole, Dependencies.cs ScanSteps: before the solve, never after it)
        foreach (var (n, why) in ScanSteps(r)) Ask(n, why);
        return asks;
    }

    /// <summary>ResolveDispatch's cases that the engine's slots do not make (IlCompiler.cs): the templates that serve a used slot of an
    /// instance over reference arguments (TemplateDispatch) and the universal templates' implementations (RequestUniversalCases), over the
    /// seeded slots and templates. The exact implementations over the constructed types are the engine's own (SlotUseNode).</summary>
    bool RequestSharedDispatch()
    {
        bool any = false;
        foreach (var slot in new List<MethodDesc>(_stubs.Keys))
        {
            foreach (var (tmpl, cslot, _) in TemplateDispatch(slot))
                if (Implementation(tmpl, cslot) is { } timpl && !_functions.ContainsKey(timpl)) { FunctionFor(timpl); any = true; }
            RequestUniversalCasesHook(slot, ref any);
        }
        return any;
    }

    /// <summary>The box-from-id step as a request (Runtime2.cs BoxFromIdRound, which is lowering's): once a site that makes an object of a
    /// type given as a type object is marked, each boxable value type of the reflectable closure is constructed.</summary>
    bool RequestBoxesFromIds()
    {
        bool site = false;
        foreach (var m in _functions.Keys) if (Il2Native.IL.Memory.Solver.IsBoxFromIdSite(m)) { site = true; break; }
        if (!site) return false;
        var missing = new List<TypeDesc>();
        foreach (var t in ReflectableClosure(commit: false))
            if (Il2Native.IL.Memory.Solver.IsBoxableFromId(t) && !_constructed.Contains(t) && Il2Native.IL.Memory.Solver.BoxFromIdSeedable(t)) missing.Add(t);
        missing.Sort((a, b) => string.CompareOrdinal(Il2Native.IL.Memory.StableKey.Of(a), Il2Native.IL.Memory.StableKey.Of(b)));
        foreach (var t in missing) Constructed(t);
        return missing.Count > 0;
    }
}
