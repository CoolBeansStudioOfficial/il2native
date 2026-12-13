#nullable enable
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Reach.Dataflow;
using Internal.TypeSystem;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// The generic dictionaries of shared canonical code, after NativeAOT's DictionaryLayoutNode and
// GenericDictionaryNode (dotnet/runtime src/coreclr/tools/aot/ILCompiler.Compiler/Compiler/DependencyAnalysis, MIT, (c) .NET Foundation
// and Contributors): each canonical owner has a layout, an ordered list of slots fixed at compile time; each instance the shared code runs
// for has a dictionary (Boundary/DynDict.cs), one exact type id per slot, made once and filled lazily. A shared method finds its dictionary
// once at entry (DynDict.Of over its context) and each lookup is a load of a slot, where it called DynTypes.Lookup* at every entry before
// (an interpreted walk of the spec expression, an allocation and the interner's scans per lookup).
// il2native's code, written to that design.

/// <summary>What a slot holds. The dictionaries use TypeId; the other kinds are the universal pieces'.</summary>
public enum DictSlotKind : byte
{
    TypeId = 1, TypeSize, FieldOffset, ArrayOf, MdArrayOf, StaticBase, ThreadStaticBase, MethodEntry, MethodContext, ConstrainedMethod, Desc, IsInstTarget,
}

/// <summary>A slot: its kind, the runtime-determined type whose expression it evaluates, and an extra (field index, rank, method token).</summary>
public readonly record struct DictSlot(DictSlotKind Kind, TypeDesc RdType, int Extra = 0);

/// <summary>The slots of one canonical owner, in the order lowering first asked for them. Every method of the owner reads the same
/// dictionary, so a slot one method filled is filled for the others.</summary>
public sealed class DictionaryLayout
{
    /// <summary>0: the instance is a type (an instance or static method of a template); 1: a context record (a generic method, a shared struct's method).</summary>
    internal readonly int Kind;
    /// <summary>The definition whose arguments the expressions read (null: none, or the record alone: <see cref="OwnerCode"/>).</summary>
    internal readonly TypeDesc? OwnerDef;
    /// <summary>DynTypes' ownerDef argument when <see cref="OwnerDef"/> is null: -1 none, -3 a shared struct's record, -100-k a generic method of a shared struct of k arguments.</summary>
    internal readonly int OwnerCode;
    internal readonly Blob Blob;
    readonly List<DictSlot> _slots = [];
    readonly Dictionary<DictSlot, int> _index = new();

    internal DictionaryLayout(int kind, TypeDesc? ownerDef, int ownerCode, Blob blob) { Kind = kind; OwnerDef = ownerDef; OwnerCode = ownerCode; Blob = blob; }

    public int SlotFor(DictSlot s)
    {
        lock (_slots)
        {
            if (_index.TryGetValue(s, out int i)) return i;
            _slots.Add(s);
            return _index[s] = _slots.Count - 1;
        }
    }

    public IReadOnlyList<DictSlot> Slots { get { lock (_slots) return new List<DictSlot>(_slots); } }
}

public sealed partial class IlCompiler
{
    readonly Dictionary<(int, TypeDesc?, int), DictionaryLayout> _dictLayouts = new();
    readonly List<DictionaryLayout> _dictLayoutOrder = [];

    /// <summary>The layout a shared method's lookups use: one per evaluation context (a template's definition, or a record's shape), so
    /// that every method answering over the same arguments shares its dictionaries.</summary>
    internal DictionaryLayout DictLayoutOf(MethodDesc m)
    {
        bool structCtx = InstantiationSource.IsStructCtx(m), genericCtx = InstantiationSource.IsGenericCtx(m);
        (int kind, TypeDesc? def, int code) key =
            structCtx && genericCtx ? (1, null, -100 - m.OwningType.Instantiation.Length)
            : structCtx ? (1, null, -3)
            : genericCtx ? (1, m.OwningType.HasInstantiation ? m.OwningType.GetTypeDefinition() : null, -1)
            : (0, m.OwningType.GetTypeDefinition(), -1);
        lock (_dictLayouts) if (_dictLayouts.TryGetValue(key, out var have)) return have;
        // (in a job: a stand-in layout (its blob a stand-in), the real one made at the join, in the job's order)
        if (CurrentJob is { } j)
        {
            var sk = ("dict layout", key);
            if (j.Stands.TryGetValue(sk, out var s)) return (DictionaryLayout)s;
            var sl = new DictionaryLayout(key.kind, key.def, key.code, new Blob { Bytes = new byte[16], Align = 4 });
            j.Stands[sk] = sl;
            Later(() => { var real = DictLayoutOf(m); j.Real[sl] = real; j.Real[sl.Blob] = real.Blob; });
            return sl;
        }
        lock (_dictLayouts)
        {
            if (_dictLayouts.TryGetValue(key, out var l)) return l;
            if (key.def != null) { TypeId(key.def); Reflectable(key.def); }
            l = new DictionaryLayout(key.kind, key.def, key.code, DataBlob(new byte[16], 4));
            _dictLayoutOrder.Add(l);
            return _dictLayouts[key] = l;
        }
    }

    /// <summary>A lookup's slot in a layout: in a job a stand-in number (the slots are numbered at the join, in the jobs' order of asks).</summary>
    internal int DictSlotOf(DictionaryLayout l, DictSlot s) => InJob ? StandInt(("dict slot", l, s), () => R(l).SlotFor(s)) : l.SlotFor(s);

    /// <summary>Each layout's blob, when the ids are final: [kind, owner, slot count, cache 0, the expression of each slot...] (DynDict's layout).</summary>
    void FillDictLayouts(System.Func<TypeDesc, int> final)
    {
        foreach (var l in _dictLayoutOrder)
        {
            var slots = l.Slots;
            var bytes = new byte[16 + 4 * slots.Count];
            System.BitConverter.GetBytes(l.Kind).CopyTo(bytes, 0);
            System.BitConverter.GetBytes(l.OwnerDef != null ? final(l.OwnerDef) : l.OwnerCode).CopyTo(bytes, 4);
            System.BitConverter.GetBytes(slots.Count).CopyTo(bytes, 8);
            var relocs = new List<(int, IAddress)>();
            for (int i = 0; i < slots.Count; i++) relocs.Add((16 + 4 * i, RdExpression(slots[i].RdType)!));
            l.Blob.Bytes = bytes;
            l.Blob.Relocs = relocs;
        }
    }
}

sealed partial class FunctionLowering
{
    /// <summary>The local holding the method's dictionary (-1: none: the method makes no lookup).</summary>
    int _dict = -1;
    DictionaryLayout? _dictLayout;

    /// <summary>At entry: the dictionary of the instance the method runs for (DynDict.Of over the context the lookups read before).</summary>
    void PrepareDict()
    {
        var m = _body.Method;
        var layout = C.DictLayoutOf(m);
        _dictLayout = layout;
        _dict = E.AddLocal(VK.I32);
        // (key a: the exact type the method runs for, or the record its caller left in the context global)
        if (_rdCtx >= 0) E.Get(_rdCtx);
        else { E.Get(0); E.Call(C.ExactTidFn); }
        // (key b: a generic method's owner arguments come from `this`)
        if (layout.Kind == 1 && layout.OwnerDef != null && !m.Signature.IsStatic && !m.OwningType.IsValueType) { E.Get(0); E.Call(C.ExactTidFn); }
        else E.I32(-1);
        E.I32Addr(layout.Blob);
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynDict", "Of")));
        E.Set(_dict);
    }

    /// <summary>An i32 local with the slot's value, loaded from the dictionary (filled the first time an instance reads it).</summary>
    int DictSlotLocal(DictSlot s)
    {
        var m = _body.Method;
        int slot = C.DictSlotOf(_dictLayout!, s);
        int v = E.AddLocal(VK.I32);
        // (a job's slot is a stand-in number, given at the join: a marked constant, not a load's offset)
        if (slot >= LowJob.StandBase) { E.Get(_dict); IlCompiler.I32Stand(E, slot); E.I32(4); E.Op(LOp.I32Mul); E.Op(LOp.I32Add); E.Load(LOp.I32Load, 4); }
        else { E.Get(_dict); E.Load(LOp.I32Load, 4 + 4 * slot); }
        E.Set(v);
        E.Get(v); E.I32(0); E.Op(LOp.I32LtS);
        E.If();
        E.Get(_dict); IlCompiler.I32Stand(E, slot);
        // (what DynTypes.LookupGM took: `this` where the owner's arguments come from it)
        if (_dictLayout.Kind == 1 && !m.Signature.IsStatic && !m.OwningType.IsValueType) E.Get(0); else E.I32(0);
        E.Call(C.FunctionFor(C.CoreMethod("Il2Native.Runtime", "DynDict", "Fill")));
        E.Set(v);
        E.End();
        return v;
    }
}
