#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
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
                if (IsReferenceArgument(a) && seenArg.Add(a)) args.Add(a);
        }
        // (the instances named, by their generic definition: the arguments of a definition are bound by what its base and interfaces say, so that a program with
        // thousands of types never tries each pair of them)
        var namedBy = new Dictionary<TypeDesc, List<TypeDesc>>();
        foreach (var g in named) (namedBy.TryGetValue(g.GetTypeDefinition(), out var nl2) ? nl2 : namedBy[g.GetTypeDefinition()] = []).Add(g);
        var madeSet = new HashSet<TypeDesc>();
        foreach (var def in defs.OrderBy(d => d.ToString(), StringComparer.Ordinal))
        {
            if (def is not MetadataType md || !md.IsGenericDefinition || md.Instantiation.Length is < 1 or > 2 || md.IsValueType) continue;
            int arity = md.Instantiation.Length;
            var supers = new List<TypeDesc>();
            if (md.BaseType is { HasInstantiation: true } b0) supers.Add(b0);
            foreach (var it in md.RuntimeInterfaces) if (it.HasInstantiation) supers.Add(it);
            foreach (var sup in supers)
            {
                if (!namedBy.TryGetValue(sup.GetTypeDefinition(), out var instances)) continue;
                foreach (var n in instances)
                {
                    // (unify the definition's own base or interface, over its parameters, with the instance the program names)
                    var bound = new TypeDesc?[arity];
                    bool ok = true;
                    for (int k = 0; k < sup.Instantiation.Length && ok; k++)
                    {
                        var want = sup.Instantiation[k];
                        var have = n.Instantiation[k];
                        int pi = want switch { SignatureTypeVariable sv => sv.Index, GenericParameterDesc { Kind: GenericParameterKind.Type } gp => gp.Index, _ => -1 };
                        if (pi >= 0 && pi < arity)
                        {
                            if (!IsReferenceArgument(have)) ok = false;
                            else if (bound[pi] is { } prev && prev != have) ok = false;
                            else bound[pi] = have;
                        }
                        else if (want != have) ok = false; // (a concrete argument that differs, or one built over the parameters: not followed)
                    }
                    if (!ok) continue;
                    // (a parameter no base or interface binds: any argument the program has, for a one-parameter definition)
                    IEnumerable<TypeDesc[]> combos = [[]];
                    for (int k = 0; k < arity; k++)
                    {
                        var bk = bound[k];
                        if (bk != null) combos = combos.Select(c => c.Append(bk).ToArray());
                        else if (arity == 1) combos = combos.SelectMany(c => args.Select(a => c.Append(a).ToArray()));
                        else { combos = []; break; }
                    }
                    foreach (var combo in combos.ToList())
                    {
                        TypeDesc? inst;
                        try { inst = md.Context.GetInstantiatedType(md, new Instantiation(combo)); if (!inst.CheckConstraints()) continue; }
                        catch (TypeSystemException) { continue; }
                        if (madeSet.Add(inst)) made.Add(inst);
                    }
                }
            }
        }
        return made;
    }

    static bool IsReferenceArgument(TypeDesc a) =>
        !a.IsValueType && !a.IsPointer && !a.IsByRef && !a.IsFunctionPointer && !a.IsVoid && !a.IsGenericParameter && !a.IsCanonicalSubtype(CanonicalFormKind.Any)
        && !a.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && a is not MetadataType { IsByRefLike: true };
}
