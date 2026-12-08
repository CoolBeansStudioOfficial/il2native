#nullable enable
using System;
using System.Collections.Generic;
using Il2Native.IL.Types;
using Il2Native.IL.Ir;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

// the RuntimeType of each type a typeof names is data, laid
// out here as an immortal object (count -1, RuntimeType's id, hash 0, its handle's value the type's id, the rest 0), and
// typeof(T) is that object's address: no call of Type.FromId, no allocation, no count (RuntimeType is [ImmortalInstances],
// so a typeof value's counts were elided already). The objects' table, Rt.PreallocatedTypes ([count, then (id, address)
// pairs sorted by id]), is how RuntimeType.Make finds the same object for the id the first time FromId asks for it
// (GetType, a handle, a made type that is the program's own: DynTypes.Intern gives the static id), so an id still has
// one object. The hash word and the cache field are written at run time as any object's (HashOf, MakeCache: CAS), and the
// data is writable memory. IL2NATIVE_NO_RT_PREALLOC=1: none, typeof calls FromId as before.
public sealed partial class IlCompiler
{
    static readonly bool s_noRtPrealloc = Environment.GetEnvironmentVariable("IL2NATIVE_NO_RT_PREALLOC") == "1";

    readonly Dictionary<TypeDesc, Blob?> _rtEntries = new();
    readonly List<TypeDesc> _rtEntryOrder = [];
    Blob? _rtTable;
    bool _rtLaidOut;
    (MetadataType Type, int ValueOffset)? _rtLayout;
    bool _rtLayoutAsked;

    /// <summary>RuntimeType and the offset of its handle's value in its objects (Type._impl, RuntimeTypeHandle.value), from
    /// the type system's layout; null where CoreLib has no such fields (the tests' stub CoreLib).</summary>
    (MetadataType Type, int ValueOffset)? RtLayout()
    {
        if (_rtLayoutAsked) return _rtLayout;
        _rtLayoutAsked = true;
        if (_ctx.SystemModule.GetType("System"u8, "RuntimeType"u8, throwIfNotFound: false) is not MetadataType rt) return null;
        FieldDesc? impl = null;
        for (var t = (DefType?)rt; t != null && impl == null; t = t.BaseType)
            foreach (var f in t.GetFields()) if (!f.IsStatic && f.GetName() == "_impl") { impl = f; break; }
        if (impl?.FieldType is not MetadataType handle || !handle.IsValueType) return null;
        FieldDesc? value = null; int count = 0;
        foreach (var f in handle.GetFields()) if (!f.IsStatic) { value = f; count++; }
        if (count != 1 || value == null || Kinds.SizeOf(value.FieldType) != 4) return null;
        _rtLayout = (rt, IlContext.FieldOffset(impl) + IlContext.FieldOffset(value));
        return _rtLayout;
    }

    /// <summary>Whether typeof(T) is a preallocated object: T a type of the program's own (not shared code's type argument,
    /// not a by-ref, nothing open but a generic definition). The same answer at lowering and at the layout, from T alone.</summary>
    internal bool PreallocatedType(TypeDesc t) =>
        !s_noRtPrealloc && !t.IsByRef && !t.IsCanonicalSubtype(CanonicalFormKind.Any) && t != t.Context.UniversalCanonType
        && (t.IsGenericDefinition || !t.ContainsSignatureVariables(treatGenericParameterLikeSignatureVariable: true)) && RtLayout() != null;

    static readonly bool s_noPreinitTypeof = Environment.GetEnvironmentVariable("IL2NATIVE_NO_PREINIT_TYPEOF") == "1";
    /// <summary>IL2NATIVE_PREINIT_TYPEOF_BREAK=1 (SPEC 7 twin, the rule broken): the static is left holding another type's
    /// preallocated object (string's) instead of typeof(T)'s, so identity and name differ from typeof (f923 fails).</summary>
    static readonly bool s_preinitTypeofBreak = Environment.GetEnvironmentVariable("IL2NATIVE_PREINIT_TYPEOF_BREAK") == "1";
    static TypeDesc BrokenTypeOf(TypeDesc t) => t.Context.GetWellKnownType(WellKnownType.String);

    /// <summary>a Type object a static constructor leaves in the data (a typeof constant, Preinit's PTypeObj) is accepted when
    /// typeof(T) is a preallocated object: the static holds that object, so it is the one typeof, GetType and FromId give. The
    /// reach's walk (the dataflow engine's Host) and the layout's (Preinit/Emit.cs) ask this one predicate, from T alone.
    /// IL2NATIVE_NO_PREINIT_TYPEOF=1 (or IL2NATIVE_NO_RT_PREALLOC=1): refused, the type stays lazy as before.</summary>
    internal bool PreinitTypeObject(TypeDesc t) => !s_noPreinitTypeof && PreallocatedType(t);

    /// <summary>RuntimeType, which a preinitialized Type object is an object of (constructed for the reach: its virtual calls
    /// dispatch to it); null where CoreLib has no layout for it.</summary>
    internal MetadataType? RuntimeTypeOfPreinit => RtLayout()?.Type;

    /// <summary>typeof(T)'s object: its address, laid out with the data (the type noted as an entry).</summary>
    internal IAddress RtEntry(TypeDesc t)
    {
        // (F2: on a wave thread, a note replayed in queue order, which makes the entry and its type ids where serial lowering would)
        if (!_rtEntries.ContainsKey(t) && Wave is { } wave) wave.Note(Il2Native.IL.Cache.NoteKind.RtEntry, t);
        else if (!_rtEntries.ContainsKey(t))
        {
            if (_rtLaidOut) throw new InvalidOperationException($"IL2NATIVE: typeof({t}) lowered after the preallocated type objects were laid out");
            _rtEntries[t] = null; _rtEntryOrder.Add(t);
            TypeId(t); TypeId(RtLayout()!.Value.Type);
        }
        return new LateAddr(() => _rtEntries[t]!.Address);
    }

    /// <summary>At the layout: the entries' objects, then their table, by final id.</summary>
    void BuildRtEntries()
    {
        _rtLaidOut = true;
        if (_rtEntryOrder.Count == 0) return;
        var (rt, valueOffset) = RtLayout()!.Value;
        int size = Math.Max(IlContext.InstanceSize(rt), IlContext.ObjectHeader);
        int rtId = _finalIds[_typeIds[rt]];
        var byId = new List<(int Id, TypeDesc T)>(_rtEntryOrder.Count);
        foreach (var t in _rtEntryOrder)
        {
            // (the entries are typeof's targets, which are CloseTypeIds' seeds: always in the final reflectable set)
            if (!IsReflectable(t)) throw new InvalidOperationException($"IL2NATIVE: the preallocated type object of {t} is not in CloseTypeIds' reflectable set");
            byId.Add((_finalIds[_typeIds[t]], t));
        }
        byId.Sort((a, b) => a.Id.CompareTo(b.Id));
        var relocs = new List<(int, IAddress)>(byId.Count);
        var table = new byte[4 + 8 * byId.Count];
        Put(table, 0, byId.Count);
        for (int i = 0; i < byId.Count; i++)
        {
            var (id, t) = byId[i];
            var d = new byte[size];
            Put(d, 0, -1);
            Put(d, 4, rtId);
            Put(d, valueOffset, id);
            var b = DataBlob(d, 8);
            _rtEntries[t] = b;
            Put(table, 4 + 8 * i, id);
            relocs.Add((8 + 8 * i, b));
        }
        _rtTable = DataBlob(table, 4, relocs);
    }

    /// <summary>Rt.PreallocatedTypes: the table's address, 0 when there is none.</summary>
    internal IAddress RtTableAddress => new LateAddr(() => _rtTable?.Address ?? 0);
}
