#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Memory;
using Il2Wasm.IL.Types;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

/// <summary>Part pairs in lowering (docs/MEMORY-IR.md 5.2; the analysis is Memory/Groups.cs DetectParts, the run-time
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
/// IL2WASM_NO_PARTS=1: no pair is found (Memory/Groups.cs), and none of this is emitted.</summary>
public sealed partial class IlCompiler
{
    WasmFunction? _partUOffFn;

    /// <summary>Some class has a part pair this round.</summary>
    internal bool Parts => Groups.AnyParts;

    internal WasmFunction PartUOffFn => LateFn(ref _partUOffFn, "rt.part_uoff", s_i_i);
    internal WasmFunction PartRt(string name) => FunctionFor(CoreMethod("Il2Wasm.Runtime", "Rt", name));
    internal WasmFunction PartAttachFn => PartRt("PartAttach");
    internal WasmFunction PartDetachFn => PartRt("PartDetach");
    internal WasmFunction UpStoreFn => PartRt("UpStore");
    internal WasmFunction PartRetainSlowFn => PartRt("PartRetainSlow");
    internal WasmFunction PartReleaseSlowFn => PartRt("PartReleaseSlow");

    /// <summary>The release of the reference field of the object `obj` pushes: the part's detach for a part slot, else
    /// the release of the old value.</summary>
    internal void ReleaseField(Emitter e, Action obj, FieldDesc fd)
    {
        if (Groups.AnyParts && Groups.UpOfSlot(fd) is { } up)
        {
            obj(); obj(); e.Load(WOp.I32Load, IlContext.FieldOffset(fd)); e.I32(IlContext.FieldOffset(up)); e.Call(PartDetachFn);
            return;
        }
        obj(); e.Load(WOp.I32Load, IlContext.FieldOffset(fd)); e.Call(ReleaseOfHeld(Solution?.FieldHolds(fd), fd.FieldType));
    }

    /// <summary>In a destroy function (the object in local 0): a part list of the object held from outside keeps the owner
    /// (Rt.PartListEscape: its attached elements go detached, counting the owner), and the destruction is left.</summary>
    void EmitPartListEscape(Emitter e, TypeDesc x)
    {
        if (!Groups.AnyParts) return;
        bool any = false;
        for (TypeDesc? t = x; t != null && !t.IsValueType; t = t.BaseType)
            foreach (var fd in t.GetFields())
            {
                if (fd.IsStatic || Groups.PartListOfSlot(fd) is not { } info) continue;
                var lt = (MetadataType)info.ListType;
                int itemsOff = IlContext.FieldOffset(lt.GetFields().Single(y => !y.IsStatic && y.GetName() == "_items"));
                int sizeOff = IlContext.FieldOffset(lt.GetFields().Single(y => !y.IsStatic && y.GetName() == "_size"));
                int dataOff = ArrayDataOffset((ArrayType)lt.Instantiation[0].MakeArrayType());
                e.Get(0); e.Get(0); e.Load(WOp.I32Load, IlContext.FieldOffset(fd));
                e.I32(IlContext.FieldOffset(info.Up)); e.I32(itemsOff); e.I32(sizeOff); e.I32(dataOff);
                e.Call(PartRt("PartListEscape"));
                any = true;
            }
        if (any) { e.Get(0); e.Load(WOp.I32Load); e.If(); EmitDestroyLeave(e); e.End(); }
    }

    /// <summary>Rt.PartUOff's table (by final type id): the Up field's offset of each part type.</summary>
    void EmitPartsLate(Func<TypeDesc, int> final, int idCount)
    {
        if (_partUOffFn == null) return;
        var offs = new Dictionary<TypeDesc, int>();
        foreach (var (t, up) in Groups.PartTypes) offs[t] = IlContext.FieldOffset(up);
        var types = _constructedOrder.Where(offs.ContainsKey).ToList();
        IdTable(_partUOffFn, idCount, final, types, x => offs[x]);
    }

    /// <summary>In rt.retain's and rt.release's slow branches (a count below -2 or -1): the part's or the member's.</summary>
    void IfPart(Emitter e, int obj, Action part, Action? other)
    {
        e.Get(obj); e.Load(WOp.I32Load, 4); e.Call(PartUOffFn);
        e.If(); part();
        if (other != null) { e.Else(); other(); }
        e.End();
    }

    /// <summary>The part branches of rt.retain (no groups): count below -2, one more outside reference; -2, the first.</summary>
    void PartRetainTail(Emitter e, int r)
    {
        e.Get(r); e.I32(-2); e.Op(WOp.I32LtS);
        e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Sub); e.Store(WOp.I32Store);
        e.Else(); e.Get(r); e.I32(-2); e.Op(WOp.I32Eq); e.If(); e.Get(0); e.Call(PartRetainSlowFn); e.End(); e.End();
    }

    /// <summary>The part branches of rt.release (no groups): count below -3, one outside reference fewer; below -1, the
    /// last, or one too many.</summary>
    void PartReleaseTail(Emitter e, int r)
    {
        e.Get(r); e.I32(-3); e.Op(WOp.I32LtS);
        e.If(); e.Get(0); e.Get(r); e.I32(1); e.Op(WOp.I32Add); e.Store(WOp.I32Store);
        e.Else(); e.Get(r); e.I32(-1); e.Op(WOp.I32LtS); e.If(); e.Get(0); e.Call(PartReleaseSlowFn); e.End(); e.End();
    }
}
