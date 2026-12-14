#nullable enable
using System;
using System.Collections.Generic;
using Internal.TypeSystem;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// Exact instances share code.
//
// Phase 1: the instance families. Wasm/ShareConstants.cs merges the instantiations of one generic definition whose
// bodies differ only in constants and in which function of one signature they call (through the table, the callee's
// index a hidden parameter, as .NET's shared code takes its generic dictionary). It finds the members of such a
// family by LowFunction.Family, which the operation-tree front end set (Lowering.GenericFamily) and the IL front end
// never did: every family was a set of unrelated functions to the pass, so an instance calling its own sibling
// (IntroSort<R1> calling PickPivotAndPartition<R1>, Select<R1,int> making SelectListIterator<R1,int>) kept a body per
// instance. SetFamily is called where a method's function is made (IlCompiler.FunctionFor, VariantFor), beside
// SetFrame.
public sealed partial class IlCompiler
{
    static readonly bool s_valueFamilies = Environment.GetEnvironmentVariable("IL2NATIVE_SHARE_VALUE_FAMILIES") == "1";

    /// <summary>The generic definition a method's function is an instantiation of (a generic method, or a method of
    /// a generic type, at any nesting), with the variant's suffix: functions of one family may share one body
    /// (ShareConstants). Not generic: no family.</summary>
    internal static void SetFamily(LowFunction f, MethodDesc m, string suffix = "")
    {
        bool generic = m.HasInstantiation;
        bool allRef = true;
        foreach (var a in m.Instantiation) allRef &= !a.IsValueType && !a.IsByRefLike && !a.IsPointer && !a.IsFunctionPointer;
        for (var t = m.OwningType as MetadataType; t != null; t = t.ContainingType)
        {
            if (t.HasInstantiation) generic = true;
            foreach (var a in t.Instantiation) allRef &= !a.IsValueType && !a.IsByRefLike && !a.IsPointer && !a.IsFunctionPointer;
        }
        // (the family is the canonical form, as .NET shares code: reference arguments __Canon, value arguments exact.
        // Select<A,int> and Select<B,int> are one family; IntroSort<int> keeps its own code, whose calls of its
        // siblings stay direct, where the engine inlines them, and does not join IntroSort<string> to call its
        // comparisons through the table. IL2NATIVE_SHARE_VALUE_FAMILIES=1: one family per definition.)
        // An instance over value types only is its own canonical form, a family of one: none, so that it still
        // shares with its likes by constants alone (SharedArrayPool<int>.Return and <char>'s), as before families.
        if (!generic) return;
        var canon = m.GetCanonMethodTarget(CanonicalFormKind.Specific);
        if (!s_valueFamilies && canon == m) return;
        f.Family = (s_valueFamilies ? m.GetTypicalMethodDefinition() : canon).ToString() + suffix;
        f.RefFamily = allRef;
    }

    // ------------------------------------------------------------------ the dataflow engine's hooks (declared in IlCompiler.cs)

    /// <summary>SetFamilyHook, called after SetFrame where a method's function is made (FunctionFor, VariantFor).</summary>
    static partial void SetFamilyHook(LowFunction f, MethodDesc m, string suffix) => SetFamily(f, m, suffix);

    IDispatchCases? _dispatchCases;

    /// <summary>DispatchCasesHook, asked by the dispatch writer for a stub's cases (Lower/DispatchCases.cs: one per class of
    /// identical implementations, then universal adapters).</summary>
    partial void DispatchCasesHook(MethodDesc slot, List<(TypeDesc type, MethodDesc impl)> candidates, ref IReadOnlyList<(int[] typeIds, LowFunction fn, bool box)>? cases)
        => cases = (_dispatchCases ??= new DispatchCases(t => _finalIds[_typeIds[t]], FunctionFor, this)).Cases(slot, candidates);

    /// <summary>DispatchCasesAllHook: every stub's cases (DispatchCases.CasesAll).</summary>
    partial void DispatchCasesAllHook(List<(MethodDesc slot, List<(TypeDesc type, MethodDesc impl)> candidates)> stubs, IReadOnlyList<(int[] typeIds, LowFunction fn, bool box)>?[] cases)
        => (_dispatchCases ??= new DispatchCases(t => _finalIds[_typeIds[t]], FunctionFor, this)).CasesAll(stubs, cases);
}
