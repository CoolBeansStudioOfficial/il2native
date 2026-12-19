#nullable enable
using System.Collections.Generic;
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
