#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Types;
using Internal.TypeSystem;

// What shared canonical code needs, declared to the whole-program fixed point:
// the one implementation of IInstantiationSource. After NativeAOT's GenericLookupResult dependencies (dotnet/runtime
// src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/GenericLookupResult.cs, MIT, (c) .NET Foundation and Contributors):
// each lookup a shared method makes (a type handle, a cast target, an allocator, an array of a type argument, a static base,
// a generic method's context) depends on what the exact answer needs to exist; il2native's code, written to that design.
//
// This version declares exactly what Lower/CanonicalLookups.cs and Lower/CanonicalSpecs.cs ask of the compiler today
// (FunctionFor, Constructed, Reflectable, TypeId, the spec of a definition, the static constructors of templates and of the
// program's instances of their definitions). The test of which node of a body is a lookup (RdTypeOf) and of which types it
// loads (LoadedTypes) is the one lowering uses: CanonicalLookups calls the functions below, so the two cannot drift.
namespace Il2Native.IL.Reach.Dataflow;

// (IInstantiationSource, the seam with engine, is declared by reflect piece in Reach/Dataflow/Generics.cs.)

/// <summary>The spec of a generic definition (its base and interfaces as expressions over its parameters: DynTypes' spec
/// blob), a part the compiler writes for a definition that a template or a lookup's expression names.</summary>
public sealed record CanonSpec(TypeDesc Definition) { public override string ToString() => "canon spec " + Definition; }

/// <summary>The shared-code half of the program, as dependencies. Also an <see cref="IDependencySource"/> for the nodes whose
/// needs are not a method's (a template constructed, a definition's spec, the program's instances of a template's definition).</summary>
public sealed class InstantiationSource : IInstantiationSource, IDependencySource
{
    readonly Func<MethodDesc, Body?> _import;

    /// <param name="import">The import of a method the fixed point last made (the engine's; null: not imported).</param>
    public InstantiationSource(Func<MethodDesc, Body?> import) { _import = import; }

    // ---- the shape of shared code (used by lowering too: Lower/CanonicalLookups.cs)

    /// <summary>The method runs for many instances and finds its own from a context: an instance or static method of a
    /// template, a method of a shared generic struct, a generic method over __Canon.</summary>
    public static bool IsShared(MethodDesc m) =>
        IlContext.CanonEnabled && m is not Internal.IL.Stubs.ILStubMethod && !m.IsGenericMethodDefinition
        && (IlContext.IsCanonTemplate(m.OwningType) || IlContext.IsUniversalTemplate(m.OwningType) || IsStructCtx(m) || IsGenericCtx(m));

    /// <summary>A method of a shared generic struct (Span&lt;__Canon&gt;): its caller leaves the record of the struct's arguments in the context global.</summary>
    public static bool IsStructCtx(MethodDesc m) => IlContext.IsCanonStruct(m.OwningType);

    /// <summary>A generic method over type arguments, shared code: its caller leaves the record of its instantiation in the context global.</summary>
    public static bool IsGenericCtx(MethodDesc m) => m.HasInstantiation && !m.IsGenericMethodDefinition && m.IsCanonicalMethod(CanonicalFormKind.Any);

    /// <summary>The method reads the context global at entry (a static method of a template, a generic method, a shared struct's).</summary>
    public static bool ReadsContextGlobal(MethodDesc m) => m.Signature.IsStatic && (IlContext.IsCanonTemplate(m.OwningType) || IlContext.IsUniversalTemplate(m.OwningType)) || IsGenericCtx(m) || IsStructCtx(m);

    /// <summary>A runtime-determined type has an expression over the instance's arguments (the spec language of DynTypes: a
    /// parameter, a constant, an instance of a definition, an SZ or md array). Lowering's own test is CanonicalSpecs' RdExpression,
    /// which makes the expression too; both answer the same.</summary>
    public static bool Expressible(TypeDesc t)
    {
        if (t is RuntimeDeterminedType) return true;
        if (!t.IsRuntimeDeterminedSubtype) return true;
        if (t is ArrayType { IsSzArray: true } at) return Expressible(at.ElementType);
        if (t is ArrayType { IsSzArray: false } mat) return Expressible(mat.ElementType);
        if (t is not MetadataType { HasInstantiation: true } mt) return false;
        for (int i = 0; i < mt.Instantiation.Length; i++) if (!Expressible(mt.Instantiation[i])) return false;
        return true;
    }

    /// <summary>The runtime-determined type a node of shared code names, when the method can look it up (null: not a lookup).
    /// For a call of a generic method or of a shared struct's method the first runtime-determined argument stands for them all.</summary>
    public static TypeDesc? RdTypeOf(Body body, Node n, Func<TypeDesc, bool> expressible)
    {
        if (n.I == 0 || !IsShared(body.Method)) return null;
        var rd = body.RuntimeTarget(n);
        // (a method or constructor of a shared generic struct: the arguments of the struct must have expressions; the first stands for them)
        if ((n.Op == Opc.Call || n.Op == Opc.NewObj) && rd is MethodDesc { HasInstantiation: false } sm0 && sm0.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } so)
        {
            TypeDesc? first = null;
            for (int i = 0; i < so.Instantiation.Length; i++)
            {
                var a = so.Instantiation[i];
                if (a.IsRuntimeDeterminedSubtype) { if (!expressible(a)) return null; first ??= a; }
            }
            return first;
        }
        // (a call of a generic method over type arguments: every argument must have an expression; the first stands for them)
        if ((n.Op == Opc.Call || n.Op == Opc.LdFtn) && rd is MethodDesc { HasInstantiation: true } gcall)
        {
            TypeDesc? first = null;
            for (int i = 0; i < gcall.Instantiation.Length; i++)
            {
                var a = gcall.Instantiation[i];
                if (a.IsRuntimeDeterminedSubtype) { if (!expressible(a)) return null; first ??= a; }
            }
            if (gcall.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } gso)
            {
                // (a generic method of a shared struct: the struct's arguments go in the record too)
                for (int i = 0; i < gso.Instantiation.Length; i++)
                {
                    var a = gso.Instantiation[i];
                    if (a.IsRuntimeDeterminedSubtype) { if (!expressible(a)) return null; first ??= a; }
                }
            }
            else if (gcall.Signature.IsStatic && gcall.OwningType.IsRuntimeDeterminedSubtype) { if (!expressible(gcall.OwningType)) return null; first ??= gcall.OwningType; }
            return first;
        }
        TypeDesc? t = n.Op switch
        {
            Opc.TypeOf or Opc.CastClass or Opc.IsInst or Opc.NewArr => rd as TypeDesc,
            Opc.NewObj => (rd as MethodDesc)?.OwningType is { IsValueType: false } nt ? nt : null,
            Opc.LdSFld or Opc.StSFld or Opc.LdSFldA => (rd as FieldDesc)?.OwningType,
            Opc.Call or Opc.LdFtn => rd is MethodDesc { Signature.IsStatic: true } sm ? sm.OwningType : null,
            _ => null,
        };
        return t != null && expressible(t) ? t : null;
    }

    /// <summary>Every runtime-determined type a lookup node loads at entry (the node's own, and for a call of a shared
    /// struct's method or a generic method each runtime-determined argument of the record it passes), in the order lowering
    /// makes them in PrepareRdLookups. Empty for a node that is not a lookup.</summary>
    public static IEnumerable<TypeDesc> LoadedTypes(Body body, Node n, Func<TypeDesc, bool> expressible)
    {
        if (n.I == 0 || RdTypeOf(body, n, expressible) is not { } t) yield break;
        yield return t;
        var rd = body.RuntimeTarget(n);
        if (n.Op is Opc.Call or Opc.NewObj && rd is MethodDesc { HasInstantiation: false, OwningType: { IsValueType: true, IsRuntimeDeterminedSubtype: true } } sc)
            for (int i = 0; i < sc.OwningType.Instantiation.Length; i++)
                if (sc.OwningType.Instantiation[i].IsRuntimeDeterminedSubtype) yield return sc.OwningType.Instantiation[i];
        if (n.Op is Opc.Call or Opc.LdFtn && rd is MethodDesc { HasInstantiation: true } gc)
        {
            for (int i = 0; i < gc.Instantiation.Length; i++)
                if (gc.Instantiation[i].IsRuntimeDeterminedSubtype) yield return gc.Instantiation[i];
            if (gc.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } gco)
                for (int i = 0; i < gco.Instantiation.Length; i++)
                    if (gco.Instantiation[i].IsRuntimeDeterminedSubtype) yield return gco.Instantiation[i];
        }
    }

    // ---- IInstantiationSource

    public void Dependencies(MethodDesc m, IFactView facts, IDepSink sink)
    {
        if (!IsShared(m) || _import(m) is not { } body) return;
        var ctx = m.Context;
        var delegateLdFtns = new HashSet<Node>();
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.NewObj && n.A.Length == 2 && n.A[1].Op == Opc.LdFtn && n.X is MethodDesc { OwningType.IsDelegate: true }) delegateLdFtns.Add(n.A[1]);
        bool any = false;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
            {
                if (n.I == 0 || RdTypeOf(body, n, Expressible) is not { } owner) continue;
                if (!any)
                {
                    any = true;
                    // (the owner's definition names the instance a lookup walks to: RdTidNow)
                    var def = m.OwningType.GetTypeDefinition();
                    sink.Static(Record(def), "lookup owner of " + m);
                    if (Il2Native.IL.Lower.IlCompiler.DictEnabled)
                    {
                        // (the dictionary: found at entry, a slot filled by the old lookup the first time: Lower/Dictionaries.cs)
                        sink.Static(Helper(ctx, "DynDict", "Of"), "dictionary of " + m);
                        sink.Static(Helper(ctx, "DynDict", "Fill"), "dictionary of " + m);
                    }
                    else sink.Static(Helper(ctx, "DynTypes", LookupHelper(m)), "lookup of " + m);
                }
                foreach (var t in LoadedTypes(body, n, Expressible)) ExpressionNeeds(t, sink, "lookup in " + m);
                // (a static generic method of a made instance: the record carries the instance, looked up where the call is)
                if (body.RuntimeTarget(n) is MethodDesc { HasInstantiation: true, Signature.IsStatic: true } sg && sg.OwningType is { IsRuntimeDeterminedSubtype: true, IsValueType: false } sgo)
                    ExpressionNeeds(sgo, sink, "lookup in " + m);
                NodeNeeds(m, n, body.RuntimeTarget(n), owner, delegateLdFtns.Contains(n), sink);
            }
    }

    // The same relation is used by the executable Scan walk and the generic
    // dependency check. The failure helper belongs to a cast, not a type test.
    internal static void DeclareRuntimeCast(Body body, Node n, IDepSink sink)
    {
        if (RdTypeOf(body, n, Expressible) != null)
            DeclareRuntimeCast(body.Method, n, sink, n.Op + " in " + body.Method);
    }

    static void DeclareRuntimeCast(MethodDesc bodyMethod, Node n, IDepSink sink, string why)
    {
        sink.Static(Helper(bodyMethod.Context, "DynTypes", "IsInstance"), why);
        if (n.Op == Opc.CastClass) sink.Static(Helper(bodyMethod.Context, "DynTypes", "CastFailed"), why);
    }

    /// <summary>The DynTypes function a method's lookups call (CanonicalLookups' RdTidNow).</summary>
    static string LookupHelper(MethodDesc m) => IsStructCtx(m) || IsGenericCtx(m) ? "LookupGM" : ReadsContextGlobal(m) ? "LookupOn" : "Lookup";

    /// <summary>What lowering a lookup node calls and makes (CanonicalLookups: TryRdOp, TryRdStaticAddr, PushContextValue;
    /// FunctionLowering's newobj and delegate creation of a looked-up type).</summary>
    static void NodeNeeds(MethodDesc m, Node n, TypeSystemEntity? rd, TypeDesc owner, bool delegateTarget, IDepSink sink)
    {
        var ctx = m.Context;
        string why = n.Op + " in " + m;

        switch (n.Op)
        {
            case Opc.TypeOf:
                sink.Static(Helper(ctx, "System", "Type", "FromId"), why);
                return;
            case Opc.CastClass or Opc.IsInst:
                DeclareRuntimeCast(bodyMethod: m, n, sink, why);
                return;
            case Opc.NewArr:
                sink.Static(Helper(ctx, "DynTypes", "NewRefArray"), why);
                if (n.Type is ArrayType nat && IlContext.IsCanonStruct(nat.ElementType)) { sink.Static(new ConstructedNode(nat), why); sink.Static(Record(nat), why); }
                return;
            case Opc.NewObj:
                if (n.X is MethodDesc { OwningType: { IsValueType: false } nt })
                {
                    // (IlCompiler.NoteRdOwner: the template is constructed, so the program's own instances are found by the interner)
                    sink.Static(new ConstructedNode(nt), why);
                    sink.Static(Helper(ctx, "DynTypes", "Allocate"), why);
                }
                else ContextNeeds(ctx, rd, sink, why);
                return;
            case Opc.LdSFld: case Opc.StSFld: case Opc.LdSFldA:
                if (n.X is FieldDesc f && !f.IsLiteral && !f.HasRva && IlContext.IsCanonTemplate(f.OwningType))
                {
                    sink.Static(new ConstructedNode(f.OwningType), why);
                    sink.Static(Helper(ctx, "DynTypes", "StaticBase"), why);
                    if (f.IsThreadStatic) sink.Static(Helper(ctx, "DynTypes", "ReleaseThreadBlocks"), why);
                }
                return;
            case Opc.LdFtn:
                if (delegateTarget)
                {
                    // (a delegate over a looked-up method: its target carries the context; FunctionLowering's delegate creation)
                    if (n.X is not MethodDesc fm) return;
                    if (!fm.Signature.IsStatic && fm.HasInstantiation) sink.Static(Helper(ctx, "DynTypes", "MakeClosure"), why);
                    else if (fm.Signature.IsStatic) sink.Static(Helper(ctx, "DynTypes", rd is MethodDesc { HasInstantiation: true } ? "ContextObject" : "ContextFor"), why);
                    else return;
                    ContextNeeds(ctx, rd, sink, why);
                }
                else if (n.X is MethodDesc { Signature.IsStatic: false }) sink.Static(Helper(ctx, "DynTypes", "Unsupported"), why);
                else { sink.Static(Helper(ctx, "DynTypes", "FatPointer"), why); ContextNeeds(ctx, rd, sink, why); }
                return;
            case Opc.Call:
                ContextNeeds(ctx, rd, sink, why);
                return;
        }
    }

    /// <summary>PushContextValue: the record of a generic method's or shared struct's arguments, or the instance a static method runs for.</summary>
    static void ContextNeeds(TypeSystemContext ctx, object? rd, IDepSink sink, string why)
    {
        if (rd is MethodDesc { HasInstantiation: false } sm && sm.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } so)
        {
            sink.Static(Helper(ctx, "DynTypes", "MethodContext"), why);
            for (int i = 0; i < so.Instantiation.Length; i++) if (!so.Instantiation[i].IsRuntimeDeterminedSubtype) sink.Static(Record(so.Instantiation[i]), why);
            return;
        }
        if (rd is MethodDesc { HasInstantiation: true } gm)
        {
            sink.Static(Helper(ctx, "DynTypes", "MethodContext"), why);
            if (gm.OwningType is { IsValueType: true, IsRuntimeDeterminedSubtype: true } gown)
                for (int i = 0; i < gown.Instantiation.Length; i++) if (!gown.Instantiation[i].IsRuntimeDeterminedSubtype) sink.Static(Record(gown.Instantiation[i]), why);
            for (int i = 0; i < gm.Instantiation.Length; i++) if (!gm.Instantiation[i].IsRuntimeDeterminedSubtype) sink.Static(Record(gm.Instantiation[i]), why);
            if (gm.Signature.IsStatic && gm.OwningType.IsRuntimeDeterminedSubtype && !gm.OwningType.IsValueType) sink.Static(Helper(ctx, "DynTypes", "EnsureStatics"), why);
            return;
        }
        sink.Static(Helper(ctx, "DynTypes", "EnsureStatics"), why);
    }

    /// <summary>What a type expression names (CanonicalSpecs' RdExpr): each definition's id, record and spec, each constant's id and record.</summary>
    static void ExpressionNeeds(TypeDesc t, IDepSink sink, string why)
    {
        if (t is RuntimeDeterminedType) return;
        if (t.IsRuntimeDeterminedSubtype)
        {
            if (t is ArrayType at) { ExpressionNeeds(at.ElementType, sink, why); return; }
            if (t is not MetadataType { HasInstantiation: true } mt) return;
            var def = mt.GetTypeDefinition();
            sink.Static(Record(def), why);
            sink.Static(Spec(def), why);
            for (int i = 0; i < mt.Instantiation.Length; i++) ExpressionNeeds(mt.Instantiation[i], sink, why);
            return;
        }
        sink.Static(Record(t), why);
    }

    /// <summary>The same over a definition's own parameters (CanonicalSpecs' Expr, the spec language of a base or an interface).</summary>
    static void SpecExpressionNeeds(TypeDesc t, IDepSink sink, string why)
    {
        if (t is GenericParameterDesc { Kind: GenericParameterKind.Type } or SignatureTypeVariable or SignatureMethodVariable) return;
        if (t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))
        {
            if (t is ArrayType at) { SpecExpressionNeeds(at.ElementType, sink, why); return; }
            if (t is MetadataType { HasInstantiation: true } mt)
            {
                var def = mt.GetTypeDefinition();
                sink.Static(Record(def), why);
                sink.Static(Spec(def), why);
                for (int i = 0; i < mt.Instantiation.Length; i++) SpecExpressionNeeds(mt.Instantiation[i], sink, why);
                return;
            }
        }
        sink.Static(Record(t), why);
    }

    public void OpenDefinition(TypeDesc? def, IFactView facts, IDepSink sink)
    {
        // (null: reflection cannot name the definition; today every generic definition with a Type object is a candidate:
        // the reflect piece calls this once per such definition instead, which keeps this source monotone in what it reads)
        if (def == null || !IlContext.CanonEnabled) return;
        if (Template(def) is { } canon) sink.Static(new ConstructedNode(canon), "open definition " + def);
    }

    public void OpenMethodDefinition(MethodDesc? def, IFactView facts, IDepSink sink)
    {
        if (def == null || !IlContext.CanonEnabled) return;
        // (the arguments of a generic method made over __Canon name __Canon: CanonicalSpecs' RequestDynTypes)
        sink.Static(Record(def.Context.CanonType), "open method definition " + def);
        if (BindOpenReflectedMethod(def) is { } inst) sink.Static(new MethodNode(inst), "open method definition " + def);
    }

    internal static readonly bool OpenUnknownMethodsDisabled = Environment.GetEnvironmentVariable("IL2NATIVE_NO_OPEN_UNKNOWN_METHODS") == "1";

    /// <summary>Whether __Canon can stand for the method's type arguments: none is constrained to a value type or to an interface with static abstract members (generic math), which
    /// code shared over reference types cannot call.</summary>
    internal static bool CanonConstraintsOk(MethodDesc def)
    {
        foreach (var p in def.Instantiation)
        {
            if (p is not GenericParameterDesc gp) continue;
            if (gp.HasNotNullableValueTypeConstraint) return false;
            foreach (var c in gp.TypeConstraints)
                if (HasStaticAbstract(c) || c.RuntimeInterfaces.Any(HasStaticAbstract)) return false;
        }
        return true;
    }

    internal static bool HasStaticAbstract(TypeDesc t) => t.IsInterface && t.GetMethods().Any(m => m.Signature.IsStatic && m.IsVirtual);

    // Binding is independent of whether the method is only represented in metadata
    // or the runtime can invoke its body. The producer declares that separately.
    internal static MethodDesc? BindOpenReflectedMethod(MethodDesc def)
    {
        if (def.Instantiation.Length < 1 || def.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return null;
        try
        {
            var inst = def.Context.GetInstantiatedMethod(def, new Instantiation(CanonArgs(def.Context, def.Instantiation.Length)));
            return inst.IsCanonicalMethod(CanonicalFormKind.Any) ? inst : null;
        }
        catch (TypeSystemException) { return null; }
    }

    /// <summary>The template of a definition (Lower/OpenGenerics.cs: a class of one or two parameters, over __Canon), or null.</summary>
    public static TypeDesc? Template(TypeDesc def)
    {
        if (def is not MetadataType { IsGenericDefinition: true, IsValueType: false } md || md.Instantiation.Length is < 1 or > 2) return null;
        try
        {
            var canon = md.Context.GetInstantiatedType(md, new Instantiation(CanonArgs(md.Context, md.Instantiation.Length)));
            return canon.IsCanonicalSubtype(CanonicalFormKind.Any) ? canon : null;
        }
        catch (TypeSystemException) { return null; }
    }

    // ---- IDependencySource: a template constructed, a spec, the program's instances of a template's definition

    public bool Handles(DepNode n) => IlContext.CanonEnabled && n switch
    {
        ConstructedNode { Type: var t } => IlContext.IsCanonTemplate(t) || IlContext.IsCanonStruct(t) || ProgramInstanceOfTemplateDef(t) != null,
        InitNode { Type: var t } => ProgramInstanceOfTemplateDef(t) != null,
        GeneratedNode { Kind: GenKind.ReflectionRecord, Key: CanonSpec } => true,
        _ => false,
    };

    public void Dependencies(DepNode n, IFactView facts, IDepSink sink)
    {
        switch (n)
        {
            case GeneratedNode { Key: CanonSpec spec }:
            {
                // (SpecOf: the base, then the interfaces, as expressions)
                var def = spec.Definition;
                string why = "spec of " + def;
                sink.Static(Record(def), why);
                if (def.BaseType is { IsObject: false } bt) SpecExpressionNeeds(bt, sink, why);
                foreach (var it in def.RuntimeInterfaces) SpecExpressionNeeds(it, sink, why);
                return;
            }
            case ConstructedNode { Type: var t } when IlContext.IsCanonTemplate(t):
                TemplateNeeds(t, sink);
                return;
            case ConstructedNode { Type: var t } when IlContext.IsCanonStruct(t):
                // (a shared generic struct the program has: a made instance's record finds its template among them)
                sink.Static(Record(t), "shared struct");
                sink.Static(Record(t.GetTypeDefinition()), "shared struct");
                return;
        }
        // (an instance the program makes, or has statics of, of a definition that has a template: once the template exists, the
        // interner must find it (its record), and its static constructor is called by the generated rt.program_statics)
        var x = n is ConstructedNode cn ? cn.Type : ((InitNode)n).Type;
        if (ProgramInstanceOfTemplateDef(x) is not { } template) return;
        var why2 = "instance of a template's definition " + x;
        sink.Conditional(new ConstructedNode(template), Record(x), why2);
        if (x.GetStaticConstructor() is { } sc) sink.Conditional(new ConstructedNode(template), new MethodNode(sc), why2);
        bool threadStatics = false;
        foreach (var f in ((MetadataType)x).GetFields()) if (f.IsStatic && f.IsThreadStatic && !f.IsLiteral) { threadStatics = true; break; }
        if (threadStatics)
            sink.Conditional(new ConstructedNode(template), new GeneratedNode(GenKind.Statics, x), why2);
    }

    /// <summary>CanonicalSpecs' RequestDynTypes for one template: the runtime half, __Canon and its array, the template's record,
    /// static constructor and definition's spec.</summary>
    static void TemplateNeeds(TypeDesc t, IDepSink sink)
    {
        var ctx = t.Context;
        string why = "template " + t;
        MadeArrayFamily(ctx, sink, why);
        sink.Static(Record(t), why);
        if (t.GetStaticConstructor() is { } cc) sink.Static(new MethodNode(cc), why);
        sink.Static(Spec(t.GetTypeDefinition()), why);
    }

    // A reached class template or executable open vector allocator can use the
    // same reference-element representation and its runtime operations.
    internal static void MadeArrayFamily(TypeSystemContext ctx, IDepSink sink, string why)
    {
        foreach (var h in s_templateHelpers) sink.Static(Helper(ctx, "DynTypes", h), why);
        sink.Static(Record(ctx.CanonType), why);
        var canonArray = ctx.CanonType.MakeArrayType();
        sink.Static(new ConstructedNode(canonArray), why);
        sink.Static(Record(canonArray), why);
    }

    static readonly string[] s_templateHelpers = ["Entry", "Forward", "IsInstance", "Unsupported", "StaticBase", "EnsureStatics", "LookupOn", "ArrayStore", "NewDynArray", "CloneArray", "ArrayFor"];

    /// <summary>The template of the definition of an exact generic class instance (not itself canonical), or null.</summary>
    static TypeDesc? ProgramInstanceOfTemplateDef(TypeDesc t)
    {
        if (t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false, IsValueType: false } mt || IlContext.IsCanonTemplate(t) || t.IsCanonicalSubtype(CanonicalFormKind.Any)
            || mt.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) return null;
        return Template(mt.GetTypeDefinition());
    }

    // ---- node constructors

    /// <summary>A type's id and reflection record (IlCompiler.TypeId + Reflectable).</summary>
    public static DepNode Record(TypeDesc t) => new GeneratedNode(GenKind.ReflectionRecord, t);
    public static DepNode Spec(TypeDesc def) => new GeneratedNode(GenKind.ReflectionRecord, new CanonSpec(def));

    static DepNode Helper(TypeSystemContext ctx, string type, string name) => Helper(ctx, "Il2Native.Runtime", type, name);

    /// <summary>A CoreLib method lowering calls (IlCompiler.CoreMethod's lookup).</summary>
    /// <summary>n __Canon arguments.</summary>
    static TypeDesc[] CanonArgs(TypeSystemContext ctx, int n)
    {
        var a = new TypeDesc[n];
        for (int i = 0; i < n; i++) a[i] = ctx.CanonType;
        return a;
    }

    static DepNode Helper(TypeSystemContext ctx, string ns, string type, string name)
    {
        var t = ctx.SystemModule.GetType(System.Text.Encoding.UTF8.GetBytes(ns), System.Text.Encoding.UTF8.GetBytes(type), throwIfNotFound: true);
        MethodDesc? m = null;
        foreach (var x in t.GetMethods()) if (x.GetName() == name) { m = x; break; }
        if (m == null) throw new InvalidOperationException($"CoreLib has no {ns}.{type}.{name}");
        return new RuntimeHelperNode(m);
    }
}
