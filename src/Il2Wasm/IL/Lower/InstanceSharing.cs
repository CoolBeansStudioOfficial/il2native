#nullable enable
using System;
using Il2Wasm.Wasm;
using Internal.TypeSystem;

namespace Il2Wasm.IL.Lower;

// Exact instances share code (docs/design/SHIFT-4.md 2.4, piece D).
//
// Phase 1: the instance families. Wasm/ShareConstants.cs merges the instantiations of one generic definition whose
// bodies differ only in constants and in which function of one signature they call (through the table, the callee's
// index a hidden parameter, as .NET's shared code takes its generic dictionary). It finds the members of such a
// family by WasmFunction.Family, which the operation-tree front end set (Lowering.GenericFamily) and the IL front end
// never did: every family was a set of unrelated functions to the pass, so an instance calling its own sibling
// (IntroSort<R1> calling PickPivotAndPartition<R1>, Select<R1,int> making SelectListIterator<R1,int>) kept a body per
// instance. SetFamily is called where a method's function is made (IlCompiler.FunctionFor, VariantFor), beside
// SetFrame. IL2WASM_NO_SHARE_INSTANCES=1: no families (the module as before this piece).
public sealed partial class IlCompiler
{
    static readonly bool s_noShareInstances = Environment.GetEnvironmentVariable("IL2WASM_NO_SHARE_INSTANCES") == "1";

    /// <summary>The generic definition a method's function is an instantiation of (a generic method, or a method of
    /// a generic type, at any nesting), with the variant's suffix: functions of one family may share one body
    /// (ShareConstants). Not generic: no family.</summary>
    internal static void SetFamily(WasmFunction f, MethodDesc m, string suffix = "")
    {
        if (s_noShareInstances) return;
        bool generic = m.HasInstantiation;
        bool allRef = true;
        foreach (var a in m.Instantiation) allRef &= !a.IsValueType && !a.IsByRefLike && !a.IsPointer && !a.IsFunctionPointer;
        for (var t = m.OwningType as MetadataType; t != null; t = t.ContainingType)
        {
            if (t.HasInstantiation) generic = true;
            foreach (var a in t.Instantiation) allRef &= !a.IsValueType && !a.IsByRefLike && !a.IsPointer && !a.IsFunctionPointer;
        }
        if (!generic) return;
        f.Family = m.GetTypicalMethodDefinition().ToString() + suffix;
        f.RefFamily = allRef;
    }
}
