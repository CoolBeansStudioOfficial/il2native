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
    static readonly bool s_openUnknownExact = Environment.GetEnvironmentVariable("IL2WASM_OPEN_UNKNOWN_EXACT") == "1";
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
        // (the instances named, by their generic definition: the arguments of a definition are bound by what its base and interfaces say, so that a program with
        // thousands of types never tries each pair of them)
        var namedBy = new Dictionary<TypeDesc, List<TypeDesc>>();
        foreach (var g in named) (namedBy.TryGetValue(g.GetTypeDefinition(), out var nl2) ? nl2 : namedBy[g.GetTypeDefinition()] = []).Add(g);
        var madeSet = new HashSet<TypeDesc>();
        foreach (var def in defs.OrderBy(d => d.ToString(), StringComparer.Ordinal))
        {
            if (def is not MetadataType md || !md.IsGenericDefinition || md.Instantiation.Length is < 1 or > 2 || md.IsValueType) continue;
            int arity = md.Instantiation.Length;
            // (shared canonical code for a definition the flow names, or, when the definitions cannot be followed, for those one of whose interfaces or base is a generic type the program
            // names: the others cannot be asked for by a request for a service type, and their code would only be size)
            if (CanonActive && (Facts.Flow.OpenDefs.Contains(def) || NamesSupertypeDefinition(md, named)))
            {
                try
                {
                    var canon = md.Context.GetInstantiatedType(md, new Instantiation(Enumerable.Repeat<TypeDesc>(md.Context.CanonType, md.Instantiation.Length).ToArray()));
                    if (canon.IsCanonicalSubtype(CanonicalFormKind.Any)) made.Add(canon);
                }
                catch (TypeSystemException) { }
            }
            // (a definition the flow does not name, a MakeGenericType of any definition the program has a Type object of: with canonical code active a
            // run-time made instance of it is served by its template, made above, so no exact instance is made for it: they were every generic class named by a typeof,
            // over every argument its bases and interfaces allowed, and added a fifth of the System.Text.Json probe's methods. IL2WASM_OPEN_UNKNOWN_EXACT=1: as before)
            if (CanonActive && !Facts.Flow.OpenDefs.Contains(def) && !s_openUnknownExact) continue;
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
                        else if (arity == 1) combos = combos.SelectMany(c => args.Concat(wide).Select(a => c.Append(a).ToArray()));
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

    /// <summary>The Enumerable methods a reached Queryable method stands for: EnumerableRewriter maps the Queryable.ThenBy&lt;Person, int&gt; of a query's expression tree to the Enumerable method of
    /// the same name with the same generic arguments (and the parameters Expression&lt;Func&lt;..&gt;&gt; as Func&lt;..&gt;, IQueryable&lt;T&gt; as IEnumerable&lt;T&gt;), found by name at run time and
    /// made with MakeGenericMethod: the instance is made here, so reflection finds exact code (a value-type argument needs it: shared code has none for one).</summary>
    List<MethodDesc> QueryableCounterparts()
    {
        var made = new List<MethodDesc>();
        var seen = new HashSet<MethodDesc>();
        foreach (var m in _functions.Keys.ToList())
        {
            if (!m.HasInstantiation || m.IsGenericMethodDefinition || m.OwningType is not MetadataType { } q || q.GetName() != "Queryable" || q.GetNamespace() != "System.Linq"
                || (m.OwningType.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) || Enumerable.Range(0, m.Instantiation.Length).Any(i => m.Instantiation[i].ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true))) || m.IsCanonicalMethod(CanonicalFormKind.Any)) continue;
            if (_enumerableType == null)
            {
                try { _enumerableType = _ctx.ResolveAssembly(System.Reflection.Metadata.AssemblyNameInfo.Parse("System.Linq"), false)?.GetType("System.Linq"u8, "Enumerable"u8, throwIfNotFound: false) as MetadataType; }
                catch (Exception) { }
                if (_enumerableType == null) return made;
            }
            foreach (var cand in _enumerableType.GetMethods())
            {
                if (!cand.IsGenericMethodDefinition || cand.GetName() != m.GetName() || cand.Instantiation.Length != m.Instantiation.Length || cand.Signature.Length != m.Signature.Length) continue;
                MethodDesc inst;
                try { inst = _ctx.GetInstantiatedMethod(cand, m.Instantiation); if (!inst.CheckConstraints()) continue; }
                catch (TypeSystemException) { continue; }
                bool same = true;
                for (int i = 0; i < m.Signature.Length && same; i++) same = QueryableShape(m.Signature[i], inst.Signature[i]);
                if (same && seen.Add(inst)) made.Add(inst);
            }
        }
        return made;
    }

    MetadataType? _enumerableType;

    /// <summary>A Queryable parameter type and an Enumerable one are the same up to the query's wrappers: Expression&lt;D&gt; is D, IQueryable&lt;T&gt; is IEnumerable&lt;T&gt;, IOrderedQueryable&lt;T&gt; is IOrderedEnumerable&lt;T&gt;.</summary>
    static bool QueryableShape(TypeDesc q, TypeDesc e)
    {
        if (q is InstantiatedType { } qi && qi.GetTypeDefinition() is MetadataType qd)
        {
            string qn = qd.GetName();
            if (qn == "Expression`1" && qd.GetNamespace() == "System.Linq.Expressions") return QueryableShape(qi.Instantiation[0], e);
            if (e is InstantiatedType ei && ei.GetTypeDefinition() is MetadataType ed && qi.Instantiation.Length == ei.Instantiation.Length)
            {
                string en = ed.GetName();
                bool names = qn == en && qd.GetNamespace() == ed.GetNamespace()
                    || qn == "IQueryable`1" && en == "IEnumerable`1" || qn == "IOrderedQueryable`1" && en == "IOrderedEnumerable`1";
                if (!names) return false;
                for (int i = 0; i < qi.Instantiation.Length; i++) if (!QueryableShape(qi.Instantiation[i], ei.Instantiation[i])) return false;
                return true;
            }
            return false;
        }
        if (q is ParameterizedType qp && e is ParameterizedType ep && q.Category == e.Category) return QueryableShape(qp.ParameterType, ep.ParameterType);
        return q == e;
    }

    /// <summary>A generic instance over __Canon alone (Repo&lt;__Canon&gt;): the type whose code every reference-type instance made at run time shares.</summary>
    internal static bool IsCanonTemplate(TypeDesc t) => IlContext.IsCanonTemplate(t);

    /// <summary>Not a canonical subtype, or the template itself (the compiler's code for the shared instances).</summary>
    internal static bool NotCanon(TypeDesc t) => !t.IsCanonicalSubtype(CanonicalFormKind.Any) || IsCanonTemplate(t);

    /// <summary>Whether the definition's base or one of its interfaces is an instance of a generic definition that a type the program names is an instance of.</summary>
    static bool NamesSupertypeDefinition(MetadataType md, HashSet<TypeDesc> named)
    {
        var defs = new HashSet<TypeDesc>();
        foreach (var n in named) defs.Add(n.GetTypeDefinition());
        if (md.BaseType is { HasInstantiation: true } bt && defs.Contains(bt.GetTypeDefinition())) return true;
        foreach (var it in md.RuntimeInterfaces) if (it.HasInstantiation && defs.Contains(it.GetTypeDefinition())) return true;
        return false;
    }

    static bool IsReferenceArgument(TypeDesc a) =>
        !a.IsValueType && !a.IsPointer && !a.IsByRef && !a.IsFunctionPointer && !a.IsVoid && !a.IsGenericParameter && !a.IsCanonicalSubtype(CanonicalFormKind.Any)
        && !a.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) && a is not MetadataType { IsByRefLike: true };
}
