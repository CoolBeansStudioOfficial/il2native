#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower.Preinit;

// The values the static constructor interpreter (Interp.cs) computes with. After NativeAOT's TypePreinit.cs
// (src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/TypePreinit.cs, MIT, Copyright (c) .NET Foundation): the same
// idea (a value is an integer, a float, a reference to an object the interpreter allocated, a struct, or a byref into
// a location), without NativeAOT's frozen-heap restrictions: il2native has no GC, so a preinitialized object may hold
// any reference, and the objects become data of the module (Emit.cs).
//
// On the evaluation stack and in locations a value is one of
//   int (int32, and native int: the target is wasm32), long, float, double, null, a <see cref="PObj"/>, a
//   <see cref="PStruct"/> (a value type's value), or a <see cref="PRef"/> (a managed pointer).
// Small integers are normalized to int when stored (Norm), so a load needs no extension.

/// <summary>A reference-type object the interpreter allocated (or a string literal).</summary>
internal abstract class PObj
{
    /// <summary>The interpretation that allocated it: only that one may change it (an object a nested static constructor
    /// left is as that constructor left it).</summary>
    public object? Owner;
}

internal sealed class PStr(string s, bool literal) : PObj
{
    public readonly string S = s;
    /// <summary>The string came from an ldstr: its address is the module's literal (one per text).</summary>
    public readonly bool Literal = literal;
}

internal sealed class PArr(ArrayType type, object?[] elems) : PObj
{
    public readonly ArrayType Type = type;
    public readonly object?[] E = elems;
}

internal sealed class PCls(DefType type) : PObj
{
    public readonly DefType Type = type;
    public readonly Dictionary<FieldDesc, object?> F = new();
}

/// <summary>A boxed value type (not Nullable: that boxes as its value or as null).</summary>
internal sealed class PBox(TypeDesc type, object? value) : PObj
{
    public readonly TypeDesc Type = type;
    public object? V = value;
}

/// <summary>A value type's value: its fields. Copied when it moves from one location to another.</summary>
internal sealed class PStruct(TypeDesc type)
{
    public readonly TypeDesc Type = type;
    public readonly Dictionary<FieldDesc, object?> F = new();

    public PStruct Clone()
    {
        var c = new PStruct(Type);
        foreach (var (k, v) in F) c.F[k] = v is PStruct s ? s.Clone() : v;
        return c;
    }

    public void CopyFrom(PStruct o)
    {
        foreach (var (k, v) in o.F) F[k] = v is PStruct s ? s.Clone() : v;
    }
}

/// <summary>A location a managed pointer can point into: a local, an argument, a field, an element, a static.</summary>
internal abstract class PLoc
{
    public abstract object? Load();
    public abstract void Store(object? v);
}

internal sealed class PCell(object?[] a, int i) : PLoc
{
    public override object? Load() => a[i];
    public override void Store(object? v) => a[i] = v;
    public override bool Equals(object? o) => o is PCell c && c.A == a && c.I == i;
    public override int GetHashCode() => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(a) * 31 + i;
    object?[] A => a;
    int I => i;
}

internal sealed class PFieldLoc(Dictionary<FieldDesc, object?> d, FieldDesc f) : PLoc
{
    public override object? Load() => d[f];
    public override void Store(object? v) => d[f] = v;
}

/// <summary>A managed pointer.</summary>
internal sealed class PRef(PLoc loc)
{
    public readonly PLoc Loc = loc;
    public object? Get() => Loc.Load();
    public void Set(object? v) => Loc.Store(v);
}

/// <summary>The handle of a field (ldtoken field): only RuntimeHelpers.InitializeArray reads it.</summary>
internal sealed class PFieldHandle(FieldDesc f)
{
    public readonly FieldDesc Field = f;
}

/// <summary>The interpretation cannot go on: the static constructor stays lazy.</summary>
internal sealed class PreinitFail(string reason, int depth = 0) : Exception(reason)
{
    public readonly int Depth = depth;
}

/// <summary>A System.Type object (typeof, GetType): one per type, compared by reference. It has no place in the module's
/// data (RuntimeType objects are made at run time, Type.FromId), so a static constructor that leaves one in a static or an
/// object stays lazy.</summary>
internal sealed class PTypeObj(TypeDesc t) : PObj
{
    public readonly TypeDesc T = t;
}

/// <summary>A RuntimeTypeHandle (ldtoken of a type).</summary>
internal sealed class PTypeHandle(TypeDesc t)
{
    public readonly TypeDesc T = t;
}
