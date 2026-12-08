#nullable enable
using System.Collections.Generic;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

// Shift 4 piece B's implementations of shift 2's hooks (7f327060, coord/shift-4-univ 01:47): a universal value (__UniversalCanon, or a struct
// with one inside) is any value type, laid out at run time from its descriptor, so the cycle analysis takes it for a struct that may hold any
// reference. In a program without universal code no type is universal and nothing changes.

static class UniversalStructs
{
    /// <summary>The struct is universal or has a universal field, nested structs' too.</summary>
    internal static bool AnyReference(TypeDesc st)
    {
        if (Kinds.IsUniversal(st)) return true;
        if (!st.IsValueType || !st.IsCanonicalSubtype(CanonicalFormKind.Universal)) return false;
        foreach (var f in st.GetFields())
            if (!f.IsStatic && Kinds.Of(f.FieldType) == VK.Struct && AnyReference(f.FieldType)) return true;
        return false;
    }
}

public sealed partial class ProgramSolution
{
    static partial void UniversalStructNodeHook(TypeDesc st, ref bool anyReference) => anyReference |= UniversalStructs.AnyReference(st);

    static readonly bool s_noUniversalCone = System.Environment.GetEnvironmentVariable("IL2NATIVE_NO_UNIVERSAL_CONE") == "1";

    /// <summary>(Solver.cs ConeOf) an object of an exact type made at run time over a value type (Holder&lt;Pair&gt; from
    /// MakeGenericType) is its universal template's (Holder&lt;__UniversalCanon&gt;), which no CanCastTo to the exact static type
    /// (IGet&lt;Pair&gt;, Holder&lt;Pair&gt;) finds: each constructed universal template that casts to the static type's universal form
    /// joins its cone (c660: the cycle Node -> Holder -> Pair.Ref -> Node). IL2NATIVE_NO_UNIVERSAL_CONE=1: not</summary>
    partial void UniversalConeHook(TypeDesc t, ref int[] cone)
    {
        if (s_noUniversalCone || !t.HasInstantiation || t.IsCanonicalSubtype(CanonicalFormKind.Any)) return;
        var tu = t.ConvertToCanonForm(CanonicalFormKind.Universal);
        if (tu == t) return;
        List<int>? add = null;
        var have = new HashSet<int>(cone);
        for (int i = 0; i < _all!.Length; i++)
        {
            var u = _all[i];
            if (have.Contains(i) || !u.IsCanonicalSubtype(CanonicalFormKind.Universal)) continue;
            if (u == tu || u.CanCastTo(tu)) (add ??= []).Add(i);
        }
        if (add == null) return;
        add.AddRange(cone);
        add.Sort();
        cone = add.ToArray();
    }
}

sealed partial class SimpleGroups
{
    static partial void UniversalStructNodeHook(TypeDesc st, ref bool anyReference) => anyReference |= UniversalStructs.AnyReference(st);
}
