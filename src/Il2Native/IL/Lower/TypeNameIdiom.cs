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
/// GetType().ToString().</summary>
public static class TypeNameIdiom
{
    public static void Apply(FBody body)
    {
        List<(FNode Outer, FNode Get, FBlock B)>? found = null;
        foreach (var b in body.Blocks)
            foreach (var n in b.Code)
                if ((CallKind)n.Sub == CallKind.Direct && n.X is MethodDesc m && Shape(n, m) is { IsNull: false } g && Block(body, g) is { IsNull: false } gb)
                    (found ??= []).Add((n, g, gb));
        if (found == null) return;
        var helper = Helper(body.Method.Context);
        if (helper == null) return;
        var uses = body.Uses;
        foreach (var (outer, get, gb) in found)
        {
            if (uses.Count(get) != 1) continue;
            outer.X = helper;
            outer.SetArgs(get.A[0]);
            outer.Ovf = false;
            gb.Code.Remove(get);
        }
    }

    /// <summary>The rule's shape over either form: <paramref name="n"/> a call of RuntimeType.ToString (<paramref name="target"/>, as
    /// called or as the facts devirtualized it) whose one operand is a call of object.GetType(): that GetType call (none: not the shape).</summary>
    static T? Shape<T>(T n, MethodDesc target) where T : IIrNode<T>
    {
        if (n.Op != Opc.Call || n.ArgCount != 1 || !IsRuntimeTypeToString(target)) return default;
        var g = n.Arg(0);
        return !T.Nil(g) && g.Op == Opc.Call && g.ArgCount == 1 && g.X is MethodDesc gm && IsObjectGetType(gm) ? g : default;
    }

    /// <summary>The helper the call <paramref name="n"/> of the body becomes when its target is <paramref name="target"/> (the facts'
    /// devirtualized one): Apply's condition, read by the engine's evaluation of the raw body too (Reach/Dataflow/Skeleton.cs), so that
    /// what the scan declares is what the specialised body calls. Null: the call stays.</summary>
    public static MethodDesc? HelperFor(Body body, Node n, MethodDesc target)
    {
        if (Shape(n, target) is not { } g || Block(body, g) == null) return null;
        int uses = 0;
        foreach (var b in body.Blocks)
        {
            foreach (var p in b.Phis) foreach (var a in p.A) if (a == g) uses++;
            foreach (var x in b.Code) foreach (var a in x.A) if (a == g) uses++;
        }
        return uses == 1 ? Helper(body.Method.Context) : null;
    }

    static FBlock Block(FBody body, FNode n)
    {
        foreach (var b in body.Blocks) if (b.Code.Contains(n)) return b;
        return default;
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
