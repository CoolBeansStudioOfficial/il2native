#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Reach;
using Internal.TypeSystem;

namespace Il2Native.IL.Memory;

// The runtime makes objects of a type it is given as a type object, a box from a
// type id: RuntimeHelpers.InternalBox's value branch (RuntimeHelpers.Box, Enum.ToObject, RuntimeType.AllocateValueType),
// RuntimeType.CreateInstanceInternal (Activator.CreateInstance of a value type) and RuntimeHelpers.GetUninitializedObjectInternal.
// No IR names the type, so the reach never constructed it, and a virtual call on such a box had no case for it: a trap
// where .NET gives a value. The rule: once one of those sites is reached, every value type a type object can exist for is
// constructed. "A type object can exist for T" is the closure of the reached methods' type objects (typeof, ldtoken, mkrefany,
// a constant Type.GetType name) and the constructed types (GetType), over the relations lowering's reflectable types are
// closed over (ReflectedTypeRelations.Visit, every relation here: a superset of CloseTypeIds'). With every type reflectable
// (IL2NATIVE_NO_REFLECTABLE_TYPES=1, no constant propagation) it is seeded too with the value types of the reached methods'
// signatures and locals and of the constructed types' fields, the types lowering gives ids to. It grows with the reach (new
// type objects, new constructed types) and is run to a fixed point in Reach's loop; a pass seeds in a stable order.
// Lowering makes more types reflectable than the reach sees (attribute data, member records, canonical lookups, ...): those are
// not mirrored here (twins of lowering-time decisions would drift). At the end of each round's lowering
// (IlCompiler.BoxFromIdRound) the boxable types of lowering's own reflectable closure that are not constructed are constructed
// by lowering and seed the next round, which is asked for; with no round after it, lowering's construction alone covers them.
// The end of lowering checks the rest (IlCompiler.CheckBoxesFromIds): a reflectable value type a lowered site can make that
// is not constructed (one only GenerateLate made reflectable) is a compile error, not a trap. No switch: off, the trap comes
// back. IL2NATIVE_BOXFROMID_TRACE=1: the types the round step constructs.
// IL2NATIVE_BOXFROMID_DROP=<name>: (a test of that check) types whose name holds it are never seeded, by the reach or the round step.
// IL2NATIVE_BOXFROMID_CHECK=warn (a diagnostic setting): the check's error, and the round step's when no
// round is left, are printed to stderr once each and the compile goes on, so that a whole suite can be run past a gap.
public sealed partial class Solver
{
    static readonly string? s_boxFromIdDrop = Environment.GetEnvironmentVariable("IL2NATIVE_BOXFROMID_DROP") is { Length: > 0 } d ? d : null;

    bool _boxFromIdReached;
    readonly HashSet<TypeDesc> _typeObjects = [];
    readonly List<TypeDesc> _typeObjectList = [];
    int _typeObjectsClosed, _boxScanMethods, _boxScanConstructed;
    readonly Dictionary<TypeDesc, List<TypeDesc>> _szArraysOf = new();

    /// <summary>A method that makes an object of a type given as a type object (its id from a RuntimeType).</summary>
    public static bool IsBoxFromIdSite(MethodDesc m)
    {
        if (m.OwningType is not MetadataType ot || ot.Module != ot.Context.SystemModule) return false;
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
        // it has no layout of its own, a box of one is of a made instance, a type of its own at run time.
        // IL2NATIVE_NO_BOXID_UNIVERSAL_SKIP=1: not)
        && (s_noBoxIdUniversalSkip || !t.IsCanonicalSubtype(CanonicalFormKind.Universal));
    static readonly bool s_noBoxIdUniversalSkip = Environment.GetEnvironmentVariable("IL2NATIVE_NO_BOXID_UNIVERSAL_SKIP") == "1";

    // Explicit reach input, not a constructed receiver. Only an executable boxing
    // site can activate the existing box-from-type-ID rule for these identities.
    internal void SeedExposedTypeObjects(IEnumerable<TypeDesc> types)
    {
        foreach (var t in types) AddTypeObject(t);
    }

    void AddTypeObject(TypeDesc t)
    {
        if (_typeObjects.Add(t)) _typeObjectList.Add(t);
    }

    /// <summary>Once a box-from-id site is reached: the closure brought up to date and its value types constructed. True when
    /// it constructed some (Reach runs again).</summary>
    bool BoxesFromIds()
    {
        if (!_boxFromIdReached)
        {
            foreach (var m in _order) if (IsBoxFromIdSite(m)) { _boxFromIdReached = true; break; }
            if (!_boxFromIdReached) return false;
        }
        bool all = ReflectedTypeRelations.AllReflectable;
        // (the sources: the reached methods' type objects, and in the all-reflectable modes their signatures' and locals' types)
        for (; _boxScanMethods < _order.Count; _boxScanMethods++)
        {
            var m = _order[_boxScanMethods];
            // (run when the work queue is empty: every method in _order is imported)
            if (!_units.TryGetValue(m, out var u) || u?.Summary is not { } s) continue;
            foreach (var t in s.TypeObjects) AddTypeObject(t);
            if (s.Flow != null) foreach (var t in s.Flow.NamedTypes) AddTypeObject(t);
            if (all)
            {
                AddTypeObject(m.Signature.ReturnType);
                for (int i = 0; i < m.Signature.Length; i++) AddTypeObject(m.Signature[i]);
                if (u.Il?.GetLocals() is { } locals) foreach (var l in locals) AddTypeObject(l.Type);
            }
        }
        // (the constructed types, and in the all-reflectable modes their fields' types)
        for (; _boxScanConstructed < _constructed.Count; _boxScanConstructed++)
        {
            var t = _constructed[_boxScanConstructed];
            if (t is ArrayType { IsSzArray: true } sz)
            {
                if (!_szArraysOf.TryGetValue(sz.ElementType, out var l)) _szArraysOf[sz.ElementType] = l = [];
                l.Add(sz);
            }
            AddTypeObject(t);
            if (all && t is MetadataType mt) foreach (var f in mt.GetFields()) AddTypeObject(f.FieldType);
        }
        // (closed over the type-object relations, every one; array_of over the constructed single-dimension arrays, the types
        // here that lowering's _types has: an array type only a cast names leads to nothing but its element and System types)
        for (; _typeObjectsClosed < _typeObjectList.Count; _typeObjectsClosed++)
        {
            var t = _typeObjectList[_typeObjectsClosed];
            ReflectedTypeRelations.Visit(t, _ => true, true, () => _szArraysOf.TryGetValue(t, out var l) ? l : [], AddTypeObject);
        }
        var seed = new List<TypeDesc>();
        for (; _boxableScanned < _typeObjectList.Count; _boxableScanned++)
        {
            var t = _typeObjectList[_boxableScanned];
            if (!IsBoxableFromId(t) || !BoxFromIdSeedable(t)) continue;
            BoxFromIdTypes.Add(t);
            if (!_constructedSet.Contains(t)) seed.Add(t);
        }
        if (seed.Count == 0) return false;
        seed.Sort((a, b) => string.CompareOrdinal(StableKey.Of(a), StableKey.Of(b)));
        foreach (var t in seed) Construct(t);
        return true;
    }

    int _boxableScanned;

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
