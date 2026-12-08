using System;
using System.Collections.Generic;
using System.Linq;
using Internal.TypeSystem;
using Op = Il2Native.IL.Ir.LOp;

using Il2Native.IL.Ir;

namespace Il2Native.IL.Lower;

// An allocation of a size known at the call (a `new` of a class, a box) goes to a function of that size's class: the
// usual case of Rt.AllocObject (a freed block of the size, or the next block of its run) with the size's arithmetic and
// the clearing loop worked out, and Rt.AllocObject for the rest. An engine inlines a small function into its callers and
// calls a large one, within a budget it gives each function by its size (V8: about 3 times the function's own size);
// the whole of Rt.AllocObject (229 graph nodes) did not fit that budget where a recursive method (Build) had spent it on
// itself first, and the allocation stayed a call. The class function is about a third of that.
//
// The same behaviour as Rt.AllocObject's single-threaded usual case, to the byte: s_allocated is added first, the freed
// block is taken off the size's hot slot and cleared, else the run's next block; a build that asks for more (threads,
// generations, a stress build, the counters, the checked build) keeps the call as it was. IL2NATIVE_NO_ALLOC_CLASSES=1: off.
public sealed partial class IlCompiler
{
    static readonly bool s_noAllocClasses = Environment.GetEnvironmentVariable("IL2NATIVE_NO_ALLOC_CLASSES") == "1";
    /// <summary>IL2NATIVE_ALLOC_CLASSES_BREAK=1 (SPEC 7 twin, the rule broken): the block last freed is handed out without
    /// being cleared, so a new object's fields hold the freed one's values (f1002 fails).</summary>
    static readonly bool s_allocClassesBreak = Environment.GetEnvironmentVariable("IL2NATIVE_ALLOC_CLASSES_BREAK") == "1";
    /// <summary>The largest size (bytes) that gets a class function: its clearing is unrolled (a store of 8 bytes each).</summary>
    const int AllocClassMax = 128;
    readonly Dictionary<int, LowFunction> _allocClass = new();
    /// <summary>The Rt.AllocObject copy that the calls with a type that has no arena prefix go to (PrefixAlloc), if any.</summary>
    LowFunction? _plainAlloc;
    /// <summary>Rt.s_hotBytes, the bytes on the hot lists (Rt.HotTake); null with IL2NATIVE_NO_HOT_LISTS=1 (one block a size).</summary>
    IAddress? _hotBytesAt;

    void AllocClasses()
    {
        if (s_noAllocClasses || Ir.Constants.Threads || CountObjects || RcStats != null || Ir.Constants.CheckedBuild
            || Ir.Constants.Generations || Ir.Constants.ObjectsCounted || Ir.Constants.Switch("GcStress") == 1) return;
        var m = CoreMethod("Il2Native.Runtime", "Rt", "AllocObject");
        var alloc = FunctionFor(m);
        var target = _plainAlloc ?? alloc;
        bool questioned = _plainAlloc == null && _groups is { Any: true };
        var rt = (MetadataType)m.OwningType;
        FieldDesc? Field(string n) => rt.GetFields().FirstOrDefault(f => f.IsStatic && f.GetName() == n);
        if (Field("s_hot") is not { } hotField || Field("s_allocated") is not { } allocatedField || Field("s_hotBytes") is not { } hotBytesField) return;
        var hotAt = StaticAddress(hotField);
        var allocatedAt = StaticAddress(allocatedField);
        _hotBytesAt = Ir.Constants.Switch("NoHotLists") == 1 ? null : StaticAddress(hotBytesField);
        foreach (var f in Module.Functions.ToList())
        {
            if (f.IsImport || f == alloc || f == target || _allocClass.ContainsValue(f)) continue;
            if (f.Body == null) continue;
            foreach (var n in f.Body.Nodes())
            {
                if (n.Op != Opc.Call || !ReferenceEquals(n.X, target) || n.A.Length < 2) continue;
                if (n.A[1].Op != Opc.Const || n.A[1].X is not TypeIdRef tid || n.A[0].Op != Opc.Const || n.A[0].X != null) continue;
                // (AllocObject still asks rt.scc_of when PrefixAlloc did not send the calls to the plain allocation, IL2NATIVE_NO_ALLOC_REDIRECT=1:
                // a cycle-capable type's call stays AllocObject's, which makes it with the arena prefix; the class function has none,
                // and the arena code read past the object, f1001/f1011/f1013 out of bounds)
                if (questioned && (tid.Id >= _types.Count || _groups!.SccOf(_types[tid.Id]) != 0)) continue;
                int size = (int)n.A[0].I;
                if (size <= 0 || ((size + 3) & ~3) > AllocClassMax) continue;
                if (!_allocClass.TryGetValue(size, out var fn)) fn = _allocClass[size] = AllocClassFunction(size, target, hotAt, allocatedAt);
                n.X = fn;
            }
        }
    }

    /// <summary>The class function of `size`: the same parameters as Rt.AllocObject (the size is not read).</summary>
    LowFunction AllocClassFunction(int size, LowFunction target, IAddress hotAt, IAddress allocatedAt)
    {
        const int MaxSmallClasses = 2048 / 4 + 1; // Rt.Classes: the hot table's three arrays are this many words apart
        int s = (size + 3) & ~3;
        int slot = (s >> 2) * 4, runAt = slot + MaxSmallClasses * 4, runEnd = slot + 2 * MaxSmallClasses * 4;
        var fn = Module.AddFunction("rt.alloc" + size, target.Sig);
        fn.IsObjectAlloc = true;
        var e = new LowBuilder(fn);
        int hot = e.AddLocal(VK.I32), head = e.AddLocal(VK.I32), run = e.AddLocal(VK.I32);
        var done = e.Block(VK.I32);
        // (s_allocated += size, as Rt.AllocObject does first, in the paths that return here; the fallback's call adds its own)
        void Counted() { e.I32Addr(allocatedAt); e.I32Addr(allocatedAt); e.Load(Op.I64Load); e.I64(size); e.Op(Op.I64Add); e.Store(Op.I64Store); }
        e.I32Addr(hotAt); e.Load(Op.I32Load); e.Tee(hot);
        e.If();
        // the block last freed of the size (the head of its hot list): taken, cleared (8 bytes at a time from the end, down to the second 8), given its header
        e.Get(hot); e.Load(Op.I32Load, slot); e.Tee(head);
        e.If();
        Counted();
        if (_hotBytesAt != null && Ir.Constants.Switch("HotListsBreak") == 1) { }   // (the break twin: the block stays on its list, Rt.HotTake)
        else if (_hotBytesAt is { } hb)
        {
            // (the next block of the list, linked at 4, and the list's bytes down by the block's: Rt.HotTake)
            e.Get(hot); e.Get(head); e.Load(Op.I32Load, 4); e.Store(Op.I32Store, slot);
            e.I32Addr(hb); e.I32Addr(hb); e.Load(Op.I32Load); e.I32(s); e.Op(Op.I32Sub); e.Store(Op.I32Store);
        }
        else { e.Get(hot); e.I32(0); e.Store(Op.I32Store, slot); }
        if (!s_allocClassesBreak) for (int p = s - 8; p > 0; p -= 8) { e.Get(head); e.I64(0); e.Store(Op.I64Store, p); }
        e.Get(head); e.I32(1); e.Store(Op.I32Store, 0);
        e.Get(head); e.Get(1); e.Store(Op.I32Store, 4);
        e.Get(head); e.Br(done);
        e.End();
        // else the next block of the size's run (memory never used, clear already)
        e.Get(hot); e.Load(Op.I32Load, runAt); e.Tee(run);
        e.Get(hot); e.Load(Op.I32Load, runEnd);
        e.Op(Op.I32Ne);
        e.If();
        Counted();
        e.Get(hot); e.Get(run); e.I32(s); e.Op(Op.I32Add); e.Store(Op.I32Store, runAt);
        e.Get(run); e.I32(1); e.Store(Op.I32Store, 0);
        e.Get(run); e.Get(1); e.Store(Op.I32Store, 4);
        e.Get(run); e.Br(done);
        e.End();
        e.End();
        // the rest: Rt.AllocObject (the block of a page, a new page, memory growth)
        e.Get(0); e.Get(1); e.Call(target);
        e.End();
        return fn;
    }
}
