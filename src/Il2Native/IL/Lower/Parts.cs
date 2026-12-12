#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Native.IL.Ir;
using Il2Native.IL.Memory;
using Il2Native.IL.Types;
using Internal.TypeSystem;

namespace Il2Native.IL.Lower;

/// <summary>Part pairs in lowering (the analysis is Memory/Groups.cs DetectParts, the run-time
/// protocol Runtime.cs Rt.PartAttach and its kin). A part slot is a field that holds a part, and the part's Up field
/// is its back reference to its owner. Lowering treats them by field:
/// <list type="bullet">
/// <item>a store into the slot is the plain counted store, then <c>Rt.PartAttach(owner, part, upOffset)</c> for the new
/// value and <c>Rt.PartDetach</c> for the old one instead of its release;</item>
/// <item>a store into the Up field is <c>Rt.UpStore</c> (the new value counted by the store, as any);</item>
/// <item>the owner's destruction (and a frame object's, and a member's clearing) detaches the part instead of
/// releasing it;</item>
/// <item>rt.retain and rt.release know the count -(outside + 2) of an attached part (an arena member's encoding too:
/// the slow paths are told apart by <c>Rt.PartUOff</c> of the object's type).</item>
/// </list>
/// IL2NATIVE_NO_PARTS=1: no pair is found (Memory/Groups.cs), and none of this is emitted.</summary>
public sealed partial class IlCompiler
{
    LowFunction? _partUOffFn;

    /// <summary>Some class has a part pair this round.</summary>
    internal bool Parts => Groups.AnyParts;
    /// <summary>The part protocol's helpers the generated destroys call, which Finish asks for before the last compile: the part detach when a
    /// class has parts, the list slot's detach when a list does. Finish's; the scan declares each under the plan's parts (Dependencies.cs LoweringNeeds).</summary>
    internal IEnumerable<string> DestroyPartHelpers()
    {
        if (!Parts) yield break;
        if (Groups.PartTypes.Count > 0) yield return "PartDetach";
        if (Groups.PartListTypes.Any()) yield return "PartListSlotDetach";
    }

    internal LowFunction PartUOffFn => LateFn(ref _partUOffFn, "rt.part_uoff", s_i_i);
    LowFunction? _partListInfoFn;
    internal LowFunction PartListInfoFn => LateFn(ref _partListInfoFn, "rt.part_list_info", s_i_i);
    internal LowFunction PartListSlotAttachFn => PartRt("PartListSlotAttach");
    internal LowFunction PartListSlotDetachFn => PartRt("PartListSlotDetach");
    internal LowFunction PartRt(string name) => FunctionFor(CoreMethod("Il2Native.Runtime", "Rt", name));
    internal LowFunction PartAttachFn => PartRt("PartAttach");
    internal LowFunction PartDetachFn => PartRt("PartDetach");
    internal LowFunction UpStoreFn => PartRt("UpStore");
    internal LowFunction PartRetainSlowFn => PartRt("PartRetainSlow");
    internal LowFunction PartReleaseSlowFn => PartRt("PartReleaseSlow");

    /// <summary>The release of the reference field of the object `obj` pushes: the part's detach for a part slot, else
    /// the release of the old value.</summary>
    internal void ReleaseField(LowBuilder e, Action obj, FieldDesc fd)
    {
        if (Groups.AnyParts && Groups.PartListOfSlot(fd) != null)
        {
            // (an attached list nobody holds, count -2: let go as any, inline; any other, the call)
            int l = e.AddLocal(VK.I32);
            obj(); e.Load(LOp.I32Load, IlContext.FieldOffset(fd)); e.Set(l);
            e.Get(l); e.If();
            e.Get(l); e.Load(LOp.I32Load); e.I32(-2); e.Op(LOp.I32Eq);
            e.If(); e.Get(l); e.I32(1); e.Store(LOp.I32Store); e.Get(l); e.Call(ReleaseOfHeldField(fd));
            e.Else(); obj(); e.Get(l); e.Call(PartListSlotDetachFn); e.End();
            e.End();
            return;
        }
        if (Groups.AnyParts && Groups.UpOfSlot(fd) is { } up)
        {
            obj(); obj(); e.Load(LOp.I32Load, IlContext.FieldOffset(fd)); e.I32(IlContext.FieldOffset(up)); e.Call(PartDetachFn);
            return;
        }
        obj(); e.Load(LOp.I32Load, IlContext.FieldOffset(fd)); e.Call(ReleaseOfHeldField(fd));
    }

    /// <summary>Rt.PartUOff's table (by final type id): the Up field's offset of each part type.</summary>
    void EmitPartsLate(Func<TypeDesc, int> final, int idCount)
    {
        if (_partUOffFn == null) return;
        var offs = new Dictionary<TypeDesc, int>();
        foreach (var (t, up) in Groups.PartTypes) offs[t] = IlContext.FieldOffset(up);
        // (a part list: its U offset is its elements', and its layout is packed in the second table)
        var lists = new Dictionary<TypeDesc, int>();
        foreach (var (lt, up) in Groups.PartListTypes)
        {
            var mt = (MetadataType)lt;
            int itemsOff = IlContext.FieldOffset(mt.GetFields().Single(y => !y.IsStatic && y.GetName() == "_items"));
            int sizeOff = IlContext.FieldOffset(mt.GetFields().Single(y => !y.IsStatic && y.GetName() == "_size"));
            int dataOff = ArrayDataOffset((ArrayType)mt.Instantiation[0].MakeArrayType());
            if (itemsOff > 255 || sizeOff > 255 || dataOff > 255) throw new InvalidOperationException("a part list's layout does not fit its table");
            offs[lt] = IlContext.FieldOffset(up);
            lists[lt] = itemsOff | (sizeOff << 8) | (dataOff << 16);
        }
        var types = _constructedOrder.Where(offs.ContainsKey).ToList();
        IdTable(_partUOffFn, idCount, final, types, x => offs[x]);
        if (_partListInfoFn != null) IdTable(_partListInfoFn, idCount, final, _constructedOrder.Where(lists.ContainsKey).ToList(), x => lists[x]);
    }

    /// <summary>In rt.retain's and rt.release's slow branches (a count below -2 or -1): the part's or the member's.</summary>
    void IfPart(LowBuilder e, int obj, Action part, Action? other)
    {
        e.Get(obj); e.Load(LOp.I32Load, 4); e.Call(PartUOffFn);
        e.If(); part();
        if (other != null) { e.Else(); other(); }
        e.End();
    }

    /// <summary>The part branches of rt.retain (no groups): count below -2, one more outside reference; -2, the first.</summary>
    void PartRetainTail(LowBuilder e, int r)
    {
        e.Get(r); e.I32(-2); e.Op(LOp.I32LtS);
        e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Sub); e.Store(LOp.I32Store);
        e.Else(); e.Get(r); e.I32(-2); e.Op(LOp.I32Eq); e.If(); e.Get(0); e.Call(PartRetainSlowFn); e.End(); e.End();
    }

    /// <summary>The part branches of rt.release (no groups): count below -3, one outside reference fewer; below -1, the
    /// last, or one too many.</summary>
    void PartReleaseTail(LowBuilder e, int r)
    {
        e.Get(r); e.I32(-3); e.Op(LOp.I32LtS);
        e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(LOp.I32Add); e.Store(LOp.I32Store);
        e.Else(); e.Get(r); e.I32(-1); e.Op(LOp.I32LtS); e.If(); e.Get(0); e.Call(PartReleaseSlowFn); e.End(); e.End();
    }
}
