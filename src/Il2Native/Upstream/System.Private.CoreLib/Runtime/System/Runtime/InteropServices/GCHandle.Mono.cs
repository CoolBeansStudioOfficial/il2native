// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// il2native: Mono's internal calls are implemented over il2native's runtime; those it has no equivalent for yet throw
// NotSupportedException, and those the sandbox lacks are build errors (MissingCapability).

using System.Runtime.CompilerServices;

namespace System.Runtime.InteropServices
{
    // il2native: a handle is the address of a slot [target address, kind] (4-aligned, so bit 0 can mark pinned ones).
    // A strong handle (Normal, Pinned) counts its target; a weak one does not, and is cleared when the target is
    // destroyed (Il2Native.Runtime.ObjectMarks). A handle is global (any thread may read it, as a static field): its
    // target is shared (section 4.5).
    public partial struct GCHandle
    {
        static bool IsWeakKind(int kind) => kind <= (int)GCHandleType.WeakTrackResurrection;

        internal static IntPtr InternalAlloc(object? value, GCHandleType type)
        {
            int slot = Il2Native.Runtime.Rt.Alloc(8);
            Il2Native.Runtime.Mem.StoreI32(slot, 0);
            Il2Native.Runtime.Mem.StoreI32(slot + 4, (int)type);
            if (value != null) Store(slot, value);
            return (IntPtr)(slot | (type == GCHandleType.Pinned ? 1 : 0));
        }

        static void Store(int slot, object value)
        {
            Il2Native.Runtime.Rt.Share(value);
            // (a handle that tracks resurrection is cleared when its target is freed, a short one before its finalizer)
            if (Il2Native.Runtime.Mem.LoadI32(slot + 4) == (int)GCHandleType.WeakTrackResurrection) Il2Native.Runtime.WeakSlots.LinkLong(slot, value);
            else if (IsWeakKind(Il2Native.Runtime.Mem.LoadI32(slot + 4))) Il2Native.Runtime.WeakSlots.Link(slot, value);
            else { Il2Native.Runtime.Rt.Retain(value); Il2Native.Runtime.Mem.StoreI32(slot, Il2Native.Runtime.Rt.AddressOf(value)); }
        }

        static void Drop(int slot)
        {
            int v = Il2Native.Runtime.Mem.LoadI32(slot);
            if (v == 0) return;
            if (IsWeakKind(Il2Native.Runtime.Mem.LoadI32(slot + 4))) Il2Native.Runtime.WeakSlots.Unlink(slot);
            else { Il2Native.Runtime.Mem.StoreI32(slot, 0); Il2Native.Runtime.Rt.Release(Il2Native.Runtime.Rt.Borrow<object>(v)); }
        }

        internal static void InternalFree(IntPtr handle)
        {
            int slot = (int)handle & ~1;
            Drop(slot);
            Il2Native.Runtime.Rt.Free(slot, 8);
        }

        internal static object? InternalGet(IntPtr handle)
        {
            int slot = (int)handle & ~1;
            if (Il2Native.Runtime.Rt.SingleThreaded())
            {
                int v = Il2Native.Runtime.Mem.LoadI32(slot);
                return v == 0 ? null : Il2Native.Runtime.Rt.Borrow<object>(v);
            }
            // threads: the target may be on its way out on another thread (a weak handle holds no count); it is
            // counted here only if it is still alive, under the lock the clearing of weak handles takes
            Il2Native.Runtime.Rt.RuntimeLock();
            int a = Il2Native.Runtime.Mem.LoadI32(slot);
            bool alive = a != 0 && Il2Native.Runtime.Rt.TryRetain(a);
            Il2Native.Runtime.Rt.RuntimeUnlock();
            return alive ? Il2Native.Runtime.Rt.Take<object>(a) : null;
        }

        internal static void InternalSet(IntPtr handle, object? value)
        {
            int slot = (int)handle & ~1;
            if (value != null) Il2Native.Runtime.Rt.Share(value);
            if (value != null && !IsWeakKind(Il2Native.Runtime.Mem.LoadI32(slot + 4))) Il2Native.Runtime.Rt.Retain(value); // before the old one goes
            int old = Il2Native.Runtime.Mem.LoadI32(slot);
            if (value != null && !IsWeakKind(Il2Native.Runtime.Mem.LoadI32(slot + 4)))
            {
                Il2Native.Runtime.Mem.StoreI32(slot, Il2Native.Runtime.Rt.AddressOf(value));
                if (old != 0) Il2Native.Runtime.Rt.Release(Il2Native.Runtime.Rt.Borrow<object>(old));
                return;
            }
            Drop(slot);
            if (value != null) Store(slot, value);
        }
    }
}
