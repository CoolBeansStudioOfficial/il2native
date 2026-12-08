#nullable enable
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

// Shift 4 piece B (universal shared code, docs/design/SHIFT-4.md 2.2): the implementations of the Importer's two hooks.
// Both are false or null without a universal template (IlContext.UniversalActive off, or no __UniversalCanon in the type).
public sealed partial class Importer
{
    /// <summary>A universal template's bodies get runtime-determined lookups, as a __Canon template's do.</summary>
    partial void UniversalTemplateHook(TypeDesc t, ref bool yes) { if (IlContext.UniversalActive && IlContext.IsUniversalTemplate(t)) yes = true; }

    /// <summary>In universal code, the callee with each argument canonicalized on its own, keeping __UniversalCanon.</summary>
    partial void UniversalCalleeHook(MethodDesc m, ref MethodDesc? callee) { if (IlContext.UniversalActive) callee = IlContext.UniversalCallee(m); }
}
