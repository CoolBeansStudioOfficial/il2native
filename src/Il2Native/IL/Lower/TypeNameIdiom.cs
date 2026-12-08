#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>An object's type name without its Type object: <c>o.GetType().ToString()</c>, the type's ToString called directly
/// (the values devirtualize it: GetType() is a RuntimeType, ProgramFacts.Devirtualize) on a GetType() whose value has no other
/// use, becomes <c>TypeInfo.ObjectTypeName(o)</c>, which reads the name of the object's exact type id from the name table
/// (RuntimeType.ToString is that name: RuntimeType.Mono.cs SimpleFullName, never a by-ref for an object's type) and throws the
/// same NullReferenceException for a null o (Rt.TypeId's null check, as GetType's). The RuntimeType object, its cache and
/// Type.FromId are not reached for it: Exception.GetClassName, the default Message of every exception, is
/// GetType().ToString(). IL2NATIVE_NO_TYPE_NAME_IDIOM=1: not.</summary>
public static class TypeNameIdiom
{
    public static bool Off = Environment.GetEnvironmentVariable("IL2NATIVE_NO_TYPE_NAME_IDIOM") == "1";

    public static void Apply(Body body)
    {
        if (Off) return;
        List<(Node Outer, Node Get, Block B)>? found = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if (n.Op == Opc.Call && (CallKind)n.Sub == CallKind.Direct && n.A.Length == 1 && n.X is MethodDesc m && IsRuntimeTypeToString(m)
                    && n.A[0] is { Op: Opc.Call, A.Length: 1 } g && g.X is MethodDesc gm && IsObjectGetType(gm) && Block(body, g) is { } gb)
                    (found ??= []).Add((n, g, gb));
        if (found == null) return;
        var helper = Helper(body.Method.Context);
        if (helper == null) return;
        var uses = new Dictionary<Node, int>();
        foreach (var b in body.Blocks)
        {
            foreach (var p in b.Phis) foreach (var a in p.A) uses[a] = uses.GetValueOrDefault(a) + 1;
            foreach (var n in b.Code) foreach (var a in n.A) uses[a] = uses.GetValueOrDefault(a) + 1;
        }
        foreach (var (outer, get, gb) in found)
        {
            if (uses.GetValueOrDefault(get) != 1) continue;
            outer.X = helper;
            outer.A = [get.A[0]];
            outer.Ovf = false;
            gb.Code.Remove(get);
        }
    }

    static Block? Block(Body body, Node n)
    {
        foreach (var b in body.Blocks) if (b.Code.Contains(n)) return b;
        return null;
    }

    static bool IsRuntimeTypeToString(MethodDesc m) =>
        m.GetName() == "ToString" && m.Signature is { IsStatic: false, Length: 0 } && m.OwningType is MetadataType t && t.GetNamespace() == "System" && t.GetName() == "RuntimeType"
        && t.Module == t.Context.SystemModule;

    /// <summary>object.GetType(), or Exception's (a new GetType that calls it, for the remoting surface).</summary>
    static bool IsObjectGetType(MethodDesc m) => m.GetName() == "GetType" && m.Signature is { IsStatic: false, Length: 0 }
        && (m.OwningType.IsObject || m.OwningType is MetadataType et && et.GetNamespace() == "System" && et.GetName() == "Exception" && et.Module == et.Context.SystemModule);

    static MethodDesc? Helper(TypeSystemContext ctx)
    {
        if (ctx.SystemModule.GetType("Il2Native.Runtime"u8, "TypeInfo"u8, throwIfNotFound: false) is not MetadataType ti) return null;
        foreach (var x in ti.GetMethods()) if (x.GetName() == "ObjectTypeName" && x.Signature is { IsStatic: true, Length: 1 }) return x;
        return null;
    }
}
