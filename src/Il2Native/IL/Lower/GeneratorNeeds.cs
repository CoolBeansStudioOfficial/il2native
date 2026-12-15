#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Metadata;
using Il2Native.IL.Reach;
using Il2Native.IL.Reach.Dataflow;
using Il2Native.IL.Types;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

namespace Il2Native.IL.Lower;

// Lowering's generators as rules of the engine's nodes (docs/MIDDLE-END-PLAN.md ME-A.4), after NativeAOT's dependency graph (ILCompiler's
// DependencyNodeCore: a node's static dependencies, its conditional ones (CombinedDependencyListEntry: the target once another node is
// marked too), and what a node adds to a set another node reads; MIT, (c) .NET Foundation and Contributors). il2native's code.
//
// A generator (RequestArrayTypes, RequestMarshalRecords, RequestDelegateThunks, ...) decided from lowering's own state what else the
// program needs. Each decision is a rule here, run as its node is processed, and keyed by what it needs:
// - a fact a body's import gives (a DynamicMethod's types, an array creator's element, a marshalling call's type, an attribute query) is
//   a node of its own, marked by the import (GeneratorFacet);
// - a table lowering makes once a body calls an intrinsic is the intrinsic's node (IntrinsicNode), the condition of what the table needs;
// - a rule over the types the program has (constructed, with records, tested) is each type's own node's, woken by that type alone; a
//   rule that reads a set reads it keyed (the types constructed under a base, Cell('c', base); a type's constructed vectors, SzArraysOf),
//   never the set of every type, so its node is processed again only for the additions it needs.
// Lowering reads the nodes the fixed point has (Result.IsLive) where it decided from its own state before: the generator and the rule
// decide by one function each, named where it is shared. What reads the fixed point whole is not here: Dependencies.cs FixedPointSteps.

/// <summary>The key of a set cell of the vectors constructed of an element type (the box-from-id closure's array_of relation).</summary>
sealed record SzArraysOf(TypeDesc Element) { public override string ToString() => "vectors of " + Element; }

/// <summary>The key of a set cell of the (constructed type, exact supertype) pairs whose supertype has the canonical form Canon: the receivers
/// of a slot of a canonical interface or base that shared code calls (CanonicalSpecs.cs TemplateDispatch's first case).</summary>
sealed record CanonSupertypes(TypeDesc Canon) { public override string ToString() => "constructed under the canonical form " + Canon; }

public sealed partial class IlCompiler
{
    // (the keys of the generators' conditions: each a node a rule marks once what it stands for holds)
    internal const string CanonKey = "canon: active";
    const string DynamicCastsKey = "dynamic casts: a constructed type implements IDynamicInterfaceCastable";
    internal const string AssemblyRecordsKey = "assembly records: read";
    const string AttributeTargetAnyKey = "attribute query: a target not followed";
    const string AttributeTypeAnyKey = "attribute query: a type not followed";
    const string ArraysAnyAttributeKey = "arrays: of every attribute type";
    const string ArrayElementUnknownKey = "arrays: an element not followed";
    const string ArraysUnknownKey = "arrays: of the elements a Type from elsewhere can be";
    const string MarshalUnknownKey = "marshalling: a type not followed";
    const string MarshalAnyKey = "marshalling: every candidate";
    const string BoxFromIdSiteKey = "box from id: a site";
    const string ProgramTypesIntrinsic = "TypeInfo.ProgramTypes", MemberTokensIntrinsic = "TypeInfo.MemberTokens", ArrayOfIntrinsic = "TypeInfo.ArrayOf",
        MarshalingIntrinsic = "TypeInfo.Marshaling", AttributeDataIntrinsic = "TypeInfo.AttributeData", ObjectArrayIntrinsic = "Rt.ObjectArrayDelegate";
    static readonly string[] s_dynamicInvokeIntrinsics = ["Rt.DelegateArity", "Rt.DynamicInvokeRaw", "Rt.DynamicArguments"];
    static readonly string[] s_dynamicCastHelpers = ["IsImplemented", "ThrowInvalidCast", "GetImplementation", "ThrowEntryPointNotFound", "StoreFits"];

    /// <summary>Shared code can serve instances made at run time (CanonActive): the node lowering reads it from.</summary>
    internal static KeyNode CanonNode => new(CanonKey);
    static DepNode Gen(GenKind k, object key) => new GeneratedNode(k, key);


    /// <summary>The import's facts a generator reads, each a node of its own (the rules below): (condition or null, node, why), which the
    /// facet (ShapeFacet) unions over every import of the method, so that a later import under weaker facts takes none away.</summary>
    internal List<(DepNode? Condition, DepNode Node, string Why)> GeneratorFacet(Il2Native.IL.Memory.MethodSummary s)
    {
        var r = new List<(DepNode?, DepNode, string)>();
        void Static(DepNode n, string why) => r.Add((null, n, why));
        // (RequestBoxedElements, RequestArrayTypes: the types a DynamicMethod's IL names)
        foreach (var t in s.EmitTypes) Static(Gen(GenKind.EmitType, t), "a DynamicMethod's type");
        // (RequestArrayTypes: the elements an array creator names)
        foreach (var t in s.ArrayElementTypes) Static(Gen(GenKind.ArrayElement, t), "an array creator's element");
        if (s.ArrayElementUnknown) Static(new KeyNode(ArrayElementUnknownKey), "an array creator's element not followed");
        // (RequestTypeAttributes: a query asks of a type and of its bases; RequestArrayTypes: its result is an array of the type asked for)
        foreach (var q in s.AttributeQueryTargets) for (var b = q; b != null; b = b.BaseType) Static(Gen(GenKind.AttributeTarget, b), "an attribute query's target");
        if (s.AttributeQueryUnknownTarget) Static(new KeyNode(AttributeTargetAnyKey), "an attribute query's target not followed");
        foreach (var q in s.AttributeQueryTypes) Static(Gen(GenKind.AttributeQueryType, q), "an attribute query's type");
        if (s.AttributeQueryUnknownType) Static(new KeyNode(AttributeTypeAnyKey), "an attribute query's type not followed");
        // (RequestMarshalRecords: the types the marshalling calls name)
        foreach (var t in s.MarshalTargets) Static(Gen(GenKind.MarshalTarget, t), "a marshalling call's type");
        if (s.MarshalUnknown) Static(new KeyNode(MarshalUnknownKey), "a marshalling call's type not followed");
        // (Delegate.Method: the methods of the delegates the body makes, listed once GetMethodImpl is reached, DelegateMethodQueriesOf)
        if (HelperMethod("System", "Delegate", "GetMethodImpl") is { } gmi)
            foreach (var d in s.Delegates) r.Add((new MethodNode(gmi), Gen(GenKind.DelegateMethod, d.Target), "a delegate's method"));
        return r;
    }

    /// <summary>The generators' rules of a node (LoweringNeeds calls it for the node kinds LoweringNeedsSource handles).</summary>
    internal void GeneratorNeeds(DepNode n, IFactView facts, IDepSink sink)
    {
        switch (n)
        {
            case RootNode: KeptTypeNeeds(sink); break;
            case ConstructedNode { Type: var t }: ConstructedGeneratorNeeds(t, sink); TypeWithIdNeeds(t, sink); break;
            case GeneratedNode { Kind: GenKind.ReflectionRecord, Key: TypeDesc t }:
                TypeWithIdNeeds(t, sink); RecordAttributeNeeds(t, sink);
                // (a type with a record is reflectable (LowerJobs.cs PreMake): a box from a type id can make it (Runtime2.cs CheckBoxesFromIds))
                sink.Conditional(new KeyNode(BoxFromIdSiteKey), Gen(GenKind.BoxFromIdClosure, t), "a box from a type id: a reflectable type");
                break;
            case GeneratedNode { Kind: GenKind.TypeTest, Key: TypeDesc t }:
                TypeWithIdNeeds(t, sink);
                // (RequestDynamicCastables: an interface a test or a cast names has its id and name once a dynamic cast can ask of it)
                if (t.IsInterface) sink.Conditional(new KeyNode(DynamicCastsKey), RecordNode(t), "a dynamic cast's interface");
                // (NoteTypeTest: under shared code, an exact generic instance a test names is reflectable)
                if (TestedTypeReflectable(t)) sink.Conditional(CanonNode, RecordNode(t), "a generic instance a test names, under shared code");
                break;
            case GeneratedNode { Kind: GenKind.TypeObject, Key: TypeDesc t }: TypeObjectNeeds(t, facts, sink); break;
            case GeneratedNode { Kind: var k, Key: var key }: GeneratedNeeds(k, key, facts, sink); break;
            case AttributeNode a: AttributeNeeds(a, sink); break;
            case SlotUseNode { Slot: var slot }: SlotNeeds(slot, facts, sink); break;
            case GvmUseNode { Slot: var def, Inst: var inst }: SlotNeeds(_ctx.GetInstantiatedMethod(def, inst), facts, sink); break;
            case KeyNode { Key: var key }: KeyNeeds(key, sink); break;
            // (on several threads at once: the engine processes a batch's methods on every core, Engine.RunBatch. The lazy tables the rules
            // read (TokenMembersOf, CreatorSites, ArrayCreators, the Enumerable type, PdbOf) are each a function of its key, safe to fill
            // from any thread; before ME-R4.20 one lock over the rules, every method's processing in turn: f449's most contended lock)
            case MethodNode { Method: var m }: MethodGeneratorNeeds(m, sink); break;
        }
    }

    // ------------------------------------------------------------------ the types

    /// <summary>t in the box-from-id closure, once a box-from-id site is loaded.</summary>
    void BoxFromIdClosureOf(TypeDesc t, string why, IDepSink sink)
    {
        if (t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return;
        sink.Conditional(new KeyNode(BoxFromIdSiteKey), Gen(GenKind.BoxFromIdClosure, t), why);
    }

    /// <summary>The key of the set of the live implementation interfaces (GenKind.DynamicImplementation), which a generic slot's rule reads.</summary>
    const string DynamicImplementations = "dynamic casts: the implementation interfaces";

    /// <summary>The rules of a type the program constructs.</summary>
    void ConstructedGeneratorNeeds(TypeDesc t, IDepSink sink)
    {
        // (RequestDynamicCastables: once a constructed type implements IDynamicInterfaceCastable)
        if (t.IsIDynamicInterfaceCastable) sink.Static(new KeyNode(DynamicCastsKey), "a type a dynamic cast can ask");
        // (RequestDelegateThunks: a constructed delegate type's dynamic thunks, once DynamicInvoke is reached)
        if (ThunkableDelegate(t, byRef: false))
            foreach (var key in s_dynamicInvokeIntrinsics) sink.Conditional(IntrinsicNode(key), Gen(GenKind.DynamicThunk, t), "a delegate type's dynamic thunks");
        // (the box-from-id closure starts from the constructed types and the type objects (Memory/BoxesFromIds.cs BoxFromIdTypesOf); its
        // array_of relation is the vectors constructed of a type, a set keyed by the element)
        sink.Conditional(new KeyNode(BoxFromIdSiteKey), Gen(GenKind.BoxFromIdClosure, t), "a box from a type id");
        if (t is ArrayType { IsSzArray: true } sz) sink.Add(new Cell('x', new SzArraysOf(sz.ElementType)), sz);
        // (RequestDynTypes: a template constructed is a definition with shared code, once shared code serves made instances)
        if (IlContext.IsCanonTemplate(t) || IlContext.IsUniversalTemplate(t)) sink.Conditional(CanonNode, Gen(GenKind.TemplateDefinition, t), "a template");
        // (and an instance of a definition with a template: its static constructor, which the generated parts call (RequestDynTypes))
        else if (t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } gi && !gi.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
            && !gi.IsCanonicalSubtype(CanonicalFormKind.Any))
        {
            if (gi.GetStaticConstructor() is { } sc) sink.Conditional(Gen(GenKind.TemplateDefinition, gi.GetTypeDefinition()), new MethodNode(sc), "an instance of a definition with a template");
            sink.Conditional(Gen(GenKind.TemplateDefinition, gi.GetTypeDefinition()), RecordNode(gi), "an instance of a definition with a template");
        }
        // (TemplateDispatch's first case: the receivers a slot of a canonical supertype can have, keyed by that canonical form)
        if (!t.IsCanonicalSubtype(CanonicalFormKind.Any) && !t.IsInterface && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))
            foreach (var b in ExactSupertypesOf(t))
                if (b is InstantiatedType bi && bi.ConvertToCanonForm(CanonicalFormKind.Specific) is InstantiatedType cb && cb != bi)
                    sink.Add(new Cell('x', new CanonSupertypes(cb)), (t, (TypeDesc)bi));
    }

    static readonly string[] s_univTemplateHelpers = ["ReleaseFields", "InstanceSize", "RetainFields", "StaticAddress", "DescOf", "FieldAddress", "CtxLayout", "ArenaVisitFields", "ArenaIsSlotField", "ArenaClearFields",
        // (universal code's Generics.New: the instance over T's exact type, UniversalLowering.cs UniversalGenericsNew)
        "MadeInstanceFor"];

    /// <summary>A universal template that joins the program (UniversalLowering.cs NoteUniversalTemplate, at its type id; its code's lowering):
    /// the layout run time its objects, statics, fields and arenas call (DynLayout), its object constructed, its records, and the universal array
    /// (RequestUnivArray). One set for every such template: what one of them asks, any can.</summary>
    void UniversalTemplateNeeds(TypeDesc t, IDepSink sink)
    {
        if (t.GetTypeDefinition() is not MetadataType ud || !UniversalParametersOk(ud)) return;
        foreach (var n in s_univTemplateHelpers) Helper(sink, "Il2Native.Runtime", "DynLayout", n, "a universal template's run time");
        if (!t.IsValueType && !t.IsGenericDefinition) sink.Static(new ConstructedNode(t), "a universal template's objects");
        sink.Static(RecordNode(t), "a universal template"); sink.Static(RecordNode(ud), "a universal template's definition");
        sink.Static(RecordNode(_ctx.UniversalCanonType), "a universal template");
        sink.Static(UniversalArrayNode, "a universal template's made vectors");
    }

    /// <summary>The rules of a type lowering gives an id (lowering's _types: a constructed type, one with a record, one a test names).</summary>
    void TypeWithIdNeeds(TypeDesc t, IDepSink sink)
    {
        if (IlContext.IsUniversalTemplate(t) && !t.IsValueType) UniversalTemplateNeeds(t, sink);
        // (RequestArrayTypes: the elements a Type from elsewhere can be, once an array creator's element is not followed: the type argument of
        // a generic collection interface the program names, and the element of a vector of references it names)
        if (t is MetadataType mt && IsCollectionInterfaceInstance(mt)) sink.Conditional(new KeyNode(ArraysUnknownKey), Gen(GenKind.ArrayOf, mt.Instantiation[0]), "an element a Type from elsewhere can be");
        if (t is ArrayType { IsSzArray: true } a && !a.ElementType.IsValueType && !a.ElementType.IsPointer) sink.Conditional(new KeyNode(ArraysUnknownKey), Gen(GenKind.ArrayOf, a.ElementType), "an element a Type from elsewhere can be");
        // (RequestDelegateThunks: the object-array thunk of each delegate type with an id, once Rt.ObjectArrayDelegate is reached)
        if (ThunkableDelegate(t, byRef: true)) sink.Conditional(IntrinsicNode(ObjectArrayIntrinsic), Gen(GenKind.ObjectArrayThunk, t), "a delegate type's object-array thunk");
        // (RequestMarshalRecords: every candidate, once a marshalling call's type is not followed)
        if (IsMarshalCandidate(t)) sink.Conditional(new KeyNode(MarshalAnyKey), Gen(GenKind.MarshalRecord, t), "a marshalling candidate");
        // (RequestDynamicCastables: an interface a dynamic cast can answer with)
        if (IsDynamicImplementation(t)) sink.Conditional(new KeyNode(DynamicCastsKey), Gen(GenKind.DynamicImplementation, t), "a dynamic cast's implementation");
        // (RequestMemberRecords: an instance of a generic definition the project keeps (KeptTypes' definitions) keeps its members)
        if (t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } ki && !ki.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && KeptDefinition(ki))
            KeptNeeds(ki, "a kept definition's instance", sink);
        // (RequestDynTypes: a shared generic struct with an id (a test of it, its record) is reflectable, with its definition, once shared code
        // serves made instances: a made instance's record finds its template among them. Constructed, Instantiation.cs declares it.)
        if (IlContext.IsCanonStruct(t))
        {
            sink.Conditional(CanonNode, RecordNode(t), "a shared struct with an id");
            sink.Conditional(CanonNode, RecordNode(t.GetTypeDefinition()), "a shared struct with an id");
        }
    }

    /// <summary>The rules of a type the program has the Type object of (ReflectionSource's TypeObject node).</summary>
    void TypeObjectNeeds(TypeDesc t, IFactView facts, IDepSink sink)
    {
        sink.Conditional(new KeyNode(BoxFromIdSiteKey), Gen(GenKind.BoxFromIdClosure, t), "a box from a type id");
        // (RequestArrayTypes: an attribute query of a type not followed makes an array of any attribute type the program has the Type object of)
        if (_ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false) is { } attributeType && IsSubclassOf(t, attributeType))
            sink.Conditional(new KeyNode(ArraysAnyAttributeKey), Gen(GenKind.ArrayOf, t), "an attribute type a query not followed can ask for");
        // (a query whose Type is not followed reaches every type the program has the Type object of, as lowering's anyTarget has them (MemberRecords.cs
        // RequestMemberRecords); the engine's rule follows the constructed ones (Reflection.cs Reflected), and the type objects here, by lowering's own
        // filter, UnknownReaches. Read per type object: the set holds the queries, which are few)
        if (t is MetadataType mt && !mt.IsGenericDefinition && !mt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(mt))
            foreach (var o in facts.Set(ReflectionSource.AnyTypeQueries))
                if (o is ReflectedNode rn)
                {
                    var (kind, scope, arity, _) = ReflectionSource.Decode(rn.Members);
                    if (UnknownReaches(mt, new MemberQuery(null, kind, rn.Name, scope, arity)))
                        sink.Static(new ReflectedNode(mt, rn.Members & ~ReflectionSource.AnyType | ReflectionSource.FromAny, rn.Name), "a query not followed, on a type object");
                }
    }

    /// <summary>The project keeps a type's metadata (KeptTypes): the program has its Type object, and every member can be found.</summary>
    void KeptNeeds(TypeDesc kt, string why, IDepSink sink)
    {
        ReflectionSource.TypeObject(kt, why, sink);
        sink.Static(new ReflectedNode(kt, ReflectionSource.Members(QKind.Member, QInstance | QStatic | QPublic | QNonPublic, -1)), why);
    }

    void KeptTypeNeeds(IDepSink sink) { foreach (var kt in KeptTypes()) KeptNeeds(kt, "a kept type", sink); }
    bool KeptDefinition(MetadataType instance) { KeptTypes(); return _keptDefs.Contains(instance.GetTypeDefinition()); }

    // ------------------------------------------------------------------ the generated nodes

    void GeneratedNeeds(GenKind kind, object key, IFactView facts, IDepSink sink)
    {
        switch (kind, key)
        {
            case (GenKind.Activated, _): break; // (Reach/Dataflow/Reflection.cs Activated)
            case (GenKind.EmitType, TypeDesc t):
                // (RequestBoxedElements: a value type a DynamicMethod's IL names is boxed by the interpreter)
                if (t is MetadataType { IsValueType: true, IsByRefLike: false } && !t.IsCanonicalSubtype(CanonicalFormKind.Any))
                { sink.Static(new ConstructedNode(t), "a DynamicMethod's value type"); sink.Static(RecordNode(t), "a DynamicMethod's value type"); }
                if (ArrayOfElement(t)) sink.Conditional(IntrinsicNode(ArrayOfIntrinsic), Gen(GenKind.ArrayOf, t), "a DynamicMethod's type");
                break;
            case (GenKind.ArrayElement, TypeDesc t):
                if (ArrayOfElement(t)) sink.Conditional(IntrinsicNode(ArrayOfIntrinsic), Gen(GenKind.ArrayOf, t), "an array creator's element");
                break;
            case (GenKind.AttributeQueryType, TypeDesc t):
                // (an attribute query makes its result as an array of the attribute type it asks for)
                if (_ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false) is { } attributeType && IsSubclassOf(t, attributeType) && ArrayOfElement(t))
                    sink.Conditional(IntrinsicNode(ArrayOfIntrinsic), Gen(GenKind.ArrayOf, t), "an attribute query's type");
                break;
            case (GenKind.ArrayOf, TypeDesc t): ArrayOfNeeds(t, sink); break;
            case (GenKind.ArrayRank, int rank): ArrayRankNeeds(rank, sink); break;
            case (GenKind.MarshalTarget, TypeDesc t):
                if (IsMarshalCandidate(t)) sink.Conditional(IntrinsicNode(MarshalingIntrinsic), Gen(GenKind.MarshalRecord, t), "a marshalling call's type");
                break;
            case (GenKind.MarshalRecord, TypeDesc t):
                MarshalStep(t, ct => sink.Static(new ConstructedNode(ct), "a marshalling record's member"), wt => sink.Static(Gen(GenKind.MarshalRecord, wt), "a marshalling record's member"));
                break;
            case (GenKind.ObjectArrayThunk, TypeDesc t): DelegateThunkNeeds(t, objectArray: true, (x, why) => sink.Static(x, why)); break;
            case (GenKind.DynamicThunk, TypeDesc t): DelegateThunkNeeds(t, objectArray: false, (x, why) => sink.Static(x, why)); break;
            case (GenKind.DynamicImplementation, TypeDesc impl):
                sink.Add(new Cell('x', DynamicImplementations), impl);
                // (each slot of an interface the implementation interface is (or derives from) that a call through it uses: its default method)
                foreach (var it in new[] { impl }.Concat(impl.RuntimeInterfaces))
                    foreach (var slot in it.GetVirtualMethods())
                        if (DynamicSlot(slot) && DynamicDefault(slot, impl) is { } dim)
                            sink.Conditional(new SlotUseNode(slot), new RuntimeHelperNode(dim), "a dynamic cast's default method");
                break;
            case (GenKind.DelegateMethod, MethodDesc target):
            {
                // (DelegateMethodQueriesOf: a delegate over a virtual method lists what its target's types override it with: the types constructed
                // under the method's owner, a keyed set)
                var under = facts.Set(new Cell('c', target.OwningType)).OfType<TypeDesc>().ToList();
                DelegateMethodQueriesOf(target, under, q => QueryNeeds(q, "a delegate's method", sink), xm => ExtraNeeds(xm, "a delegate's generic method's invoke thunk", sink));
                break;
            }
            case (GenKind.TemplateDefinition, TypeDesc t) when !t.IsGenericDefinition:
                // (RequestDynTypes: a template's record and static constructor, and its definition's node (the instances' rule, above))
                sink.Static(RecordNode(t), "a template's record");
                if (t.GetStaticConstructor() is { } cc) sink.Static(new MethodNode(cc), "a template's static constructor");
                sink.Static(Gen(GenKind.TemplateDefinition, t.GetTypeDefinition()), "a template's definition");
                break;
            case (GenKind.BoxFromIdClosure, TypeDesc t):
            {
                // (Memory/BoxesFromIds.cs BoxFromIdTypesOf, one type at a time: every relation of a type object, array_of over the constructed vectors)
                var vectors = facts.Set(new Cell('x', new SzArraysOf(t))).OfType<TypeDesc>().ToList();
                TypeObjectRelations(t, _ => true, true, () => vectors, x => sink.Static(Gen(GenKind.BoxFromIdClosure, x), "a box from a type id: a relation"));
                // (with the universal array, a value type's value fields are reflectable too (UniversalArrays.cs UnivArraysForCreators,
                // NoteUniversalValue: each descriptor's nested values))
                if (t.IsValueType && t is DefType vdt && !t.IsGenericDefinition)
                    foreach (var f in vdt.GetFields())
                        if (!f.IsStatic && f.FieldType.IsValueType) sink.Conditional(new KeyNode(ArrayElementUnknownKey), Gen(GenKind.BoxFromIdClosure, f.FieldType), "a box from a type id: a universal value's field");
                if (Il2Native.IL.Memory.Solver.IsBoxableFromId(t) && Il2Native.IL.Memory.Solver.BoxFromIdSeedable(t)) sink.Static(new ConstructedNode(t), "a box from a type id");
                break;
            }
            case (GenKind.AttributeTarget, TypeDesc t):
                // (RequestTypeAttributes: a type a query can ask of has its bases' records, which hold the inherited attributes)
                for (var b = t.BaseType; b != null && !b.IsObject; b = b.BaseType)
                    if (b is MetadataType && !b.IsGenericDefinition) sink.Conditional(RecordNode(t), RecordNode(b), "an attribute query's target's base");
                break;
            case (GenKind.AttributesKept, TypeDesc t): KeptAttributesNeeds(t, sink); break;
            case (GenKind.MadeMethod, MethodDesc mm): MadeMethodNeeds(mm, "a made method", sink); break;
            case (GenKind.ThrowSite, MethodDesc tdef): sink.Conditional(IntrinsicNode(ThrowSitesIntrinsic), Gen(GenKind.FrameMethod, tdef), "a hidden thrower's record"); break;
            case (GenKind.FrameMethod, MethodDesc fdef): FrameRecordNeeds(fdef, sink); break;
        }
    }

    /// <summary>An element RequestArrayTypes makes the vector of: not a by-ref, a pointer to a function, void, an open or shared type, a
    /// by-ref-like one. One rule, two users: RequestArrayTypes and the ArrayOf nodes' sources above.</summary>
    internal static bool ArrayOfElement(TypeDesc t) => !(t.IsByRef || t.IsFunctionPointer || t.IsVoid || t.IsGenericDefinition || t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
        || t is MetadataType { IsByRefLike: true } || t.IsCanonicalSubtype(CanonicalFormKind.Any));

    /// <summary>The vector of an element reflection can make an array of (RequestArrayTypes), and its arrays of the ranks reflection can make
    /// (RequestArrayTemplates: each rank an ArrayRank node stands for).</summary>
    void ArrayOfNeeds(TypeDesc t, IDepSink sink)
    {
        if (!ArrayOfElement(t)) return;
        sink.Static(new ConstructedNode(t.MakeArrayType()), "an array reflection can make");
        sink.Static(RecordNode(t.MakeArrayType()), "an array reflection can make");
        for (int r = 1; r <= MaxArrayRank; r++) sink.Conditional(Gen(GenKind.ArrayRank, r), new ConstructedNode(t.MakeArrayType(r)), "an array of a rank reflection can make");
    }

    /// <summary>A rank reflection can make an array of (RequestArrayTemplates, ReflectedArrayRanks; -1: a creator whose rank is not fixed): with canonical
    /// code, the template of that rank, and the universal one once the universal array is made; a rank not fixed is every rank of the templates
    /// and the ranks 1 to 3 of the exact arrays.</summary>
    void ArrayRankNeeds(int rank, IDepSink sink)
    {
        if (rank < 0)
        {
            for (int r = 1; r <= 3; r++) sink.Static(Gen(GenKind.ArrayRank, r), "a creator whose rank is not fixed");
            for (int r = 1; r <= MaxArrayRank; r++) RankTemplates(r, sink);
            return;
        }
        RankTemplates(rank, sink);
    }

    void RankTemplates(int r, IDepSink sink)
    {
        sink.Conditional(CanonNode, new ConstructedNode(_ctx.CanonType.MakeArrayType(r)), "a made array's template");
        sink.Conditional(UniversalArrayNode, new ConstructedNode(_ctx.UniversalCanonType.MakeArrayType(r)), "a made array's universal template");
    }

    /// <summary>One step of the marshalling records' closure (WantMarshal, and the MarshalRecord node): the base's record, and each instance field's
    /// type: a fixed buffer's element, a fixed array (constructed) and its element, a nested structure, a formatted class (constructed).</summary>
    internal static void MarshalStep(TypeDesc t, Action<TypeDesc> constructed, Action<TypeDesc> want)
    {
        if (BaseOf(t) is { } b) want(b);
        foreach (var f in ((DefType)t).GetFields())
        {
            if (f.IsStatic) continue;
            var ft = f.FieldType;
            if (FixedBufferElement(ft) is { } buffered) MarshalMember(buffered, constructed, want);
            else if (ft is ArrayType at && MarshalDescriptor(f) is { Native: NativeFixedArray })
            {
                constructed(ft);
                MarshalMember(at.ElementType, constructed, want);
            }
            else MarshalMember(ft, constructed, want);
        }
    }

    static void MarshalMember(TypeDesc ft, Action<TypeDesc> constructed, Action<TypeDesc> want)
    {
        if (ft is DefType { IsValueType: true } && !ft.IsPrimitive && !ft.IsEnum && !ft.IsString) want(ft);
        else if (IsFormattedClass(ft)) { constructed(ft); want(ft); }
    }

    /// <summary>What a delegate type's thunks construct and call (DelegateThunks.cs ObjectArrayThunk; ArgumentsThunk and DynamicThunk): the
    /// object[] of the arguments, the boxes of the values, the delegate type itself for the object-array form, the argument checks' helpers
    /// and type tests. One list, read by the engine's thunk nodes; the thunks' own requests are checked against it.</summary>
    internal void DelegateThunkNeeds(TypeDesc dt, bool objectArray, Action<DepNode, string> need)
    {
        var sig = DelegateInvokeOf(dt).Signature;
        need(new ConstructedNode(_ctx.GetWellKnownType(WellKnownType.Object).MakeArrayType()), "a delegate thunk's arguments");
        if (objectArray)
        {
            need(new ConstructedNode(dt), "an object-array delegate");
            for (int i = 0; i < sig.Length; i++)
            {
                var pt = sig[i] is ByRefType br ? br.ParameterType : sig[i];
                if (Il2Native.IL.Ir.Kinds.Of(pt) == Il2Native.IL.Ir.VK.Ref) { if (sig[i] is ByRefType && TypeTestNode(pt) is { } tt) need(tt, "an object-array thunk's copy back"); }
                else if (pt.IsNullable) need(new ConstructedNode(pt.Instantiation[0]), "an object-array thunk's box");
                else need(new ConstructedNode(pt), "an object-array thunk's box");
            }
            if (sig.ReturnType.IsNullable) need(new ConstructedNode(sig.ReturnType.Instantiation[0]), "an object-array thunk's result");
            return;
        }
        foreach (var name in new[] { "DynamicValueArgument", "DynamicArgumentFailed" })
            if (HelperMethod("System", "Delegate", name) is { } h) need(new RuntimeHelperNode(h), "a delegate's dynamic arguments");
        for (int i = 0; i < sig.Length; i++)
        {
            var pt = sig[i];
            if (Il2Native.IL.Ir.Kinds.Of(pt) == Il2Native.IL.Ir.VK.Ref) { if (TypeTestNode(pt) is { } tt) need(tt, "a delegate's dynamic argument check"); continue; }
            if (pt.IsNullable) { need(new ConstructedNode(pt.Instantiation[0]), "a delegate's dynamic argument"); need(new ConstructedNode(pt), "a delegate's dynamic argument"); continue; }
            need(new ConstructedNode(pt), "a delegate's dynamic argument");
        }
        var rt = sig.ReturnType;
        if (rt.IsVoid || Il2Native.IL.Ir.Kinds.Of(rt) == Il2Native.IL.Ir.VK.Ref) return;
        need(new ConstructedNode(rt), "a delegate's dynamic result");
        if (rt.IsNullable) need(new ConstructedNode(rt.Instantiation[0]), "a delegate's dynamic result");
    }

    // ------------------------------------------------------------------ the attributes

    /// <summary>A type with a record: its attributes are kept (the AttributesKept node) when a query can ask of it (RequestTypeAttributes'
    /// TypeAttributesKept: a target or a base of one, any target when one is not followed, the type kept whole, an attribute class).</summary>
    void RecordAttributeNeeds(TypeDesc t, IDepSink sink)
    {
        if (t is not MetadataType || !t.IsGenericDefinition && t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || t.GetTypeDefinition() is not EcmaType) return;
        var kept = Gen(GenKind.AttributesKept, t);
        if (KeptWhole(t) || AttributeClass(t)) { sink.Static(kept, "a type whose attributes are kept"); return; }
        sink.Conditional(Gen(GenKind.AttributeTarget, t), kept, "an attribute query's target");
        sink.Conditional(new KeyNode(AttributeTargetAnyKey), kept, "an attribute query's target not followed");
    }

    bool AttributeClass(TypeDesc t) => _ctx.SystemModule.GetType("System"u8, "Attribute"u8, throwIfNotFound: false) is { } a && IsSubclassOf(t, a);

    /// <summary>A type whose attributes are kept: each attribute of it whose type a query can ask for (TypeAttributeWanted: the type kept whole,
    /// any type when one is not followed, the attribute type or a base of it asked for, an attribute class's own AttributeUsage).</summary>
    void KeptAttributesNeeds(TypeDesc t, IDepSink sink)
    {
        if (t.GetTypeDefinition() is not EcmaType et) return;
        var m = (EcmaModule)et.Module;
        var md = m.MetadataReader;
        bool whole = KeptWhole(t), attributeClass = AttributeClass(t);
        foreach (var h in md.GetTypeDefinition(et.Handle).GetCustomAttributes())
        {
            if (m.GetObject(md.GetCustomAttribute(h).Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) continue;
            var at = ctor.OwningType;
            var node = new AttributeNode(t, h);
            if (whole || attributeClass && at is MetadataType um && um.GetName() == "AttributeUsageAttribute" && um.GetNamespace() == "System") { sink.Static(node, "a kept attribute"); continue; }
            sink.Conditional(new KeyNode(AttributeTypeAnyKey), node, "an attribute query's type not followed");
            AttributeTypeConditions(at, null, node, sink);
        }
    }

    /// <summary>What Assemblies.cs AttributeValue makes for one value: the box of a value an object parameter takes (Boxed), an array (each
    /// element as its own value).</summary>
    static void AttributeValueNeeds(TypeDesc pt, object? value, TypeDesc? valueType, IDepSink sink)
    {
        if (pt.IsObject && value != null && valueType != null && !valueType.IsObject)
        {
            if (valueType.IsValueType && valueType.Category != TypeFlags.Nullable) { sink.Static(new ConstructedNode(valueType), "an attribute value's box"); return; }
            AttributeValueNeeds(valueType, value, null, sink);
            return;
        }
        // (a Type value: the type made reflectable, its record's Type object made by Type.FromId, Assemblies.cs AttributeValue)
        if (pt is MetadataType tt && tt.GetName() == "Type" && tt.GetNamespace() == "System" && value is TypeDesc td)
        {
            if (!td.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) sink.Static(RecordNode(td), "an attribute value's Type");
            return;
        }
        if (pt is ArrayType { IsSzArray: true } sz && !(sz.ElementType.IsValueType && !sz.ElementType.IsPrimitive && !sz.ElementType.IsEnum) && !sz.ElementType.IsPointer
            && value is System.Collections.Immutable.ImmutableArray<CustomAttributeTypedArgument<TypeDesc>> items)
        {
            sink.Static(new ConstructedNode(sz), "an attribute value's array");
            foreach (var x in items) AttributeValueNeeds(sz.ElementType, x.Value, x.Type, sink);
        }
    }

    /// <summary>A listed member's attributes (MemberRecords.cs MemberAttributes: made when a query can ask for their type, any type when one
    /// is not followed, all of them for a type kept whole), each an AttributeNode of the member's owner's definition.</summary>
    void MemberAttributeNeeds(EcmaModule m, TypeDesc owner, CustomAttributeHandleCollection handles, IDepSink sink)
    {
        if (handles.Count == 0 || owner.GetTypeDefinition() is not EcmaType od) return;
        var md = m.MetadataReader;
        bool whole = KeptWhole(owner);
        foreach (var h in handles)
        {
            if (m.GetObject(md.GetCustomAttribute(h).Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) continue;
            var node = new AttributeNode(od, h);
            if (whole) { sink.Static(node, "a kept member's attribute"); continue; }
            sink.Conditional(new KeyNode(AttributeTypeAnyKey), node, "a member's attribute, a query's type not followed");
            AttributeTypeConditions(ctor.OwningType, null, node, sink);
        }
    }

    /// <summary>ProgramFacts.ContainsInChain as conditions: the attribute type or a base of it (but <paramref name="except"/>), or the generic
    /// definition of one, is the node's condition (an attribute query's type, or a Type object for the assembly records).</summary>
    static void AttributeTypeConditions(TypeDesc at, TypeDesc? except, DepNode node, IDepSink sink, GenKind condition = GenKind.AttributeQueryType)
    {
        for (var b = at; b != null && !b.IsObject; b = b.BaseType)
        {
            if (b != except) sink.Conditional(Gen(condition, b), node, "an attribute's type asked for");
            if (b is MetadataType { HasInstantiation: true, IsGenericDefinition: false }) sink.Conditional(Gen(condition, b.GetTypeDefinition()), node, "an attribute's type asked for");
        }
    }

    /// <summary>A kept attribute (of a type, or of an assembly): what AttributeFactory calls and makes (the constructor, the named properties'
    /// setters and Meta.AttributeSetter, the attribute's type, the arrays of it and of its bases, the AttributeUsage array), and once the
    /// program reads the attributes' data (Lower/AttributeData.cs), the attribute type's members, which CustomAttributeData finds by name.</summary>
    void AttributeNeeds(AttributeNode a, IDepSink sink)
    {
        if ((a.Owner is EcmaModule om ? om : (a.Owner as TypeDesc)?.GetTypeDefinition() is EcmaType oet ? (EcmaModule)oet.Module : null) is not { } m) return;
        var ca = m.MetadataReader.GetCustomAttribute(a.Handle);
        if (m.GetObject(ca.Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) return;
        // (AttributeFactory decodes the value first: an attribute that does not decode is not made, and its constructor is not called)
        CustomAttributeValue<TypeDesc> v;
        try { v = DecodeAttributeValue(m, ca, ctor); }
        catch (Exception ex) when (ex is BadImageFormatException or TypeSystemException) { return; }
        var at = ctor.OwningType;
        sink.Static(new MethodNode(ctor), "an attribute's constructor");
        // (the values AttributeFactory makes, Assemblies.cs AttributeValue: an object argument's box, an array argument)
        for (int i = 0; i < v.FixedArguments.Length && i < ctor.Signature.Length; i++) AttributeValueNeeds(ctor.Signature[i], v.FixedArguments[i].Value, v.FixedArguments[i].Type, sink);
        foreach (var na in v.NamedArguments)
        {
            var npt = na.Kind == CustomAttributeNamedArgumentKind.Field ? at.GetFields().FirstOrDefault(f => f.GetName() == na.Name)?.FieldType
                : AttributeNamedSetter(at, na.Name) is { } ns ? ns.Signature[0] : null;
            if ((npt ?? na.Type) is { } nt) AttributeValueNeeds(nt, na.Value, na.Type, sink);
        }
        foreach (var na in v.NamedArguments)
        {
            if (na.Kind == CustomAttributeNamedArgumentKind.Field || AttributeNamedSetter(at, na.Name) is not { } setter) continue;
            sink.Static(new MethodNode(setter), "an attribute's setter");
            // (AttributeFactory calls Meta.AttributeSetter with the property's name before the setter)
            if (HelperMethod("Il2Native.Runtime", "Meta", "AttributeSetter") is { } attributeSetter) RuntimeHelper(sink, attributeSetter, "an attribute's setter helper");
        }
        // (an argument naming a type for an annotated parameter, field or property: what the annotation keeps of it, as lowering's records keep it
        // (Assemblies.cs AttributeArgumentTypes, MemberRecords.cs ResolveMemberQueries); a type named by a string is reflectable)
        if (at is DefType adt)
            AttributeArgumentTypes(m, ctor, adt, v, named => sink.Static(RecordNode(named), "an attribute argument's type name"),
                (t, mask) => FlowSolver.DamQueries(t, mask, q => QueryNeeds(q, "an annotated attribute argument's type", sink)));
        sink.Static(new ConstructedNode(at), "an attribute's type");
        sink.Static(RecordNode(at), "an attribute's type");
        for (TypeDesc? b = at; b != null && !b.IsObject; b = b.BaseType) sink.Static(new ConstructedNode(b.MakeArrayType()), "an attribute's array");
        if (_ctx.SystemModule.GetType("System"u8, "AttributeUsageAttribute"u8, throwIfNotFound: false) is { } usage) sink.Static(new ConstructedNode(usage.MakeArrayType()), "an attribute's usage array");
        // (RequestMemberRecords: the attribute data's constructors and named members)
        if (at is MetadataType amt && !amt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))
        {
            sink.Conditional(IntrinsicNode(AttributeDataIntrinsic), Gen(GenKind.TypeObject, amt), "an attribute's data");
            sink.Conditional(IntrinsicNode(AttributeDataIntrinsic), new ReflectedNode(amt, ReflectionSource.Members(QKind.Member, QInstance | QPublic | QNonPublic, -1)), "an attribute's data");
        }
    }

    /// <summary>The program reads the assembly records (the intrinsics TypeInfo.AssemblyNames and ManifestResources, Assembly.GetExecutingAssembly):
    /// each assembly attribute is kept once its type or a base of it is a Type object the program has (AssemblyAttributeWanted: every one when
    /// System.Attribute's is).</summary>
    void AssemblyRecordNeeds(IDepSink sink)
    {
        foreach (var m in _ctx.Modules)
        {
            var md = m.MetadataReader;
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                if (m.GetObject(md.GetCustomAttribute(h).Constructor, NotFoundBehavior.ReturnNull) is not MethodDesc ctor) continue;
                AttributeTypeConditions(ctor.OwningType, null, new AttributeNode(m, h), sink, GenKind.TypeObject);
            }
        }
    }

    // ------------------------------------------------------------------ the slots

    /// <summary>A used slot: ResolveDispatch's cases the engine's slots do not make (TemplateDispatch: the templates that serve it, and for a slot of
    /// a canonical supertype the exact types under it; RequestUniversalCases: the universal templates'), and the dynamic casts' interfaces.</summary>
    void SlotNeeds(MethodDesc slot, IFactView facts, IDepSink sink)
    {
        if (slot.OwningType is MetadataType so && IsCollectionInterfaceInstance(so)) TypeWithIdNeeds(so, sink);
        if (DynamicSlot(slot)) sink.Conditional(new KeyNode(DynamicCastsKey), RecordNode(slot.OwningType), "a dynamic cast's slot");
        // (a generic method's instance used through an interface (a GvmUseNode): each implementation interface's default method, instantiated
        // as the call is (RequestDynamicCastables over the instantiated stubs; the DynamicImplementation rule covers the slots that are not generic))
        if (DynamicSlot(slot) && slot.HasInstantiation)
            foreach (var o in facts.Set(new Cell('x', DynamicImplementations)))
                if (o is TypeDesc impl && DynamicDefault(slot, impl) is { } gdim) sink.Static(new MethodNode(gdim), "a dynamic cast's generic default method");
        if (slot.IsGenericMethodDefinition || slot.OwningType is not InstantiatedType owner || owner.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return;
        if (owner.IsCanonicalSubtype(CanonicalFormKind.Any))
        {
            if (slot.HasInstantiation) return;
            foreach (var o in facts.Set(new Cell('x', new CanonSupertypes(owner))))
                if (o is ValueTuple<TypeDesc, TypeDesc> pair && pair.Item2 is InstantiatedType bi
                    && ImplementationOn(_ctx, pair.Item1, _ctx.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), bi)) is { IsAbstract: false } impl)
                    sink.Conditional(CanonNode, new MethodNode(impl), "a canonical slot's exact case");
            return;
        }
        if (owner.ConvertToCanonForm(CanonicalFormKind.Specific) is InstantiatedType canonOwner && canonOwner != owner)
        {
            var canonSlot = _ctx.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), canonOwner);
            bool ok = true;
            if (slot.HasInstantiation)
            {
                if (slot.Instantiation.Length > 3 || Enumerable.Range(0, slot.Instantiation.Length).Any(i => slot.Instantiation[i].IsValueType || slot.Instantiation[i].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))) ok = false;
                else canonSlot = _ctx.GetInstantiatedMethod(canonSlot, new Instantiation(Enumerable.Repeat<TypeDesc>(_ctx.CanonType, slot.Instantiation.Length).ToArray()));
            }
            if (ok)
                foreach (var o in facts.Set(new Cell('c', canonOwner)))
                    if (o is TypeDesc t && IlContext.IsCanonTemplate(t) && ImplementationOn(_ctx, t, canonSlot) is { IsAbstract: false } timpl)
                        sink.Conditional(CanonNode, new MethodNode(timpl), "a template's case of a slot");
        }
        if (!slot.HasInstantiation && !owner.IsCanonicalSubtype(CanonicalFormKind.Any) && owner.ConvertToCanonForm(CanonicalFormKind.Universal) is InstantiatedType uowner && uowner != owner)
        {
            var uslot = _ctx.GetMethodForInstantiatedType(slot.GetTypicalMethodDefinition(), uowner);
            foreach (var o in facts.Set(new Cell('c', uowner)))
                if (o is TypeDesc t && IlContext.IsUniversalTemplate(t) && ImplementationOn(_ctx, t, uslot) is { IsAbstract: false } uimpl)
                    sink.Static(new MethodNode(uimpl), "a universal template's case of a slot");
        }
    }

    // ------------------------------------------------------------------ the keys

    void KeyNeeds(string key, IDepSink sink)
    {
        switch (key)
        {
            case CanonKey:
                // (RequestDynTypes and the made arrays' runtime: DynTypes' entry points, the template arrays, __Canon's record, shared code's helpers)
                foreach (var name in s_dynTypesHelpers) Helper(sink, "Il2Native.Runtime", "DynTypes", name, "made types' runtime");
                sink.Static(new ConstructedNode(_ctx.CanonType.MakeArrayType()), "made arrays' template");
                sink.Static(new ConstructedNode(_ctx.CanonType.MakePointerType().MakeArrayType()), "made pointer vectors' template");
                sink.Static(RecordNode(_ctx.CanonType), "made types' __Canon");
                foreach (var hn in s_sharedCodeHelpers) { var hp = hn.Split('.'); Helper(sink, "Il2Native.Runtime", hp[0], hp[1], "shared code's run time"); }
                break;
            case DynamicCastsKey:
                foreach (var name in s_dynamicCastHelpers) Helper(sink, "Il2Native.Runtime", "DynamicCastable", name, "a dynamic cast");
                break;
            case AssemblyRecordsKey: AssemblyRecordNeeds(sink); break;
            case AttributeTypeAnyKey:
                sink.Conditional(IntrinsicNode(ArrayOfIntrinsic), new KeyNode(ArraysAnyAttributeKey), "an attribute query's type not followed");
                break;
            case ArrayElementUnknownKey:
                // (CanonActive: an array made of a Type from elsewhere is served by the template arrays (CanonicalArrays.cs MadeArraysWanted))
                sink.Static(CanonNode, "an array creator's element not followed");
                sink.Conditional(IntrinsicNode(ArrayOfIntrinsic), new KeyNode(ArraysUnknownKey), "an array creator's element not followed");
                // (the primitives' descriptors, reflectable (UnivArraysForCreators): in the box-from-id closure)
                foreach (var wk in s_primitives) sink.Conditional(new KeyNode(BoxFromIdSiteKey), Gen(GenKind.BoxFromIdClosure, _ctx.GetWellKnownType(wk)), "a box from a type id: a universal primitive");
                break;
            case MarshalUnknownKey:
                sink.Conditional(IntrinsicNode(MarshalingIntrinsic), new KeyNode(MarshalAnyKey), "a marshalling call's type not followed");
                break;
            case "intrinsic: " + ProgramTypesIntrinsic:
                // (RequestProgramTypes: every type of the program's assembly is one the program can get the Type object of)
                if (ProgramModuleOfFlow() is { } pm)
                    foreach (var t in pm.GetAllTypes()) if (t.GetName() != "<Module>") ReflectionSource.TypeObject(t, "the program's types", sink);
                break;
            case "intrinsic: " + MemberTokensIntrinsic:
                // (RequestMemberTokens: every method, constructor and field of the program's assembly is a member the code takes the handle of)
                if (ProgramModuleOfFlow() is { } tm)
                    foreach (var t in tm.GetAllTypes())
                    {
                        if (t is not EcmaType et || et.HasInstantiation) continue;
                        foreach (var m in et.GetMethods()) if (m is EcmaMethod { HasInstantiation: false }) TokenNeeds(m, sink);
                        foreach (var f in et.GetFields()) if (f is EcmaField) TokenNeeds(f, sink);
                    }
                break;
        }
    }

    /// <summary>The program's module, as lowering's (_programModule: the entry's, or the project's ProgramModule).</summary>
    EcmaModule? ProgramModuleOfFlow() => _flowEntry?.OwningType is MetadataType emt ? emt.Module as EcmaModule : ProgramModule;

    // ------------------------------------------------------------------ the methods

    /// <summary>The rules of a marked method (any thread).</summary>
    void MethodGeneratorNeeds(MethodDesc m, IDepSink sink)
    {
        // (a site that makes an object of a type given as a type object: the box-from-id closure is wanted, Memory/BoxesFromIds.cs)
        if (Il2Native.IL.Memory.Solver.IsBoxFromIdSite(m)) sink.Static(new KeyNode(BoxFromIdSiteKey), "a box from a type id");
        // (universal code: the run time its lowering calls, UniversalLowering.cs (CtxLayout, FieldAddress, the arena's))
        if (IlContext.IsUniversalTemplate(m.OwningType)) UniversalTemplateNeeds(m.OwningType, sink);
        // (ReflectedArrayRanks: the ranks the program's own code asks of a rank-taking creator, or a record's thunk of one)
        if (m is ReflectionThunk { What: ReflectionThunk.Kind.Method, Ctor: { } creator } && RankTaking(creator) && ArrayCreators().Contains(creator))
            sink.Conditional(IntrinsicNode(ArrayOfIntrinsic), Gen(GenKind.ArrayRank, -1), "a record's thunk of an array creator");
        if (m.GetTypicalMethodDefinition() is EcmaMethod em && em.Module != _ctx.SystemModule)
            foreach (int r in CreatorSites(em)) sink.Conditional(IntrinsicNode(ArrayOfIntrinsic), Gen(GenKind.ArrayRank, r < 0 ? -1 : r), "an array creator's rank");
        // (ldtoken of a field, method or constructor in a marked body: the handle is the record entry, TokenQueriesOf)
        foreach (var o in TokenMembersOf(m)) TokenNeeds(o, sink);
        // (a frame's method: its record, once the frames' table is lowered (FrameMethods.cs FrameMethodQueries))
        if (Ir.Constants.Frames && IsFrameMethod(m)) sink.Conditional(IntrinsicNode(FrameMethodsIntrinsic), Gen(GenKind.FrameMethod, m.GetTypicalMethodDefinition()), "a frame's method");
        // (the Enumerable methods a marked Queryable method stands for, made methods as MakeGenericMethod's: QueryableCounterparts)
        if (m.HasInstantiation)
            foreach (var mm in QueryableCounterparts([m])) sink.Static(Gen(GenKind.MadeMethod, mm), "a Queryable method's Enumerable counterpart");
    }

    const string FrameMethodsIntrinsic = "Rt.FrameMethods", ThrowSitesIntrinsic = "Rt.ThrowSites";

    /// <summary>A frame's method's record (FrameQuery, exactly the method): the owner's record, the entry's types and attributes,
    /// and its invoke thunk once the invoker is marked, as MembersOf makes them. Its body is the frame's own; the thunk alone calls it anew.</summary>
    void FrameRecordNeeds(MethodDesc def, IDepSink sink)
    {
        if (FrameQuery(def) is not { Target: { } owner }) return;
        // (the owner is lowering's type object too (NoteTypeOf), which only Activator's candidates read, by the engine's own Activated nodes; it is
        // no type a query not followed reaches (lowering's anyTarget has the code's type objects), so not the engine's TypeObject node)
        sink.Static(RecordNode(owner), "a frame's method's owner");
        if (!FrameRecordListed(def)) return;
        ((Il2Native.IL.Memory.IReachHost)this).RecordedMemberNeeds(def, sink);
        // (a generic method a record lists: a MakeGenericMethod not followed can make its shared instance (OpenGenerics.cs OpenGenericMethodInstances's recordDefs))
        if (def.IsGenericMethodDefinition) sink.Add(ReflectionSource.ReflectedGenericMethods, def);
        if (((Il2Native.IL.Memory.IReachHost)this).ReflectionThunkOf(def) is { } thunk)
            foreach (var inv in InvokerMethods(def.IsConstructor ? "RuntimeConstructorInfo" : "RuntimeMethodInfo", "InternalInvoke")) sink.Conditional(new MethodNode(inv), new MethodNode(thunk), "a frame's method's invoke thunk");
    }

    /// <summary>A member the code takes the handle of (NoteToken): TokenQueriesOf's queries, and a generic method instance's invoke thunk.</summary>
    void TokenNeeds(object member, IDepSink sink)
        => TokenQueriesOf(member, q => QueryNeeds(q, "a member's handle", sink), xm => ExtraNeeds(xm, "a handle's generic method's invoke thunk", sink));

    /// <summary>A method a record lists as made (MembersOf's extras; the MadeMethod node): the query of its name on its owner, and its invoke thunk.</summary>
    void MadeMethodNeeds(MethodDesc mm, string why, IDepSink sink)
    {
        if (MadeMethodQuery(mm) is not { Target: { } qt } mq || qt.IsGenericDefinition || !NotCanon(qt)) return;
        QueryNeeds(mq, why, sink);
        ExtraNeeds(mm, why + "'s invoke thunk", sink);
    }

    /// <summary>A query a record answers, reflected by the engine (ReflectedNode): its bodies, thunks and record.</summary>
    static void QueryNeeds(MemberQuery q, string why, IDepSink sink)
    {
        if (q.Target is { } qt && !qt.IsGenericDefinition && !qt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && NotCanon(qt))
            sink.Static(new ReflectedNode(qt, ReflectionSource.Members(q.Kind, q.Scope, q.Arity), q.Name), why);
    }

    /// <summary>A generic method instance a record lists: its invoke thunk once the invoker is marked (ExtraThunked, InvokerReached).</summary>
    void ExtraNeeds(MethodDesc xm, string why, IDepSink sink)
    {
        if (!ExtraThunked(xm)) return;
        foreach (var inv in InvokerMethods("RuntimeMethodInfo", "InternalInvoke")) sink.Conditional(new MethodNode(inv), new MethodNode(ReflectionThunk.ForMethod(xm)), why);
    }

    /// <summary>The invokers InvokerReached asks of, as the conditions of a thunk.</summary>
    IEnumerable<MethodDesc> InvokerMethods(string type, params string[] names)
    {
        var t = _ctx.SystemModule.GetType("System.Reflection"u8, System.Text.Encoding.UTF8.GetBytes(type), throwIfNotFound: false);
        if (t == null) yield break;
        foreach (var m in t.GetMethods()) if (Array.IndexOf(names, m.GetName()) >= 0) yield return m;
    }
}
