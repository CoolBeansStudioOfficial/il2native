#nullable enable
using System;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

/// <summary>How the IR holds a value of each type, and its evaluation stack type.</summary>
public static class Kinds
{
    /// <summary>A field's type, or null when it does not load (a type missing from its assembly): .NET loads the field's
    /// class without it (a reference field needs no layout of its type), and only code that names the field fails, at run
    /// time (ThrowingBodies). Such a field holds nothing but null.</summary>
    public static TypeDesc? FieldTypeOrNull(FieldDesc f)
    {
        try { return f.FieldType; }
        catch (TypeSystemException) { return null; }
    }

    public static VK Of(TypeDesc t)
    {
        switch (t.Category)
        {
            case TypeFlags.Void: return VK.Void;
            case TypeFlags.Boolean: case TypeFlags.Char: case TypeFlags.SByte: case TypeFlags.Byte:
            case TypeFlags.Int16: case TypeFlags.UInt16: case TypeFlags.Int32: case TypeFlags.UInt32:
                return VK.I32;
            case TypeFlags.Int64: case TypeFlags.UInt64: return VK.I64;
            case TypeFlags.IntPtr: case TypeFlags.UIntPtr: case TypeFlags.Pointer: case TypeFlags.FunctionPointer: case TypeFlags.ByRef:
                return VK.Ptr;
            case TypeFlags.Single: return VK.F32;
            case TypeFlags.Double: return VK.F64;
            case TypeFlags.Enum: return Of(t.UnderlyingType);
            case TypeFlags.Class: case TypeFlags.Interface: case TypeFlags.Array: case TypeFlags.SzArray: return VK.Ref;
            case TypeFlags.ValueType: case TypeFlags.Nullable: return VK.Struct;
            default: throw new NotSupportedException($"type {t} ({t.Category})");
        }
    }

    public static StackType StackOf(TypeDesc t) => t.Category switch
    {
        TypeFlags.IntPtr or TypeFlags.UIntPtr or TypeFlags.Pointer or TypeFlags.FunctionPointer => StackType.NativeInt,
        TypeFlags.ByRef => StackType.ByRef,
        TypeFlags.Enum => StackOf(t.UnderlyingType),
        _ => Of(t) switch
        {
            VK.I32 => StackType.Int32, VK.I64 => StackType.Int64, VK.F32 or VK.F64 => StackType.Float, VK.Ref => StackType.ObjRef, VK.Struct => StackType.ValueType,
            _ => StackType.None,
        },
    };

    /// <summary>The bytes a value of the type takes in memory (a field, an element): small integers their own size.</summary>
    public static int SizeOf(TypeDesc t) => t.Category switch
    {
        TypeFlags.Boolean or TypeFlags.SByte or TypeFlags.Byte => 1,
        TypeFlags.Char or TypeFlags.Int16 or TypeFlags.UInt16 => 2,
        TypeFlags.Int64 or TypeFlags.UInt64 or TypeFlags.Double => 8,
        TypeFlags.Enum => SizeOf(t.UnderlyingType),
        TypeFlags.ValueType or TypeFlags.Nullable when IsUniversal(t) => throw new InvalidOperationException($"{t}: a universal value's size is read from its descriptor at run time (Lower/UniversalLowering.cs)"),
        TypeFlags.ValueType or TypeFlags.Nullable => ((DefType)t).InstanceFieldSize.AsInt,
        _ => 4,
    };

    /// <summary>A value of the type holds __UniversalCanon by value (T, KeyValuePair&lt;T,int&gt;, Nullable&lt;T&gt; in universal code): a VK.Struct whose
    /// size, alignment and references are known at run time only, from its descriptor (a TypeSize/Desc dictionary slot). A reference type over __UniversalCanon (List&lt;T&gt;) is an ordinary reference.</summary>
    public static bool IsUniversal(TypeDesc t) =>
        t.Category is TypeFlags.ValueType or TypeFlags.Nullable && t.IsCanonicalSubtype(CanonicalFormKind.Universal);

    /// <summary>`box T` can be null: a Nullable&lt;T&gt; without a value boxes as null (ECMA-335 III.4.1), and so can __UniversalCanon itself, which
    /// stands for any type argument, a Nullable or a reference one included. A struct over it (KeyValuePair&lt;T,int&gt;) boxes as a new object.
    /// Every fold that takes a box for not null asks this (without universal code it is IsNullable).</summary>
    public static bool BoxMayBeNull(TypeDesc t) => t.IsNullable || t == t.Context.UniversalCanonType;

    /// <summary>A value of the type holds counts: a reference, or a struct with references in it.</summary>
    /// <summary>(A universal value may hold references: counted, its descriptor says which at run time.)</summary>
    public static bool Counted(TypeDesc t) => Of(t) switch { VK.Ref => true, VK.Struct => IsUniversal(t) || ((DefType)t).ContainsGCPointers, _ => false };

    public static bool IsStruct(TypeDesc t) => Of(t) == VK.Struct;

    public static bool IsSigned(TypeDesc t) => t.Category switch
    {
        TypeFlags.SByte or TypeFlags.Int16 or TypeFlags.Int32 or TypeFlags.Int64 or TypeFlags.IntPtr => true,
        TypeFlags.Enum => IsSigned(t.UnderlyingType),
        _ => false,
    };
}
