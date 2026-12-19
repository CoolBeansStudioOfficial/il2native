#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Reach;

/// <summary>The target-neutral relations a runtime type object can expose. The caller supplies
/// the available tables and known type identities; computing a relation never constructs an object.</summary>
internal static class ReflectedTypeRelations
{
    /// <summary>The type a generic parameter's DeclaringType gives (as .NET's): its type definition, or its method's declaring type; null for other types.</summary>
    internal static TypeDesc? GenericParameterOwner(TypeDesc t) => t is GenericParameterDesc gp
        ? gp.AssociatedTypeOrMethod switch { TypeDesc owner => owner, MethodDesc m => m.OwningType, _ => null }
        : null;

    static readonly bool s_allReflectable = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFLECTABLE_TYPES") == "1";
    /// <summary>Every type with an id is reflectable (IL2NATIVE_NO_REFLECTABLE_TYPES=1, or no constant propagation): CloseTypeIds's `all`.</summary>
    internal static bool AllReflectable => s_allReflectable || ProgramFacts.Off;

    internal static void Visit(TypeDesc t, Func<string, bool> table, bool definitions, Func<IEnumerable<TypeDesc>> known, Action<TypeDesc> add)
    {
        if (table("base") && t.BaseType is { } b) add(b);
        if (table("element") && t is ParameterizedType p) add(p.ParameterType);
        if (table("interfaces")) foreach (var it in t.RuntimeInterfaces) add(it);
        if (table("generic_args")) foreach (var a in t.Instantiation) add(a);
        if (definitions && t is MetadataType { HasInstantiation: true, IsGenericDefinition: false } gi && !gi.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) add(gi.GetTypeDefinition());
        if (table("declaring") && t is MetadataType { ContainingType: { } ct }) add(ct);
        if (table("declaring") && GenericParameterOwner(t) is { } gpo) add(gpo);
        if (table("array_of")) foreach (var x in known()) if (x is ArrayType { IsSzArray: true } a && a.ElementType == t) add(x);
        // (MakePointerType answers with the program's pointer type of a type it can see, so that pointer type is seen too)
        if (table("pointer_of")) foreach (var x in known()) if (x is PointerType pt && pt.ParameterType == t) add(x);
    }
}
