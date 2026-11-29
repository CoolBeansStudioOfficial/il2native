#nullable enable
using Il2Wasm.IL.Ir;
using Il2Wasm.IL.Memory;
using Il2Wasm.Wasm;
using Internal.TypeSystem;
using WOp = Il2Wasm.Wasm.Op;

namespace Il2Wasm.IL.Lower;

// The threaded build's loads and stores of references in memory (Threads.cs; docs/MEMORY-IR.md 6.5): a load that
// takes a count reads and counts under the place's lock (rt.load_retain), a store that releases the old value
// exchanges it under the lock (rt.store_ref), so a load racing with a store sees the old value still counted or the
// new one. A frame's own variables, thread statics and initializing stores stay plain. A single-threaded build is as
// before, byte for byte. IL2WASM_NO_LOCKED_REFS=1: plain loads and stores in the threaded build too (a measurement:
// racy programs are then not memory-safe).
sealed partial class FunctionLowering
{
    static readonly bool s_noLockedRefs = System.Environment.GetEnvironmentVariable("IL2WASM_NO_LOCKED_REFS") == "1";
    static bool LockedRefs => IlCompiler.ThreadBuild && !s_noLockedRefs;

    /// <summary>The value at the address on the stack plus offset, of type t, counted when the plan says the load takes
    /// a count (the load of LdFld, LdElem, LdSFld, LdInd).</summary>
    void LoadCounted(TypeDesc t, int offset, Node n, bool threadLocal = false)
    {
        if (n.Kind == VK.Ref && LoadRetains(n) && LockedRefs && !threadLocal)
        {
            Rc(n, LoadCategory(n));
            if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); }
            E.Call(C.LoadRetainFn);
            return;
        }
        if (n.Volatile && IlCompiler.ThreadBuild) VolatileLoad(t, offset); else Load(t, offset);
        if (n.Kind == VK.Ref && LoadRetains(n)) { Rc(n, LoadCategory(n)); E.Call(C.Rt.Retain); }
    }

    /// <summary>A volatile. load in the threaded build (.NET's acquire; seq_cst here, which is stronger and allowed): a
    /// word an atomic load, anything else the plain load followed by atomic.fence, so no load of it is reused or hoisted
    /// out of a loop that waits for another thread's store.</summary>
    void VolatileLoad(TypeDesc t, int offset)
    {
        if (IsWord(t)) { E.Load(WOp.I32AtomicLoad, offset); return; }
        Load(t, offset); E.Emit(WOp.AtomicFence);
    }

    /// <summary>A volatile. store (the value and its address on the stack): .NET's release, a word an atomic store,
    /// anything else atomic.fence then the plain store.</summary>
    internal bool VolatileStore(Node site, TypeDesc t, int offset)
    {
        if (!site.Volatile || !IlCompiler.ThreadBuild) return false;
        if (IsWord(t)) { E.Store(WOp.I32AtomicStore, offset); return true; }
        int v = E.AddLocal(ValOf(Kinds.Of(t) == VK.Struct ? VK.I32 : Kinds.Of(t)));
        E.Set(v); E.Emit(WOp.AtomicFence); E.Get(v); Store(t, offset);
        return true;
    }

    static bool IsWord(TypeDesc t) => Kinds.Of(t) is VK.I32 or VK.Ref or VK.Ptr && Kinds.SizeOf(t) == 4;

    /// <summary>A plain store of a reference whose old value goes (StoreAt), in the threaded build: the new value
    /// exchanged for the old under the place's lock, the old one released.</summary>
    bool StoreRefLocked(int addr, int offset, Node v, bool moved, Node site)
    {
        if (!LockedRefs) return false;
        int old = E.AddLocal(ValType.I32);
        E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); }
        Get(v); if (!moved) { Rc(site, RcCategory.StoreRetain); E.Call(C.Rt.Retain); }
        E.Call(C.StoreRefFn); E.Set(old);
        Rc(site, RcCategory.StoreOld); E.Get(old); E.Call(C.Rt.Release);
        return true;
    }

    /// <summary>A struct with references copied into memory (StoreStruct), in the threaded build: through
    /// IlCompiler.StructStoreLockedFn. A frame variable's own copy stays plain.</summary>
    bool StoreStructLocked(int dst, Node v, TypeDesc t, bool moved, Node site)
    {
        if (!LockedRefs || !Kinds.Counted(t) || site.Op == Opc.VarSt || !OldReleased(site)) return false;
        E.Get(dst); Get(v); E.Call(C.StructStoreLockedFn(t, moved));
        if (moved) Clear(v);
        return true;
    }

    /// <summary>A struct with references read from memory into a value's own copy (LoadStruct), in the threaded build,
    /// when the copy takes counts.</summary>
    bool LoadStructLocked(Node n, int src, TypeDesc t)
    {
        if (!LockedRefs || !Kinds.Counted(t) || !LoadRetains(n)) return false;
        Rc(n, LoadCategory(n));
        Get(n); E.Get(src); E.Call(C.StructLoadLockedFn(t));
        return true;
    }

    /// <summary>A store into a slot a cycle can close through, in the threaded build (Lower/Groups.cs's StoreLinked):
    /// the link, the exchange and the unlink are one step, the store's region, with the container's group locked and
    /// the slot's place (Rt.StoreLockIf; Rt.RegionExchange inside a region, rt.store_ref outside one). A store into a
    /// container the analysis proved fresh takes no lock: no other thread can reach it yet.</summary>
    internal int StoreRegionEnter(int addr, int offset, Node site, StoreKind gk)
    {
        if (!IlCompiler.ThreadBuild || gk == StoreKind.Fresh) return -1;
        int took = E.AddLocal(ValType.I32);
        if (gk == StoreKind.Link)
        {
            Get(site.A[0]);
            E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); }
            E.Call(C.CoreFn("Rt", "StoreLockIf"));
        }
        else { E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Call(C.CoreFn("Rt", "StoreLockAtIf")); }
        E.Set(took);
        return took;
    }

    /// <summary>The exchange of a linked store (the value on the stack: the old one left there).</summary>
    internal void StoreRegionExchange(int addr, int offset, int val, int took)
    {
        if (took < 0)
        {
            if (!LockedRefs) { E.Get(addr); E.Load(WOp.I32Load, offset); int o = E.AddLocal(ValType.I32); E.Set(o); E.Get(addr); E.Get(val); E.Store(WOp.I32Store, offset); E.Get(o); return; }
            E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Get(val); E.Call(C.StoreRefFn);
            return;
        }
        E.Get(took); E.I32(1); E.Op(WOp.I32Eq);
        E.If(ValType.I32);
        E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Get(val); E.Call(C.CoreFn("Rt", "RegionExchange"));
        E.Else();
        E.Get(addr); if (offset != 0) { E.I32(offset); E.Op(WOp.I32Add); } E.Get(val); E.Call(C.StoreRefFn);
        E.End();
    }

    internal void StoreRegionExit(int took)
    {
        if (took < 0) return;
        E.Get(took); E.Call(C.CoreFn("Rt", "StoreUnlockIf"));
    }
}
