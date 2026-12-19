#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Reach.Dataflow;

internal static class ArrayTypeNameFacts
{
    // CoreCLR permits at most 32 dimensions.
    internal const int MaxArrayRank = 32;

    /// <summary>Type.GetType(string, ...), any overload: an array name ("Pear[,]") requests its metadata identity, so it is a rank-taking
    /// creator: a constant name gives its own ranks, any other every rank.</summary>
    internal static bool IsTypeGetType(MethodDesc m) => m.GetName() == "GetType" && !m.HasInstantiation && m.OwningType is MetadataType mt && mt.Module == mt.Context.SystemModule && mt.GetName() == "Type"
        && mt.GetNamespace() == "System" && m.Signature.IsStatic && m.Signature.Length >= 1 && m.Signature[0].IsString;

    /// <summary>The ranked Type.MakeArrayType(int) contract, not similarly named helpers.</summary>
    internal static bool IsMakeArrayType(MethodDesc m)
    {
        if (m.GetName() != "MakeArrayType" || m.HasInstantiation ||
            m.OwningType is not MetadataType owner || owner.Module != owner.Context.SystemModule ||
            m.Signature.IsStatic || m.Signature.Length != 1 ||
            !m.Signature[0].IsWellKnownType(WellKnownType.Int32)) return false;
        for (TypeDesc? t = owner; t != null; t = t.BaseType)
            if (t is MetadataType b && b.Module == owner.Context.SystemModule &&
                b.GetName() == "Type" && b.GetNamespace() == "System") return true;
        return false;
    }

    internal static bool IsRankedCreateInstance(MethodDesc m)
    {
        if (m.GetName() != "CreateInstance" || m.HasInstantiation ||
            !m.OwningType.IsWellKnownType(WellKnownType.Array) ||
            !m.Signature.IsStatic || m.Signature.Length < 2) return false;
        return m.Signature[1] is ArrayType ||
            m.Signature.Length is 3 or 4 && m.Signature[1].IsWellKnownType(WellKnownType.Int32);
    }

    internal static readonly bool ReflectedArraysDisabled = Environment.GetEnvironmentVariable("IL2NATIVE_NO_REFLECTED_ARRAYS") == "1";

    internal static readonly bool ScanDynamicTypesDisabled = Environment.GetEnvironmentVariable("IL2NATIVE_NO_SCAN_DYNTYPES") == "1";
    internal static readonly bool UniversalArraysDisabled = Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNIVERSAL_ARRAYS") == "1";

    internal static readonly bool MdTemplatesDisabled = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MD_TEMPLATES") == "1";
    internal static readonly bool OpenGenericsDisabled = Environment.GetEnvironmentVariable("IL2NATIVE_NO_OPEN_GENERICS") == "1";
    internal static readonly bool MadePointersDisabled = Environment.GetEnvironmentVariable("IL2NATIVE_NO_MADE_POINTERS") == "1";

    internal static bool CanonicalVectorFamilyEnabled => Il2Native.IL.Types.IlContext.CanonEnabled &&
        !ScanDynamicTypesDisabled && !ReflectedArraysDisabled && !MdTemplatesDisabled && !OpenGenericsDisabled;

    // This is a representation alternative for a real vector allocation whose
    // represented element may be a value type with no exact array layout.
    // Reading array metadata or merely taking the creator's address is not a witness.
    internal static TypeSystemContext? OpenVectorAllocation(MethodDesc call, ReadOnlySpan<Val> arguments)
    {
        if (ReflectedArraysDisabled || ScanDynamicTypesDisabled ||
            !call.OwningType.IsWellKnownType(WellKnownType.Array) ||
            call.GetName() != "CreateInstance" || !call.Signature.IsStatic ||
            call.Signature.Length != 2 || arguments.Length != 2 ||
            call.Signature[0] is not MetadataType type || type.Module != type.Context.SystemModule ||
            type.GetNamespace() != "System" || type.GetName() != "Type" ||
            !call.Signature[1].IsWellKnownType(WellKnownType.Int32)) return null;
        var element = arguments[0];
        var length = arguments[1];
        if (element.State is not (Val.S.Bottom or Val.S.NonNull or Val.S.Typed) ||
            element.Obj is not null || length.State == Val.S.Top ||
            length.IsInt(out _, out long max) && max < 0) return null;
        if (element.Type is { } exact && exact != type.Context.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false))
            return null; // a different exact Type implementation cannot allocate a vector here
        return type.Context;
    }

    internal static bool CanCreateClosedArrayOf(TypeDesc t) =>
        !t.IsByRef && !t.IsFunctionPointer && !t.IsVoid && !t.IsGenericDefinition &&
        !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true) &&
        t is not MetadataType { IsByRefLike: true } && !t.IsCanonicalSubtype(CanonicalFormKind.Any);

    /// <summary>A reachable fixed-rank Array.CreateInstance call with a known
    /// element and lengths that can succeed witnesses construction. A type-name
    /// lookup, a method address, or a guaranteed failure does not.</summary>
    internal static ArrayType? KnownReflectiveArrayConstruction(MethodDesc call, ReadOnlySpan<Val> arguments)
    {
        var sig = call.Signature;
        if (ReflectedArraysDisabled || !call.OwningType.IsWellKnownType(WellKnownType.Array) || !sig.IsStatic ||
            call.GetName() != "CreateInstance" || sig.Length is < 2 or > 4 || sig.Length != arguments.Length ||
            arguments[0] is not { State: Val.S.NonNull, Obj: TypeDesc type } ||
            !CanCreateClosedArrayOf(type)) return null;
        for (int i = 1; i < sig.Length; i++)
            if (!sig[i].IsWellKnownType(WellKnownType.Int32) ||
                arguments[i].IsInt(out _, out long maximum) && maximum < 0) return null;
        int rank = sig.Length - 1;
        return rank == 1 ? type.MakeArrayType() : type.MakeArrayType(rank);
    }

    internal static void DeclareAllocationRank(MethodDesc method, Node call, Sccp values, IDepSink sink)
    {
        void Rank(int rank) => sink.Static(new ReflectiveArrayRankDemandNode(method, ReflectiveArrayRankUse.Allocation, rank),
            rank == 0 ? "a reflective array allocation with unknown rank" : "a reflective array allocation rank");
        if (call.Op != Opc.Call) { Rank(0); return; }
        if (values.Operand(call, 0).State == Val.S.Const) return; // null element type
        if (method.Signature[1] is not ArrayType)
        {
            for (int i = 1; i < call.A.Length; i++)
                if (values.Operand(call, i).IsInt(out _, out long hi) && hi < 0) return;
            Rank(call.A.Length - 1);
            return;
        }
        var lengths = values.Operand(call, 1);
        if (lengths.State == Val.S.Const ||
            call.A.Length > 2 && values.Operand(call, 2).State == Val.S.Const) return;
        // A new array's length cannot be changed even if its contents escape.
        if (call.A[1] is { Op: Opc.NewArr } source && values.Operand(source, 0).IsInt(out long minRank, out long maxRank))
        {
            int first = (int)Math.Clamp(minRank, call.A.Length == 2 ? 2 : 1, MaxArrayRank + 1);
            int last = (int)Math.Clamp(maxRank, 0, MaxArrayRank);
            for (int rank = first; rank <= last; rank++) Rank(rank);
        }
        else if (lengths.State != Val.S.Top) Rank(0);
    }

    /// <summary>The ranks of the arrays that are not vectors a type name asks for, generic arguments' included: `[*]` is 1, `[,]` 2, ...; `[]` is a
    /// vector (none). A rank .NET refuses (above 32) gives nothing (.NET's error).</summary>
    internal static IEnumerable<int> NameRanks(string name)
    {
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] != '[') continue;
            int j = i + 1;
            if (j + 1 < name.Length && name[j] == '*' && name[j + 1] == ']') { yield return 1; continue; }
            int commas = 0;
            while (j < name.Length && name[j] == ',') { commas++; j++; }
            if (commas > 0 && j < name.Length && name[j] == ']' && commas + 1 <= MaxArrayRank) yield return commas + 1;
        }
    }
}
