#nullable enable
using System;
using Internal.TypeSystem;

namespace Il2Native.IL.Ir;

// il-runtime: pinned locals (SPEC 11.1.4: a pointer into an object, `fixed`, keeps the object alive and in place for its
// scope). A store to a pinned local of an address also stores the object the address points into (Ownership.RootOf,
// the bases the address tracking follows) into a hidden reference variable, which holds a count on it until the
// pinned local is stored again (C#'s end of a fixed block stores 0 or null) or the method returns. A pinned local of
// a reference type is a variable itself. Without this, the object's count went at its last use as a reference, and
// the pointer read freed memory (the checked build's poison: every Console.WriteLine's pinned buffers).
public sealed partial class Importer
{
    /// <summary>The hidden reference variable of each pinned local of an address (by IL variable; -1: none; null: no pinned local).</summary>
    int[]? _pinOf;

    void PinSlots()
    {
        for (int i = 0; i < _nLocals; i++)
        {
            if (!_locals[i].IsPinned) continue;
            int v = _nArgs + i;
            var t = VarType(v);
            if (Kinds.Of(t) == VK.Ref)
            {
                if (SlotOf(v) < 0) NewSlot(v, VK.Ref, t);
                continue;
            }
            if (_pinOf == null) { _pinOf = new int[_nArgs + _nLocals]; Array.Fill(_pinOf, -1); }
            _pinOf[v] = _body.VarCount;
            _body.NewVar(VK.Ref, _ctx.GetWellKnownType(WellKnownType.Object));
        }
    }

    sealed partial class BlockImporter
    {
        /// <summary>A store of val to the IL variable v: if v is a pinned local, its object is held (null: let go).</summary>
        void Pin(int v, FNode val)
        {
            if (I._pinOf is not { } pins || (uint)v >= (uint)pins.Length || pins[v] is not (>= 0 and var slot)) return;
            var root = Ownership.RootOf(val);
            if (root.IsNull) root = Add(Opc.LdNull, VK.Ref, StackType.ObjRef, Ctx.GetWellKnownType(WellKnownType.Object));
            var n = Add(Opc.VarSt, VK.Void, StackType.None, null, root);
            n.I = slot;
        }
    }
}
