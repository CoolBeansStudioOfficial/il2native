#nullable enable
using Il2Wasm.IL.Ir;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Memory;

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
}

sealed partial class SimpleGroups
{
    static partial void UniversalStructNodeHook(TypeDesc st, ref bool anyReference) => anyReference |= UniversalStructs.AnyReference(st);
}
