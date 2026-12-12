#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Lower;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

// The runtime makes objects of a type it is given as a type object, a box from a
// type id: RuntimeHelpers.InternalBox's value branch (RuntimeHelpers.Box, Enum.ToObject, RuntimeType.AllocateValueType),
// RuntimeType.CreateInstanceInternal (Activator.CreateInstance of a value type) and RuntimeHelpers.GetUninitializedObjectInternal.
// No IR names the type, so the reach never constructed it, and a virtual call on such a box had no case for it: a trap
// where .NET gives a value. The rule: once one of those sites is reached, every value type a type object can exist for is
// constructed. "A type object can exist for T" is the closure of the reached methods' type objects (typeof, ldtoken, mkrefany,
// a constant Type.GetType name) and the constructed types (GetType), over the relations lowering's reflectable types are
// closed over (IlCompiler.TypeObjectRelations, every relation here: a superset of CloseTypeIds'). It is computed over the load
// (Solver.Load); the engine marks its types constructed before the solve (the BoxFromIdClosure nodes, Lower/GeneratorNeeds.cs: the same closure, a type at a time), so the load has them.
// Lowering makes more types reflectable than the load sees (attribute data, member records, canonical lookups, ...): those are
// not mirrored here (twins of lowering-time decisions would drift). At the end of lowering (IlCompiler.BoxFromIdRound) the
// boxable types of lowering's own reflectable closure that are not constructed are constructed by lowering; one the scan did not
// mark live fails the compile (CompileClosed). The end of lowering checks the rest (IlCompiler.CheckBoxesFromIds): a reflectable
// value type a lowered site can make that is not constructed (one only GenerateLate made reflectable) is a compile error, not a
// trap. No switch: off, the trap comes back. IL2NATIVE_BOXFROMID_TRACE=1: the types the step after lowering constructs.
// IL2NATIVE_BOXFROMID_DROP=<name>: (a test of that check) types whose name holds it are never seeded, by the load or the step.
// IL2NATIVE_BOXFROMID_CHECK=warn (a diagnostic setting): the check's error is printed to stderr once and the compile goes on,
// so that a whole suite can be run past a gap.
public sealed partial class Solver
{
    static readonly string? s_boxFromIdDrop = Environment.GetEnvironmentVariable("IL2NATIVE_BOXFROMID_DROP") is { Length: > 0 } d ? d : null;

    /// <summary>A method that makes an object of a type given as a type object (its id from a RuntimeType).</summary>
    public static bool IsBoxFromIdSite(MethodDesc m)
    {
        if (m.OwningType is not MetadataType { } ot) return false;
        string name = m.GetName();
        if (ot.GetNamespace() == "System.Runtime.CompilerServices" && ot.GetName() == "RuntimeHelpers")
            return name is "InternalBox" or "InternalBoxValue" or "GetUninitializedObjectInternal";
        return ot.GetNamespace() == "System" && ot.GetName() == "RuntimeType" && name == "CreateInstanceInternal";
    }

    /// <summary>A value type a box from a type id can be of: a concrete one that is not by-ref-like and not Nullable`1 (a box of
    /// a Nullable is its value's).</summary>
    public static bool IsBoxableFromId(TypeDesc t) =>
        t.IsValueType && !t.IsByRef && !t.IsPointer && !t.IsFunctionPointer && !t.IsNullable && t is DefType { IsByRefLike: false }
        && !t.IsGenericDefinition && !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)
        // (__UniversalCanon, a value type the universal array makes reflectable, is a placeholder of shared code: no object is of it)
        && !t.Context.IsCanonicalDefinitionType(t, CanonicalFormKind.Any)
        // (and a value type over it, a universal template (t483: List<__UniversalCanon>.Enumerator, a type object of shared code):
        // it has no layout of its own, a box of one is of a made instance, a type of its own at run time).
        && !t.IsCanonicalSubtype(CanonicalFormKind.Universal);

    /// <summary>Once a box-from-id site is loaded: the closure of the loaded methods' type objects and the constructed types, and
    /// its boxable value types (BoxFromIdTypes). The engine marked them, before the solve (Lower/GeneratorNeeds.cs, GenKind.BoxFromIdClosure).</summary>
    void BoxesFromIds()
    {
        bool site = false;
        foreach (var m in _order) if (IsBoxFromIdSite(m)) { site = true; break; }
        if (!site) return;
        var summaries = new List<MethodSummary>();
        foreach (var m in _order) if (_units[m]?.Summary is { } s) summaries.Add(s);
        BoxFromIdTypes.AddRange(BoxFromIdTypesOf(summaries, _constructed));
    }

    /// <summary>The boxable value types a type object can exist for: the closure of the summaries' type objects and the constructed types.
    /// The solver's load (BoxesFromIds); the engine's form is its relations a type at a time (Lower/GeneratorNeeds.cs, GenKind.BoxFromIdClosure, by IlCompiler.TypeObjectRelations), over the same live set.</summary>
    public static List<TypeDesc> BoxFromIdTypesOf(IEnumerable<MethodSummary> summaries, IEnumerable<TypeDesc> constructed)
    {
        var typeObjects = new HashSet<TypeDesc>();
        var typeObjectList = new List<TypeDesc>();
        void AddTypeObject(TypeDesc t) { if (typeObjects.Add(t)) typeObjectList.Add(t); }
        // (the sources: the loaded methods' type objects)
        foreach (var s in summaries)
        {
            foreach (var t in s.TypeObjects) AddTypeObject(t);
            if (s.Flow != null) foreach (var t in s.Flow.NamedTypes) AddTypeObject(t);
        }
        // (the constructed types)
        var szArraysOf = new Dictionary<TypeDesc, List<TypeDesc>>();
        foreach (var t in constructed)
        {
            if (t is ArrayType { IsSzArray: true } sz)
            {
                if (!szArraysOf.TryGetValue(sz.ElementType, out var l)) szArraysOf[sz.ElementType] = l = [];
                l.Add(sz);
            }
            AddTypeObject(t);
        }
        // (closed over the type-object relations, every one; array_of over the constructed single-dimension arrays, the types
        // here that lowering's _types has: an array type only a cast names leads to nothing but its element and System types)
        for (int i = 0; i < typeObjectList.Count; i++)
        {
            var t = typeObjectList[i];
            IlCompiler.TypeObjectRelations(t, _ => true, true, () => szArraysOf.TryGetValue(t, out var l) ? l : [], AddTypeObject);
        }
        var boxable = new List<TypeDesc>();
        foreach (var t in typeObjectList)
            if (IsBoxableFromId(t) && BoxFromIdSeedable(t)) boxable.Add(t);
        return boxable;
    }

    static readonly bool s_boxFromIdWarn = Environment.GetEnvironmentVariable("IL2NATIVE_BOXFROMID_CHECK") == "warn";
    static readonly HashSet<string> s_boxFromIdWarned = [];

    /// <summary>A gap the box-from-id round found (the end-of-lowering check, or the round step with no round left): a compile error, or with
    /// IL2NATIVE_BOXFROMID_CHECK=warn the same line on stderr, once per line in the process.</summary>
    public static void BoxFromIdGap(string message)
    {
        if (!s_boxFromIdWarn) throw new InvalidOperationException(message);
        lock (s_boxFromIdWarned) if (s_boxFromIdWarned.Add(message)) Console.Error.WriteLine(message);
    }

    /// <summary>Not a type IL2NATIVE_BOXFROMID_DROP names (the test of the end check: neither the reach nor the round step seeds it).</summary>
    public static bool BoxFromIdSeedable(TypeDesc t) => s_boxFromIdDrop == null || !t.ToString()!.Contains(s_boxFromIdDrop);

    /// <summary>The value types a box from a type id can be of (constructed here), in the order found: lowering constructs them
    /// too when it lowers a site (IlCompiler.CompileMethodCore), so that its dispatch and destroy cover them.</summary>
    public readonly List<TypeDesc> BoxFromIdTypes = [];
}
