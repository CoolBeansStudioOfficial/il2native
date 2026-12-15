#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Memory;
using Internal.TypeSystem;
using Internal.TypeSystem.Ecma;

// Reflection inside the whole-program fixed point: the type flow of Reach/TypeFlow.cs as
// dependencies, after ILLink's MarkStep (dotnet/runtime src/tools/illink/src/linker/Linker.Steps/MarkStep.cs: a reflection
// sink's dynamic dependencies, marked as the Type values that reach it are found) and its ReflectionMarker (the members a
// DynamicallyAccessedMemberTypes mask or a GetMethod("name") asks for, and what marking them needs), and NativeAOT's trim
// dataflow (src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/Dataflow; MIT, (c) .NET Foundation and Contributors).
// il2native's code, written to that design.
// - Type values are set cells: Cell('y', FlowLoc) holds the types a place can hold (and Unknown). They start empty (the
//   optimistic end) and only grow as reached code stores into them.
// - FlowNode(m): one method's type flow. Its edges add to the places' cells, its sinks mark ReflectedNodes for the types
//   their receivers can be, its MakeGenericType/MakeGenericMethod calls mark what they make. It is processed again when a
//   place it reads grows, or when the method is imported again (the import's flow facts are a grow-only set,
//   Cell('x', FlowOf(m))), so a reflection fact never makes an import again.
// - ReflectedNode(t, members, name): what ReflectionMarker marks: the type's record, the members asked for (each method a
//   body reached with unknown arguments, a virtual one a slot use, a constructor's type constructed), the fields' values
//   unknown (reflection can write them). An unknown Type asks of the types the program constructs (il2native's documented
//   difference from ILLink, which warns and keeps nothing).
// - GenericDamNode(instantiation): a generic parameter annotated with DynamicallyAccessedMembers keeps what it says of the
//   argument it is instantiated with.
namespace Il2Native.IL.Reach.Dataflow;

/// <summary>One method's type flow (Reach/TypeFlow.cs FlowFacts of each import of it).</summary>
public sealed record FlowNode(MethodDesc Method) : DepNode { public override string ToString() => "flow " + Method; }

/// <summary>A generic instantiation (a type or a method) whose definition annotates a generic parameter with DynamicallyAccessedMembers.</summary>
public sealed record GenericDamNode(TypeSystemEntity Instance) : DepNode { public override string ToString() => "generic dam " + Instance; }

/// <summary>Activator.CreateInstance(Type) and CreateInstance&lt;T&gt;() are reached (RuntimeType's CreateInstanceOfT, CreateInstanceMono,
/// CallDefaultStructConstructor, which lowering serves by a switch over the types the program constructs or takes the Type object of:
/// Lower/Activation.cs): each such type's parameterless constructor.</summary>
public sealed record ActivationNode : DepNode
{
    public static readonly ActivationNode Instance = new();
    public override string ToString() => "activation";
}

/// <summary>RuntimeHelpers.GetUninitializedObject's allocation (GetUninitializedObjectInternal) is reached: every type the program constructs or
/// takes the Type object of that it can make an object of is constructed (Lower/Activation.cs RequestActivation's first rule).</summary>
public sealed record UninitializedNode : DepNode
{
    public static readonly UninitializedNode Instance = new();
    public override string ToString() => "uninitialized objects";
}

/// <summary>The key of the set cell of a method's flow facts, one per import (Cell('x', FlowOf(m))).</summary>
public sealed record FlowOf(MethodDesc Method) { public override string ToString() => "flow of " + Method; }

/// <summary>A Type value no flow follows (Cell('y') member): any Type.</summary>
public sealed class UnknownType
{
    public static readonly UnknownType Instance = new();
    UnknownType() { }
    public override string ToString() => "unknown";
}

/// <summary>The dependency source of FlowNode, ReflectedNode, GenericDamNode and ActivationNode (and of ConstructedNode beside core's
/// MethodSource: an instantiation with annotated generic parameters), and the import facet (IImportFacet, after each import).</summary>
public sealed class ReflectionSource : IDependencySource, IImportFacet
{
    /// <summary>Every constructed type (core's MethodSource adds each; also Cell('c', base) per base and interface).</summary>
    public static readonly Cell AllConstructed = new('x', "all");
    /// <summary>The generic type definitions the program names with typeof (the candidates of a MakeGenericType on an unknown definition).</summary>
    public static readonly Cell TypeOfDefinitions = new('x', "typeof definitions");
    /// <summary>Every type the program takes the Type object of (typeof, Type.GetType(name)).</summary>
    public static readonly Cell TypeObjects = new('x', "typeof");
    /// <summary>The generic method definitions reflection can find (the candidates of a MakeGenericMethod on an unknown MethodInfo).</summary>
    public static readonly Cell ReflectedGenericMethods = new('x', "reflected generic methods");
    /// <summary>The Type objects the imports' attribute queries ask of (MethodSummary.AttributeQueryTargets), and UnknownAttributeQuery when one is not known.</summary>
    public static readonly Cell AttributeQueryTargets = new('x', "attribute query targets");
    /// <summary>The attribute types the imports' attribute queries ask for (MethodSummary.AttributeQueryTypes), and UnknownAttributeQuery when one is not known.</summary>
    public static readonly Cell AttributeQueryTypes = new('x', "attribute query types");
    /// <summary>The set member of an unknown attribute query's target or type (MethodSummary's Unknown flags).</summary>
    public const string UnknownAttributeQuery = "unknown attribute query";

    /// <summary>ReflectedNode's Members bit: the query's Type is not known (any type the program constructs; Type is object).</summary>
    public const int AnyType = 1 << 30;
    /// <summary>ReflectedNode's Members bit: one of an unknown Type's types (AnyType's expansion): the type's record only when a member matches.</summary>
    public const int FromAny = 1 << 29;
    const int IgnoreCase = 1, Instance = 4, Static = 8, Public = 16, NonPublic = 32;

    readonly IReachHost _host;
    readonly TypeSystemContext _ctx;
    /// <summary>The generic side (Generics.cs): GvmUseNode, the dictionaries and open definitions through IInstantiationSource.</summary>
    public readonly GenericsSource Generics;
    /// <summary>Where a flow could not be followed (as the rounds' warnings: "reflection: ..."), in the order found.</summary>
    public readonly ConcurrentDictionary<string, int> Warnings = new();

    /// <summary><paramref name="instantiations"/>: source (IlCompiler.MakeInstantiationSource), or null.</summary>
    public ReflectionSource(IReachHost host, TypeSystemContext ctx, IInstantiationSource? instantiations = null)
    {
        _host = host;
        _ctx = ctx;
        Generics = new GenericsSource(host, ctx, instantiations);
        FromId = null;
        if (ctx.SystemModule.GetType("System"u8, "Type"u8, throwIfNotFound: false) is { } typeType)
            foreach (var m in typeType.GetMethods()) if (m.GetName() == "FromId" && m.Signature.IsStatic && m.Signature.Length == 1) { FromId = m; break; }
    }

    /// <summary>The sources to give the engine beside MethodSource (MethodSource.Probe's sources); this object is also the facet.</summary>
    public IEnumerable<IDependencySource> Sources => [this, Generics];

    public bool Handles(DepNode n) => n is FlowNode or ReflectedNode or GenericDamNode or ActivationNode or ConstructedNode or GeneratedNode { Kind: GenKind.Activated or GenKind.TypeObject };

    public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
    {
        switch (n)
        {
            case FlowNode { Method: var m }: Flow(m, facts, sink); break;
            case ReflectedNode r: Reflected(r, facts, sink); break;
            case GenericDamNode { Instance: var x }: GenericDam(x, sink); break;
            case ActivationNode: Activation(sink); break;
            case ConstructedNode { Type: var t }: DamOf(t, "instantiation", sink); Activatable(t, sink); break;
            // (a type the program has the Type object of: in the set; reflectable (lowering's ReflectableClosure starts from the type objects);
            // Activator and GetUninitializedObject can be asked for it)
            case GeneratedNode { Kind: GenKind.TypeObject, Key: TypeDesc t }:
                sink.Add(TypeObjects, t);
                sink.Static(new GeneratedNode(GenKind.ReflectionRecord, t), "a type object");
                Activatable(t, sink);
                break;
            case GeneratedNode { Kind: GenKind.Activated, Key: TypeDesc t }: Activated(t, sink); break;
        }
    }

    /// <summary>A type the program has the Type object of (typeof, a name, MakeGenericType; lowering's NoteTypeOf): its node (GenKind.TypeObject),
    /// which adds it to the set (TypeObjects) and makes its record; the rules over the type objects are each type's own node's, woken by it alone.</summary>
    public static void TypeObject(TypeDesc t, string why, IDepSink sink) => sink.Static(new GeneratedNode(GenKind.TypeObject, t), why);

    /// <summary>The ReflectedNodes whose Type is not followed (AnyType): each type object's node reads them (Lower/GeneratorNeeds.cs), as
    /// Reflected reads the constructed types for them.</summary>
    public static readonly Cell AnyTypeQueries = new('x', "queries of a Type not followed");

    // ------------------------------------------------------------------ the facet

    public void Imported(MethodDesc m, Evaluation ev, MethodSummary s, IFactView facts, IDepSink sink)
    {
        // (the flow facts of every import of the method so far: an import never contributes less than the one before, and the
        // flow node reads their union, so what an earlier import's flow marked stays marked)
        if (s.Flow is { Any: true } fl || _flows.ContainsKey(m))
        {
            var versions = _flows.AddOrUpdate(m, _ => s.Flow is { } f0 ? [f0] : [], (_, l) => s.Flow is { Any: true } f1 && !l.Contains(f1) ? [.. l, f1] : l);
            var cell = new Cell('x', new FlowOf(m));
            foreach (var v in versions) sink.Add(cell, v);
            sink.Static(new FlowNode(m), "type flow");
        }
        // (typeof: the type's one RuntimeType, made by Type.FromId from its id: FunctionLowering's TypeOf)
        if (s.TypeObjects.Count > 0 && FromId is { } fromId)
        {
            sink.Static(new MethodNode(fromId), "typeof");
            // (the id is lowering's, not known here, but every type id is allocated below Meta.ByRef and no typeof names a by-ref
            // type: Range[0, ByRef-1], so RuntimeType.FromId's by-ref branch can fold)
            sink.Contribute(new Cell('a', fromId, 0), Val.Between(0, MetaByRef - 1));
            sink.Contribute(new Cell('u', fromId), Val.Bottom);
        }
        foreach (var t in s.TypeObjects)
        {
            // (a type object's type is reflectable: lowering's ReflectableClosure starts from the type objects)
            TypeObject(t, "typeof", sink);
            if (t.IsGenericDefinition) sink.Add(TypeOfDefinitions, t);
            DamOf(t, "typeof", sink);
        }
        foreach (var nt in s.Flow?.NamedTypes ?? []) TypeObject(nt, "Type.GetType(name)", sink);
        // (the attribute queries, as sets; the type records' factories lowering makes are declared per query by their own nodes, Lower/GeneratorNeeds.cs
        // GeneratorFacet)
        foreach (var q in s.AttributeQueryTargets) sink.Add(AttributeQueryTargets, q);
        if (s.AttributeQueryUnknownTarget) sink.Add(AttributeQueryTargets, UnknownAttributeQuery);
        foreach (var q in s.AttributeQueryTypes) sink.Add(AttributeQueryTypes, q);
        if (s.AttributeQueryUnknownType) sink.Add(AttributeQueryTypes, UnknownAttributeQuery);
        // (the activation switch is expanded where it is called; MethodSource gives its return fact, Bottom, as every intrinsic's)
        foreach (var c in s.Intrinsics) if (IsActivation(c)) sink.Static(ActivationNode.Instance, "Activator");
        if (!s_noScanUninitialized && m.GetName() == "GetUninitializedObjectInternal" && m.OwningType is MetadataType rh && rh.Module == _ctx.SystemModule && rh.GetName() == "RuntimeHelpers")
            sink.Static(UninitializedNode.Instance, "GetUninitializedObject");
        DamOf(m, "instantiation", sink);
        DamOf(m.OwningType, "instantiation", sink);
        foreach (var t in s.Constructs) DamOf(t, "instantiation", sink);
        foreach (var c in s.Calls) { DamOf(c, "instantiation", sink); DamOf(c.OwningType, "instantiation", sink); }
        Generics.Imported(m, ev, s, facts, sink);
    }

    /// <summary>A method reached other than by a call an import saw (here: by reflection): Cell('u', m) = Bottom, as MethodSource's Unknown.</summary>
    static void Indirect(MethodDesc m, IDepSink sink) => sink.Contribute(new Cell('u', m), Val.Bottom);

    void DamOf(TypeSystemEntity x, string why, IDepSink sink)
    {
        if (DamMasks(x) != null) sink.Static(new GenericDamNode(x), why);
    }

    // ------------------------------------------------------------------ Type values

    /// <summary>A Type flow's value under the facts as they stand: the types it can be, and whether it can be any.</summary>
    sealed class TypeValue
    {
        public readonly HashSet<TypeDesc> Types = [];
        public bool Unknown;
        public void Add(TypeValue o) { Types.UnionWith(o.Types); Unknown |= o.Unknown; }
    }

    TypeValue Eval(FlowExpr e, IFactView f)
    {
        var v = new TypeValue { Unknown = e.Unknown };
        v.Types.UnionWith(e.Types);
        foreach (var st in e.Instances) foreach (var t in Derived(st, f)) v.Types.Add(t);
        // (an object argument's types: its static type's cone, as the rounds' fallback before the type sets)
        foreach (var (_, _, type) in e.ObjectRefs)
            if (type is { } st) foreach (var t in Derived(st, f)) v.Types.Add(t);
            else v.Unknown = true;
        foreach (var l in e.Locs)
            foreach (var x in f.Set(new Cell('y', l)))
                if (x is TypeDesc t) v.Types.Add(t); else v.Unknown = true;
        foreach (var b in e.BaseOf)
        {
            var bv = Eval(b, f);
            v.Unknown |= bv.Unknown;
            foreach (var t in bv.Types) if (t.BaseType is { } bt) v.Types.Add(bt);
        }
        foreach (var (recv, name) in e.Interfaces)
        {
            var rv = Eval(recv, f);
            v.Unknown |= rv.Unknown;
            foreach (var t in rv.Types)
                foreach (var it in t.RuntimeInterfaces)
                    if (name == null || InterfaceNamed(it, name)) v.Types.Add(it);
        }
        foreach (var mk in e.Makes) v.Add(MakeTypes(mk, f));
        return v;
    }

    /// <summary>The types an object of a static type can be: the constructed types that are it or derive from it (Cell('c', st)).</summary>
    static IEnumerable<TypeDesc> Derived(TypeDesc st, IFactView f)
    {
        if (st is ParameterizedType) { if (f.IsConstructed(st)) yield return st; yield break; }
        foreach (var x in f.Set(new Cell('c', st)))
            if (x is TypeDesc t && (t == st || t is not ParameterizedType && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !t.IsCanonicalSubtype(CanonicalFormKind.Any)))
                yield return t;
    }

    static bool InterfaceNamed(TypeDesc it, string name)
    {
        if (it is not MetadataType m) return false;
        var def = (MetadataType)m.GetTypeDefinition();
        string simple = def.GetName(), full = def.GetNamespace().Length > 0 ? def.GetNamespace() + "." + simple : simple;
        return string.Equals(name.Contains('.') ? full : simple, name, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The types a MakeGenericType makes: each definition the receiver can be over each combination of the arguments (at most
    /// 64); unknown when the definition or an argument is not followed.</summary>
    TypeValue MakeTypes(FlowMake mk, IFactView f)
    {
        var v = new TypeValue();
        if (mk.Def == null) return v;
        var defs = Eval(mk.Def, f);
        var args = ArgValues(mk.Args, f);
        v.Unknown = defs.Unknown || args == null;
        if (args == null) return v;
        foreach (var def in ByName(defs.Types))
        {
            if (!def.IsGenericDefinition || def.Instantiation.Length != args.Count) continue;
            foreach (var combo in Combos(args))
                if (MakeType(def, combo) is { } made) v.Types.Add(made);
        }
        return v;
    }

    List<TypeValue>? ArgValues(FlowExpr[]? args, IFactView f)
    {
        if (args == null) return null;
        var r = new List<TypeValue>();
        foreach (var a in args)
        {
            var v = Eval(a, f);
            if (v.Unknown) return null;
            r.Add(v);
        }
        return r;
    }

    /// <summary>The types by name, a stable sort: equal names keep the set's order, as OrderBy keeps them. A type's name is made once
    /// (_names; ToString of a type is a function of the type). The sort moves the positions (ints) and compares the names they
    /// index: a sort of (name, position, type) tuples wrote two references a move, and the flows of the large Type sets (f449's
    /// Dictionary<Type, Type>.AddRange, EnumerableRewriter) sorted them at every processing, the engine's longest items at its
    /// end. The same order: names, then positions.</summary>
    List<TypeDesc> ByName(ICollection<TypeDesc> types)
    {
        int n = types.Count;
        if (n == 0) return [];
        if (n == 1) { foreach (var t in types) return [t]; }
        var s = t_byName ??= new ByNameScratch();
        if (s.Pos.Length < n) { s.Pos = new int[Math.Max(n, 64)]; s.Names = new string[s.Pos.Length]; s.Types = new TypeDesc[s.Pos.Length]; }
        int i = 0;
        foreach (var t in types) { s.Names[i] = _names.GetOrAdd(t, s_typeName); s.Types[i] = t; s.Pos[i] = i; i++; }
        Array.Sort(s.Pos, 0, i, s);
        var l = new List<TypeDesc>(i);
        for (int k = 0; k < i; k++) l.Add(s.Types[s.Pos[k]]);
        Array.Clear(s.Names, 0, i); Array.Clear(s.Types, 0, i);
        return l;
    }

    /// <summary>The thread's arrays of ByName, and its order of positions: by name, then by position.</summary>
    sealed class ByNameScratch : IComparer<int>
    {
        public int[] Pos = [];
        public string[] Names = [];
        public TypeDesc[] Types = [];
        public int Compare(int a, int b) => string.CompareOrdinal(Names[a], Names[b]) is var c && c != 0 ? c : a.CompareTo(b);
    }
    [ThreadStatic] static ByNameScratch? t_byName;
    readonly ConcurrentDictionary<TypeDesc, string> _names = new();
    /// <summary>An annotated place's reason, "annotated " and its owner, made once per owner.</summary>
    readonly ConcurrentDictionary<object, string> _annotated = new();
    static readonly Func<object, string> s_annotated = static o => "annotated " + o;
    static readonly Func<TypeDesc, string> s_typeName = static t => t.ToString()!;

    /// <summary>The trace's text of a make's arguments.</summary>
    string ArgsText(FlowExpr[] args, IFactView f)
    {
        var parts = new List<string>(args.Length);
        foreach (var x in args) parts.Add((Eval(x, f).Unknown ? "unknown " : "") + string.Join(",", Eval(x, f).Types));
        return string.Join(" ; ", parts);
    }

    /// <summary>Whether an instantiation has a signature variable (a generic parameter counts as one).</summary>
    static bool HasSignatureVariables(Instantiation inst)
    {
        for (int i = 0; i < inst.Length; i++) if (inst[i].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return true;
        return false;
    }

    /// <summary>The type's first method of that name, or null (no type, or none).</summary>
    static MethodDesc? MethodNamed(TypeDesc? t, string name)
    {
        if (t == null) return null;
        foreach (var m in t.GetMethods()) if (m.GetName() == name) return m;
        return null;
    }

    IEnumerable<TypeDesc[]> Combos(List<TypeValue> args)
    {
        var sets = new List<TypeDesc[]>(args.Count);
        foreach (var a in args)
        {
            var ok = new List<TypeDesc>();
            foreach (var t in a.Types)
                if (!t.IsByRef && !t.IsPointer && !t.IsFunctionPointer && !t.IsVoid
                    && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && t is not DefType { IsByRefLike: true }) ok.Add(t);
            var sorted = ByName(ok);
            if (sorted.Count == 0) yield break;
            sets.Add(sorted.ToArray());
        }
        var idx = new int[sets.Count];
        for (int made = 0; made < 64; made++)
        {
            var combo = new TypeDesc[sets.Count];
            for (int i = 0; i < combo.Length; i++) combo[i] = sets[i][idx[i]];
            yield return combo;
            int k = sets.Count - 1;
            while (k >= 0 && ++idx[k] == sets[k].Length) idx[k--] = 0;
            if (k < 0) yield break;
        }
    }

    /// <summary>A generic definition over arguments, when the arguments meet its constraints (as MakeGenericType answers; else it throws).</summary>
    static TypeDesc? MakeType(TypeDesc d, TypeDesc[] a) => d is MetadataType md && md.Instantiation.Length == a.Length && md.IsGenericDefinition && md.GetTypeDefinition() == md
        && md.Context.GetInstantiatedType(md, new Instantiation(a)) is var t && t.CheckConstraints() ? t : null;

    static MethodDesc? MakeMethod(MethodDesc d, TypeDesc[] a) => d.IsGenericMethodDefinition && d.Instantiation.Length == a.Length
        && d.Context.GetInstantiatedMethod(d, new Instantiation(a)) is var m && m.CheckConstraints() ? m : null;

    // ------------------------------------------------------------------ FlowNode

    void Flow(MethodDesc m, IFactView f, IDepSink sink)
    {
        // (a Type parameter of a method reached other than by the calls seen: any Type, unless the annotation promises its callers)
        bool indirect = f.Value(new Cell('u', m)).State == Val.S.Bottom;
        if (indirect)
        {
            int n = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
            for (int i = 0; i < n; i++)
            {
                var pt = i == 0 && !m.Signature.IsStatic ? m.OwningType : m.Signature[i - (m.Signature.IsStatic ? 0 : 1)];
                var l = new FlowLoc(m, i);
                if (FlowBuilder.IsTypeObject(pt) && Annotation(l) == 0) sink.Add(new Cell('y', l), UnknownType.Instance);
            }
        }
        foreach (FlowFacts ff in f.Set(new Cell('x', new FlowOf(m))))
        {
            if (s_trace) Console.Error.WriteLine($"flow of {m}: {ff}");
            foreach (var (dst, src, caller) in ff.Edges)
            {
                var v = Eval(src, f);
                var cell = new Cell('y', dst);
                foreach (var t in ByName(v.Types)) sink.Add(cell, t);
                if (v.Unknown) sink.Add(cell, UnknownType.Instance);
                int mask = Annotation(dst);
                if (mask == 0) continue;
                // (an annotated place: the types it can hold keep what it says; an argument that cannot be followed into it, the
                // members of the types the program constructs, as the rounds do)
                var annotated = _annotated.GetOrAdd(dst.Owner, s_annotated);
                foreach (var x in f.Set(cell))
                    if (x is TypeDesc t) Dam(t, mask, annotated, sink);
                if (v.Unknown && !(caller.OwningType is MetadataType cm && cm.Module == cm.Context.SystemModule))
                {
                    Warn($"{caller}: an argument for {dst.Owner} cannot be followed, and it is annotated for reflection; the members of the types the program constructs are kept");
                    Dam(null, mask, "unfollowed argument for " + dst.Owner, sink);
                }
            }
            foreach (var sk in ff.Sinks)
            {
                var v = Eval(sk.Receiver, f);
                int members = Members(sk.Kind, sk.Scope, sk.Arity);
                foreach (var t in ByName(v.Types))
                    sink.Static(new ReflectedNode(t, members, sk.Name), sk.Site);
                if (v.Unknown && !sk.Lib)
                {
                    Warn(sk.Site + ": the Type it asks of cannot be followed; the members of the types the program constructs are kept");
                    sink.Static(new ReflectedNode(Object, members | AnyType, sk.Name), sk.Site);
                }
            }
            foreach (var mk in ff.Makes) Make(mk, f, sink);
        }
    }

    TypeDesc Object => _ctx.GetWellKnownType(WellKnownType.Object);
    /// <summary>Il2Native.Runtime.Meta.ByRef (the IL CoreLib's Boundary/Meta.cs): the bit of a by-ref type's id.</summary>
    const int MetaByRef = 0x40000000;
    /// <summary>Type.FromId (null: none in this CoreLib).</summary>
    readonly MethodDesc? FromId;

    void Warn(string w) { if (Warnings.TryAdd(w, 1) && s_trace) Console.Error.WriteLine("reflection: " + w); }

    static readonly bool s_trace = Environment.GetEnvironmentVariable("IL2NATIVE_MEMBERS_TRACE") == "1";

    /// <summary>A MakeGenericType or MakeGenericMethod call: what it makes (its record, a made method's body with unknown arguments),
    /// and where the definition is known but the arguments are not, the open definition (shared code serves any arguments).</summary>
    void Make(FlowMake mk, IFactView f, IDepSink sink)
    {
        if (mk.Method == null)
        {
            var made = MakeTypes(mk, f);
            if (s_trace) Console.Error.WriteLine($"make {mk.Site}: def {(mk.Def == null ? "?" : string.Join(",", Eval(mk.Def, f).Types))} args {(mk.Args == null ? "?" : ArgsText(mk.Args, f))} -> {string.Join(",", made.Types)}{(made.Unknown ? " unknown" : "")}");
            foreach (var t in ByName(made.Types))
            {
                TypeObject(t, "MakeGenericType", sink);
                DamOf(t, "MakeGenericType", sink);
            }
            if (!made.Unknown || mk.Def == null) return;
            var defs = Eval(mk.Def, f);
            foreach (var d in ByName(defs.Types))
                if (d.IsGenericDefinition && !d.IsInterface) sink.Static(new OpenGenericNode(d), "MakeGenericType of arguments not followed");
            // (the definition not followed either: any generic definition the program names with typeof)
            if (defs.Unknown)
                foreach (TypeDesc d in f.Set(TypeOfDefinitions))
                    if (d is MetadataType { IsInterface: false, IsValueType: false }) sink.Static(new OpenGenericNode(d), "MakeGenericType of a definition not followed");
            if (!mk.Lib) Warn(mk.Site + ": the generic type or its arguments cannot be followed; only the instances the program makes exist");
            return;
        }
        var args = ArgValues(mk.Args, f);
        bool unknown = mk.Method.Unknown || args == null;
        foreach (var (receiver, name, scope) in mk.Method.Sources)
        {
            var rv = Eval(receiver, f);
            unknown |= rv.Unknown;
            foreach (var t in ByName(rv.Types))
                foreach (var def in GenericMethodsOf(t, name, scope))
                {
                    if ((unknown || args == null) && name != null && def.Instantiation.Length == (mk.Args?.Length ?? def.Instantiation.Length))
                        sink.Static(new OpenGenericNode(def), "MakeGenericMethod of arguments not followed");
                    if (args == null || def.Instantiation.Length != args.Count) continue;
                    foreach (var combo in Combos(args))
                        if (MakeMethod(def, combo) is { } made) Invocable(made, "MakeGenericMethod", sink);
                }
        }
        // (a MethodInfo not followed: any generic method reflection can find)
        if ((mk.Method.Unknown || mk.Method.Sources.Count == 0) && !mk.Lib)
            foreach (MethodDesc d in f.Set(ReflectedGenericMethods)) sink.Static(new OpenGenericNode(d), "MakeGenericMethod on a MethodInfo not followed");
        if (unknown && !mk.Lib) Warn(mk.Site + ": the generic method or its arguments cannot be followed; only the instances the program makes exist");
    }

    static IEnumerable<MethodDesc> GenericMethodsOf(TypeDesc t, string? name, int scope)
    {
        if (t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) yield break;
        for (TypeDesc? b = t; b != null; b = b.BaseType)
            foreach (var m in b.GetMethods())
            {
                if (!m.IsGenericMethodDefinition) continue;
                if (name != null && !string.Equals(m.GetName(), name, (scope & IgnoreCase) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) continue;
                if (((m.Signature.IsStatic ? Static : Instance) & scope) == 0 || ((IsPublic(m) ? Public : NonPublic) & scope) == 0) continue;
                yield return m;
            }
    }

    // ------------------------------------------------------------------ ReflectedNode: ILLink's ReflectionMarker

    /// <summary>ReflectedNode's Members: the kind (bits 0-3), the binding scope (bits 4-11, as MemberQuery.Scope), the constructors'
    /// parameter count plus one (bits 12-19; 0: any), and AnyType.</summary>
    public static int Members(QKind kind, int scope, int arity = -1) => (int)kind | (scope & 0xff) << 4 | (Math.Clamp(arity + 1, 0, 0xff) << 12);
    public static (QKind Kind, int Scope, int Arity, bool Any) Decode(int members) => ((QKind)(members & 0xf), members >> 4 & 0xff, (members >> 12 & 0xff) - 1, (members & AnyType) != 0);

    /// <summary>A DynamicallyAccessedMemberTypes mask's queries of a type (null: any type the program constructs), as ReflectedNodes.</summary>
    void Dam(TypeDesc? t, int mask, string why, IDepSink sink)
    {
        FlowSolver.DamQueries(t, mask, q =>
        {
            int members = Members(q.Kind, q.Scope, q.Arity);
            sink.Static(t == null ? new ReflectedNode(Object, members | AnyType, q.Name) : new ReflectedNode(t, members, q.Name), why);
        });
    }

    void Reflected(ReflectedNode r, IFactView f, IDepSink sink)
    {
        var (kind, scope, arity, any) = Decode(r.Members);
        if (any)
        {
            // (and each type the program has the Type object of, by that type's node, Lower/GeneratorNeeds.cs TypeObjectNeeds)
            sink.Add(AnyTypeQueries, r);
            // (a Type not followed: each type the program constructs; a framework type only for a named member or constructors, as the rounds)
            foreach (var x in f.Set(AllConstructed))
                if (x is MetadataType t && !t.IsGenericDefinition && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
                    && !t.IsCanonicalSubtype(CanonicalFormKind.Any) && (r.Name != null || kind == QKind.Ctor || !IsFramework(t)))
                    sink.Static(new ReflectedNode(t, r.Members & ~AnyType | FromAny, r.Name), "reflection of a Type not followed");
            // (a type made at run time (MakeGenericType over a Type looked up by name) runs its canonical template's code: the template's
            // members are reflected as the made type's are, their arguments and fields unknown, with no record of the template's own
            // (f178: Box<__Canon>.Set called only by MethodInfo.Invoke, its _value folded to null). IL2NATIVE_NO_REFLECT_CANON=1: not)
            if (!s_noReflectCanon)
                foreach (var x in f.Set(AllConstructed))
                    if (x is MetadataType t && !t.IsGenericDefinition && t.IsCanonicalSubtype(CanonicalFormKind.Any) && (r.Name != null || kind == QKind.Ctor || !IsFramework(t)))
                    {
                        int m0 = 0;
                        Reflect(new ReflectedNode(t, r.Members & ~AnyType | FromAny, r.Name), t, kind, scope, arity, sink, ref m0);
                    }
            if (kind == QKind.Array)
                foreach (var x in f.Set(AllConstructed))
                    if (x is TypeDesc { IsEnum: true } et) sink.Static(new ConstructedNode(et.MakeArrayType()), "Enum.GetValues of a Type not followed");
            return;
        }
        var type = r.Type;
        // (a generic definition: its record only, which lowering lists for the framework instances' definitions (MemberRecords.cs
        // RequestMemberRecords, the runtime binder's lookups): its members' entries, with no thunks and no bodies (Reflect's definition case))
        if (type.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && !(type.IsGenericDefinition && type is MetadataType)) return;
        int matched = 0;
        Reflect(r, type, kind, scope, arity, sink, ref matched);
        if ((r.Members & FromAny) == 0 || matched > 0) sink.Static(new GeneratedNode(GenKind.ReflectionRecord, type), "reflected");
    }

    void Reflect(ReflectedNode r, TypeDesc type, QKind kind, int scope, int arity, IDepSink sink, ref int matched)
    {
        if (kind == QKind.Array)
        {
            if (type.IsEnum) { sink.Static(new ConstructedNode(type.MakeArrayType()), "Enum.GetValues"); matched++; }
            return;
        }
        if (type is not MetadataType mt) return;
        // (a generic definition's record lists entries alone: their types and attributes, RecordedMemberNeeds; nothing of it runs)
        bool def = type.IsGenericDefinition;
        bool Named(string name) => r.Name == null || string.Equals(r.Name, name, (scope & IgnoreCase) != 0 ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        bool InScope(bool isStatic, bool isPublic) => ((isStatic ? Static : Instance) & scope) != 0 && ((isPublic ? Public : NonPublic) & scope) != 0;
        bool want(QKind k) => kind == k || kind == QKind.Member;

        if (want(QKind.Ctor))
            foreach (var c in mt.GetMethods())
                if (c.IsConstructor && !c.Signature.IsStatic && InScope(false, IsPublic(c)) && (arity < 0 || c.Signature.Length == arity) && (r.Name == null || r.Name == ".ctor" || kind == QKind.Member && Named(".ctor")))
                {
                    matched++;
                    if (def) { _host.RecordedMemberNeeds(c, sink); continue; }
                    if (!mt.IsAbstract && !mt.IsInterface) sink.Static(new ConstructedNode(mt), "reflected constructor");
                    Invocable(c, "reflected constructor", sink);
                }
        // (the members of the type and of its bases: more than BindingFlags gives without FlattenHierarchy, never fewer)
        for (var b = mt; b != null; b = b.BaseType as MetadataType)
        {
            if (want(QKind.Method))
                foreach (var m in b.GetMethods())
                {
                    if (m.IsConstructor || m.IsStaticConstructor || !Named(m.GetName()) || !InScope(m.Signature.IsStatic, IsPublic(m))) continue;
                    matched++;
                    _host.RecordedMemberNeeds(m, sink);
                    if (def) continue;
                    if (m.IsGenericMethodDefinition) { sink.Add(ReflectedGenericMethods, m); continue; }
                    Invocable(m, "reflected method", sink);
                }
            if (want(QKind.Field))
                foreach (var fd in b.GetFields())
                {
                    if (!Named(fd.GetName()) || !InScope(fd.IsStatic, IsPublic(fd))) continue;
                    _host.RecordedMemberNeeds(fd, sink);
                    if (def) { matched++; continue; }
                    // (the record's get and set thunk, which lowering makes once FieldInfo's GetValue or SetValue is reached: marked with them)
                    if (_host.ReflectionThunkOf(fd) is { } fthunk) foreach (var fi in FieldInvokers()) sink.Conditional(fi, new MethodNode(fthunk), "reflected field (its thunk)");
                    if (fd.IsLiteral) continue;
                    matched++;
                    // (FieldInfo.SetValue writes it: its value is not known)
                    if (fd.IsStatic) { sink.Contribute(new Cell('w', fd), Val.Bottom); sink.Contribute(new Cell('w', fd.GetTypicalFieldDefinition()), Val.Bottom); sink.Static(new InitNode(fd.OwningType), "reflected static field"); }
                    else sink.Contribute(new Cell('f', fd), Val.Bottom);
                }
            if (want(QKind.Property) && b.GetTypeDefinition() is EcmaType pe)
            {
                var md = pe.MetadataReader;
                foreach (var ph in md.GetTypeDefinition(pe.Handle).GetProperties())
                {
                    var p = md.GetPropertyDefinition(ph);
                    if (!Named(md.GetString(p.Name))) continue;
                    var acc = p.GetAccessors();
                    // (a property in scope by any accessor is listed with both (MembersOf's PropRecord): GetSetMethod(true) gives a non-public one)
                    var get = acc.Getter.IsNil ? null : Accessor(b, pe, acc.Getter);
                    var set = acc.Setter.IsNil ? null : Accessor(b, pe, acc.Setter);
                    if (!(get != null && InScope(get.Signature.IsStatic, IsPublic(get)) || set != null && InScope(set.Signature.IsStatic, IsPublic(set)))) continue;
                    if (get != null) { if (def) _host.RecordedMemberNeeds(get, sink); else Invocable(get, "reflected property", sink); matched++; }
                    if (set != null) { if (def) _host.RecordedMemberNeeds(set, sink); else Invocable(set, "reflected property", sink); matched++; }
                }
            }
            if (want(QKind.Event) && b.GetTypeDefinition() is EcmaType ee)
            {
                var md = ee.MetadataReader;
                foreach (var eh in md.GetTypeDefinition(ee.Handle).GetEvents())
                {
                    var ev = md.GetEventDefinition(eh);
                    if (!Named(md.GetString(ev.Name))) continue;
                    var acc = ev.GetAccessors();
                    foreach (var ah in new[] { acc.Adder, acc.Remover, acc.Raiser })
                        if (!ah.IsNil && Accessor(b, ee, ah) is { } am && InScope(am.Signature.IsStatic, IsPublic(am))) { if (def) _host.RecordedMemberNeeds(am, sink); else Invocable(am, "reflected event", sink); matched++; }
                }
            }
            if (want(QKind.Nested) && b == mt)
                foreach (var nt in mt.GetNestedTypes())
                    // (GetNestedType hands out the nested type's Type object: Activator and GetUninitializedObject can be asked for it)
                    if (!def && !nt.IsGenericDefinition && Named(nt.GetName())) { TypeObject(nt, "reflected nested type", sink); matched++; }
        }
    }

    /// <summary>A property's or event's accessor on the (possibly instantiated) type.</summary>
    static MethodDesc? Accessor(MetadataType owner, EcmaType def, System.Reflection.Metadata.MethodDefinitionHandle h)
    {
        if (def.Module.GetObject(h, NotFoundBehavior.ReturnNull) is not MethodDesc m) return null;
        return owner == def ? m : owner.Context.GetMethodForInstantiatedType(m, (InstantiatedType)owner);
    }

    /// <summary>A method reflection can call (MethodBase.Invoke, a property's GetValue): its body reached with unknown arguments; a
    /// virtual one dispatched; a static one starting its type's initializer.</summary>
    void Invocable(MethodDesc m, string why, IDepSink sink)
    {
        // (its record entry's types: a constructor's, a property's or an event's accessor's, a method's)
        _host.RecordedMemberNeeds(m, sink);
        if (HasSignatureVariables(m.Instantiation) || m.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return;
        // (a reflected member's body is called only through its record's invoke thunk, which RuntimeMethodInfo.InternalInvoke (a
        // constructor's: RuntimeConstructorInfo.InternalInvoke) alone reads: MethodInfo.Invoke, CreateDelegate's binding and
        // PropertyInfo.GetValue all go through it, and lowering makes the thunk only once it is reached (MemberRecords.InvokerReached).
        // So the body and its slot are needed once the invoker is marked too; Activator keeps its own path. IL2NATIVE_NO_REFLECT_INVOKER_GATE=1: always)
        var invoker = why == "Activator" ? null : InvokerOf(m.IsConstructor);
        void Need(DepNode target) { if (invoker != null) sink.Conditional(invoker, target, why); else sink.Static(target, why); }
        if (!m.IsAbstract) Need(new MethodNode(m));
        // (the record's invoke thunk, which lowering makes once the invoker is reached: marked with it, so lowering asks for nothing new)
        if (invoker != null && _host.ReflectionThunkOf(m) is { } thunk) sink.Conditional(invoker, new MethodNode(thunk), why + " (its invoke thunk)");
        // (MethodHandle.GetFunctionPointer gives the method's own function, for a calli: the body is needed once it is marked too, Lower/MethodPointers.cs)
        if (!m.IsAbstract && invoker != null) foreach (var p in PointerGetters()) sink.Conditional(p, new MethodNode(m), why + " (its function pointer)");
        if (m.IsVirtual && !m.IsFinal && !m.OwningType.IsSealed()) Need(new SlotUseNode(m));
        // (Invoke and CreateDelegate dispatch a virtual method: every implementation of its slot gets arguments no recorded call
        // holds, so the slot's dispatch facts are unknown: Cell('v', slot) Bottom, values' DispatchFacts.Unknown)
        if (m.IsVirtual)
        {
            sink.Contribute(new Cell('v', m), Val.Bottom);
            if (!m.OwningType.IsInterface && MetadataVirtualMethodAlgorithm.FindSlotDefiningMethodForVirtualMethod(m) is { } def && def != m)
                sink.Contribute(new Cell('v', def), Val.Bottom);
        }
        if (m.Signature.IsStatic || m.IsConstructor) sink.Static(new InitNode(m.OwningType), why);
        int n = m.Signature.Length + (m.Signature.IsStatic ? 0 : 1);
        for (int i = 0; i < n; i++) sink.Contribute(new Cell('a', m, i), Val.Bottom);
        // (the value behind a value type's receiver, which a primitive's method reads: values' DispatchFacts.UnknownReceiver)
        if (!m.Signature.IsStatic && m.OwningType.IsValueType) sink.Contribute(new Cell('a', m, -1), Val.Bottom);
        Indirect(m, sink);
    }

    static readonly bool s_noReflectCanon = System.Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFLECT_CANON") == "1";
    static readonly bool s_noInvokerGate = System.Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFLECT_INVOKER_GATE") == "1";
    MethodNode? _methodInvoker, _ctorInvoker;
    List<MethodNode>? _fieldInvokers;

    /// <summary>RuntimeFieldInfo's GetValueInternal and SetValueInternal (MemberRecords.InvokerReached's for a field's thunk).</summary>
    List<MethodNode> FieldInvokers()
    {
        lock (_invokersLock)
        {
            if (_fieldInvokers != null) return _fieldInvokers;
            var l = new List<MethodNode>();
            if (_ctx.SystemModule.GetType("System.Reflection"u8, "RuntimeFieldInfo"u8, throwIfNotFound: false) is MetadataType t)
                foreach (var x in t.GetMethods()) if (x.GetName() is "GetValueInternal" or "SetValueInternal") l.Add(new MethodNode(x));
            return _fieldInvokers = l;
        }
    }
    bool _invokersFound;
    List<MethodNode>? _pointerGetters;

    /// <summary>CoreLib's RuntimeMethodHandle.GetFunctionPointer and GetNativeCode (the static ones that read a handle).</summary>
    List<MethodNode> PointerGetters()
    {
        lock (_invokersLock)
        {
            if (_pointerGetters != null) return _pointerGetters;
            var l = new List<MethodNode>();
            if (_ctx.SystemModule.GetType("System"u8, "RuntimeMethodHandle"u8, throwIfNotFound: false) is MetadataType t)
                foreach (var x in t.GetMethods())
                    if (x.Signature.IsStatic && x.GetName() is "GetFunctionPointer" or "GetNativeCode") l.Add(new MethodNode(x));
            return _pointerGetters = l;
        }
    }
    readonly object _invokersLock = new();

    /// <summary>The node of the invoker that calls a reflected method's (a constructor's) thunk, or null: no gate (the switch, or
    /// CoreLib has no such method).</summary>
    MethodNode? InvokerOf(bool ctor)
    {
        if (s_noInvokerGate) return null;
        lock (_invokersLock)
        {
            if (!_invokersFound)
            {
                _invokersFound = true;
                _methodInvoker = Find("RuntimeMethodInfo"u8);
                _ctorInvoker = Find("RuntimeConstructorInfo"u8);
            }
        }
        return ctor ? _ctorInvoker : _methodInvoker;
        MethodNode? Find(System.ReadOnlySpan<byte> type)
        {
            if (_ctx.SystemModule.GetType("System.Reflection"u8, type, throwIfNotFound: false) is not MetadataType t) return null;
            MethodNode? found = null;
            foreach (var x in t.GetMethods())
                if (x.GetName() == "InternalInvoke") { if (found != null) return null; found = new MethodNode(x); }
            return found;
        }
    }

    static bool IsPublic(MethodDesc m) => m.GetTypicalMethodDefinition() is EcmaMethod em && (em.Attributes & System.Reflection.MethodAttributes.MemberAccessMask) == System.Reflection.MethodAttributes.Public;
    static bool IsPublic(FieldDesc f) => f.GetTypicalFieldDefinition() is EcmaField ef && (ef.Attributes & System.Reflection.FieldAttributes.FieldAccessMask) == System.Reflection.FieldAttributes.Public;
    static bool IsFramework(MetadataType t) => t.Module is EcmaModule em && (em == em.Context.SystemModule || (em.Assembly.GetName().Name ?? "") is var n && (n.StartsWith("System.", StringComparison.Ordinal) || n.StartsWith("Microsoft.", StringComparison.Ordinal) || n is "System" or "mscorlib" or "netstandard"));

    // ------------------------------------------------------------------ Activator

    static bool IsActivation(MethodDesc m) => m.OwningType is MetadataType { Name: var _ } ot && ot.GetName() == "RuntimeType" && ot.GetNamespace() == "System"
        && ot.Module == ot.Context.SystemModule && m.GetName() is "CreateInstanceOfT" or "CreateInstanceMono" or "CallDefaultStructConstructor";

    /// <summary>Lower/Activation.cs's switch, as dependencies: the helpers that throw what CoreCLR throws and the Type's id; each type's case is
    /// the type's own node's (Activatable), conditional on this one.</summary>
    void Activation(IDepSink sink)
    {
        foreach (var name in new[] { "CannotCreate", "InvocationFailed" })
            if (MethodNamed(_ctx.SystemModule.GetType("Il2Native.Runtime"u8, "ThrowHelpers"u8, throwIfNotFound: false), name) is { } h)
            {
                sink.Static(new MethodNode(h), "Activator");
                int n = h.Signature.Length;
                for (int i = 0; i < n; i++) sink.Contribute(new Cell('a', h, i), Val.Bottom);
                Indirect(h, sink);
            }
        // (the switch takes the Type's id: RuntimeType.get_TypeId on the Type it is given, whatever that Type is)
        if (MethodNamed(_ctx.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false), "get_TypeId") is { } typeId)
            Invocable(typeId, "Activator", sink);
    }

    static readonly bool s_noScanUninitialized = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_UNINITIALIZED") == "1";

    /// <summary>A type the program constructs or has the Type object of: once Activator is reached, its case of the switch (when it has one,
    /// Lower/Activation.cs ActivatorMakes); once GetUninitializedObject is, its object (UninitializedMakes). The rules lowering's
    /// RequestActivation reads, per type: no node reads the set of every type.</summary>
    static void Activatable(TypeDesc t, IDepSink sink)
    {
        if (Il2Native.IL.Lower.IlCompiler.ActivatorMakes(t, out _)) sink.Conditional(ActivationNode.Instance, new GeneratedNode(GenKind.Activated, t), "Activator");
        if (!s_noScanUninitialized && Il2Native.IL.Lower.IlCompiler.UninitializedMakes(t)) sink.Conditional(UninitializedNode.Instance, new ConstructedNode(t), "GetUninitializedObject");
    }

    /// <summary>Activator's case of a type: the object made, its parameterless constructor called with the switch's arguments.</summary>
    void Activated(TypeDesc t, IDepSink sink)
    {
        if (!Il2Native.IL.Lower.IlCompiler.ActivatorMakes(t, out var ctor)) return;
        sink.Static(new ConstructedNode(t), "Activator");
        if (ctor != null) Invocable(ctor, "Activator", sink);
    }

    // ------------------------------------------------------------------ DAM on generic parameters

    readonly ConcurrentDictionary<TypeSystemEntity, int[]?> _masks = new();
    /// <summary>Each method's flow facts, one per import that had any, in the order made.</summary>
    readonly ConcurrentDictionary<MethodDesc, FlowFacts[]> _flows = new();

    /// <summary>The DynamicallyAccessedMembers masks of an instantiation's generic parameters (null: none annotated, or not an instantiation).</summary>
    internal int[]? DamMasks(TypeSystemEntity x)
    {
        switch (x)
        {
            case MetadataType { HasInstantiation: true, IsGenericDefinition: false } t when !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true):
                return _masks.GetOrAdd(t.GetTypeDefinition(), d => d is EcmaType et ? MasksOf(et.Module, et.MetadataReader.GetTypeDefinition(et.Handle).GetGenericParameters()) : null);
            case MethodDesc { HasInstantiation: true, IsGenericMethodDefinition: false } m when m.GetMethodDefinition() is EcmaMethod em
                && !HasSignatureVariables(m.Instantiation):
                return _masks.GetOrAdd(em, _ => MasksOf(em.Module, em.MetadataReader.GetMethodDefinition(em.Handle).GetGenericParameters()));
        }
        return null;
    }

    static int[]? MasksOf(EcmaModule module, System.Reflection.Metadata.GenericParameterHandleCollection ps)
    {
        int[]? r = null;
        var md = module.MetadataReader;
        foreach (var h in ps)
        {
            var gp = md.GetGenericParameter(h);
            int mask = FlowSolver.MaskOf(module, gp.GetCustomAttributes());
            if (mask == 0) continue;
            r ??= new int[ps.Count];
            r[gp.Index] = mask;
        }
        return r;
    }

    void GenericDam(TypeSystemEntity x, IDepSink sink)
    {
        if (DamMasks(x) is not { } masks) return;
        var inst = x is TypeDesc t ? t.Instantiation : ((MethodDesc)x).Instantiation;
        for (int i = 0; i < masks.Length && i < inst.Length; i++)
            // (a canonical argument stands for any type, made ones included: the queries of any type, never those of __Canon)
            if (masks[i] != 0) Dam(GenericsSource.Canonical(inst[i]) ? null : inst[i], masks[i], "annotated generic parameter of " + x, sink);
    }

    // ------------------------------------------------------------------ annotations

    readonly ConcurrentDictionary<FlowLoc, int> _annotations = new();
    int Annotation(FlowLoc l) => _annotations.GetOrAdd(l, FlowSolver.Annotation);
}

static class TypeDescSealed
{
    public static bool IsSealed(this TypeDesc t) => t is MetadataType { IsSealed: true } || t.IsValueType;
}
