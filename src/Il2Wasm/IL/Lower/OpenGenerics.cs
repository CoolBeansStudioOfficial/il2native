#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Types;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

/// <summary>
/// MakeGenericType of a generic definition over arguments the analysis cannot follow (Microsoft.Extensions.DependencyInjection builds `Repo&lt;string&gt;` for
/// a request for `IRepo&lt;string&gt;` from an open registration `IRepo&lt;&gt;` to `Repo&lt;&gt;`). The program is compiled whole, so a type that has no code
/// cannot be made at run time. Each such definition (FlowSolver.OpenDefs) is therefore instantiated here over the reference types that name it:
/// an instance of it is made when one of its interfaces or its base is an instance the program names (the request's service type: a `typeof` or a
/// type argument of the code that asks), with the argument that instance has. A request for a service type the program never names finds no
/// instance, as before. Value-type arguments are never made. IL2WASM_NO_OPEN_GENERICS=1: none.
/// </summary>
public sealed partial class IlCompiler
{
    /// <summary>IL2WASM_OPEN_WIDE=1: also every reference type of the program's assembly as an argument, for a program that looks types up by name (a size cost: instances times types; canonical code is the answer without it).</summary>
    static readonly bool s_openWide = Environment.GetEnvironmentVariable("IL2WASM_OPEN_WIDE") == "1";
    static readonly bool s_canonical = IlContext.CanonEnabled;
    static readonly bool s_traceCanon = Environment.GetEnvironmentVariable("IL2WASM_TRACE_CANON") == "1";
    static readonly bool s_noOpenGenerics = Environment.GetEnvironmentVariable("IL2WASM_NO_OPEN_GENERICS") == "1";

    List<TypeDesc> OpenGenericInstances()
    {
        var made = new List<TypeDesc>();
        if (s_noOpenGenerics || Facts.Flow.OpenDefs.Count == 0 && !Facts.Flow.OpenUnknownDef) return made;
        var defs = new HashSet<TypeDesc>(Facts.Flow.OpenDefs);
        if (Facts.Flow.OpenUnknownDef) foreach (var t in Facts.TypeObjects) if (t is MetadataType { IsGenericDefinition: true, IsInterface: false, IsValueType: false }) defs.Add(t);
        // (the generic instances the program names, and the reference types that are their arguments)
        var named = new HashSet<TypeDesc>();
        var args = new List<TypeDesc>();
        var seenArg = new HashSet<TypeDesc>();
        foreach (var t in _types.Concat(_constructedOrder).ToList())
        {
            if (t is not MetadataType { HasInstantiation: true, IsGenericDefinition: false } g || g.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
                || g.IsCanonicalSubtype(CanonicalFormKind.Any)) continue;
            named.Add(g);
            foreach (var a in g.Instantiation)
                if (IsReferenceArgument(a) && !(a is MetadataType { HasInstantiation: true } ai && defs.Contains(ai.GetTypeDefinition())) && seenArg.Add(a)) args.Add(a);
        }
        // (a program that looks types up by name (Type.GetType(string), Assembly.GetType) can make a service type from a string: no instance of
        // the interface need be named anywhere, so every reference type of the program is a candidate argument too, with no naming rule)
        var wide = new List<TypeDesc>();
        if (_typeNames != null && s_openWide)
            foreach (var t in _types.Concat(Facts.TypeObjects).ToList())
                if (t is MetadataType { IsGenericDefinition: false, HasInstantiation: false } pt && !pt.IsInterface && IsReferenceArgument(t) && AssemblyIndexOf(t) == 0 && !wide.Contains(t) && !seenArg.Contains(t)) wide.Add(t);
        foreach (var def in defs.OrderBy(d => d.ToString(), StringComparer.Ordinal))
        {
            if (def is not MetadataType md || !md.IsGenericDefinition || md.Instantiation.Length is < 1 or > 2 || md.IsValueType) continue;
            if (CanonActive)
            {
                try
                {
                    var canon = md.Context.GetInstantiatedType(md, new Instantiation(Enumerable.Repeat<TypeDesc>(md.Context.CanonType, md.Instantiation.Length).ToArray()));
                    if (canon.IsCanonicalSubtype(CanonicalFormKind.Any)) made.Add(canon);
                }
                catch (TypeSystemException) { }
            }
            var combos = md.Instantiation.Length == 1 ? args.Select(a => new[] { a }) : args.SelectMany(a => args.Select(b => new[] { a, b }));
            if (md.Instantiation.Length == 1) combos = combos.Concat(wide.Select(a => new[] { a }));
            foreach (var combo in combos)
            {
                TypeDesc? inst;
                try { inst = md.Context.GetInstantiatedType(md, new Instantiation(combo)); if (!inst.CheckConstraints()) continue; }
                catch (TypeSystemException) { continue; }
                bool wanted = combo.Length == 1 && wide.Contains(combo[0]);
                if (!wanted) wanted = inst.BaseType is { } bt && bt.HasInstantiation && named.Contains(bt);
                if (!wanted) foreach (var it in inst.RuntimeInterfaces) if (it.HasInstantiation && named.Contains(it)) { wanted = true; break; }
                if (wanted) made.Add(inst);
            }
        }
        if (s_traceCanon) foreach (var m in made) Console.Error.WriteLine("open instance: " + m);
        return made;
    }

    static readonly bool s_noOpenUnknownMethods = Environment.GetEnvironmentVariable("IL2WASM_NO_OPEN_UNKNOWN_METHODS") == "1";

    /// <summary>Each generic method definition a MakeGenericMethod call may be made on over arguments the analysis cannot follow, instantiated over __Canon (up to three
    /// arguments): the one body every reference-type instantiation shares, its type context passed in the context global (Boundary/DynTypes.cs MethodContext).</summary>
    List<MethodDesc> OpenGenericMethodInstances()
    {
        var made = new List<MethodDesc>();
        if (!CanonActive || Facts.Flow.OpenMethodDefs.Count == 0 && !Facts.Flow.OpenUnknownMethod) return made;
        var defs = new HashSet<MethodDesc>(Facts.Flow.OpenMethodDefs);
        // (a MethodInfo the flow cannot follow comes from a record: the generic methods the records list)
        if (Facts.Flow.OpenUnknownMethod && !s_noOpenUnknownMethods)
            foreach (var members in _typeMembers.Values) foreach (var r in members.Methods) if (r.Method.IsGenericMethodDefinition && CanonConstraintsOk(r.Method)) defs.Add(r.Method);
        foreach (var def in defs.OrderBy(d => d.ToString(), StringComparer.Ordinal))
        {
            if (def.Instantiation.Length < 1 || def.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) continue;
            try
            {
                var inst = def.Context.GetInstantiatedMethod(def, new Instantiation(Enumerable.Repeat<TypeDesc>(def.Context.CanonType, def.Instantiation.Length).ToArray()));
                if (inst.IsCanonicalMethod(CanonicalFormKind.Any)) made.Add(inst);
            }
            catch (TypeSystemException) { }
        }
        return made;
    }

    /// <summary>Whether __Canon can stand for the method's type arguments: none is constrained to a value type or to an interface with static abstract members (generic math), which
    /// code shared over reference types cannot call.</summary>
    static bool CanonConstraintsOk(MethodDesc def)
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

    static bool HasStaticAbstract(TypeDesc t) => t.IsInterface && t.GetMethods().Any(m => m.Signature.IsStatic && m.IsVirtual);

    /// <summary>A generic instance over __Canon alone (Repo&lt;__Canon&gt;): the type whose code every reference-type instance made at run time shares.</summary>
    internal static bool IsCanonTemplate(TypeDesc t) => IlContext.IsCanonTemplate(t);

    /// <summary>Not a canonical subtype, or the template itself (the compiler's code for the shared instances).</summary>
    internal static bool NotCanon(TypeDesc t) => !t.IsCanonicalSubtype(CanonicalFormKind.Any) || IsCanonTemplate(t);

    static bool IsReferenceArgument(TypeDesc a) =>
        !a.IsValueType && !a.IsPointer && !a.IsByRef && !a.IsFunctionPointer && !a.IsVoid && !a.IsGenericParameter && !a.IsCanonicalSubtype(CanonicalFormKind.Any)
        && !a.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && a is not MetadataType { IsByRefLike: true };
}
