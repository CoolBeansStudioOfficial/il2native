using System;

namespace Il2Wasm.Runtime
{
    /// <summary>
    /// Universal canonical code's value descriptors (docs/design/SHIFT-4.md 2.2.1; CoreRT's TypeLoader keeps the same facts per
    /// type: size, alignment, GC layout, boxed type). A value whose type holds __UniversalCanon by value lives at an address; its
    /// size and the offsets of the references in it come from a descriptor, a record in raw memory, immortal like a made type's
    /// record:
    ///   [0] size, [4] align, [8] flags (1 reference type, 2 has references, 4 Nullable, 8 enum, 16 byref-like),
    ///   [12] type id, [16] boxed id, [20] reference count n, [24..] n offsets, then a Nullable's underlying descriptor (0 otherwise).
    /// Prototype (design lead): the operations universal lowering calls; nothing reaches them until piece B lowers universal code.
    /// Counts are those the exact code's struct helpers (rt.retain_struct T, rt.release_struct T) make for the same value.
    /// </summary>
    public static unsafe class DynLayout
    {
        public const int FRef = 1, FHasRefs = 2, FNullable = 4, FEnum = 8, FByRefLike = 16;
        public const int OSize = 0, OAlign = 4, OFlags = 8, OTypeId = 12, OBoxedId = 16, ORefCount = 20, ORefs = 24;

        public static int Size(int desc) => Mem.LoadI32(desc + OSize);
        public static int Flags(int desc) => Mem.LoadI32(desc + OFlags);

        /// <summary>A descriptor made in raw memory (the compiler's table holds the program's; made value types get theirs here).</summary>
        public static int Make(int size, int align, int flags, int typeId, int boxedId, int[] refOffsets, int underlying = 0)
        {
            int n = refOffsets.Length;
            int d = Rt.Alloc(ORefs + 4 * n + 4);
            Mem.StoreI32(d + OSize, size);
            Mem.StoreI32(d + OAlign, align);
            Mem.StoreI32(d + OFlags, flags | (n > 0 ? FHasRefs : 0));
            Mem.StoreI32(d + OTypeId, typeId);
            Mem.StoreI32(d + OBoxedId, boxedId);
            Mem.StoreI32(d + ORefCount, n);
            for (int i = 0; i < n; i++) Mem.StoreI32(d + ORefs + 4 * i, refOffsets[i]);
            // (a Nullable's underlying type's descriptor, after the offsets)
            Mem.StoreI32(d + ORefs + 4 * n, underlying);
            return d;
        }

        /// <summary>rt.univ_copy: an owned copy of the value at src into dst (each reference retained).</summary>
        public static void Copy(int dst, int src, int desc)
        {
            Mem.Copy(dst, src, Size(desc));
            RetainRefs(dst, desc);
        }

        /// <summary>rt.univ_move: the value moves (the planner's last use), no counts.</summary>
        public static void Move(int dst, int src, int desc) => Mem.Copy(dst, src, Size(desc));

        /// <summary>rt.univ_assign: a store over an old value: the new one retained first (the same value may be stored over itself), then the old released.</summary>
        public static void Assign(int dst, int src, int desc)
        {
            if ((Flags(desc) & FHasRefs) == 0) { Mem.Copy(dst, src, Size(desc)); return; }
            RetainRefs(src, desc);
            ReleaseRefs(dst, desc);
            Mem.Copy(dst, src, Size(desc));
        }

        /// <summary>rt.univ_release: the value's end (each reference released, the storage zeroed).</summary>
        public static void Release(int addr, int desc)
        {
            ReleaseRefs(addr, desc);
            Mem.Fill(addr, 0, Size(desc));
        }

        static void RetainRefs(int addr, int desc)
        {
            int n = Mem.LoadI32(desc + ORefCount);
            for (int i = 0; i < n; i++)
            {
                int r = Mem.LoadI32(addr + Mem.LoadI32(desc + ORefs + 4 * i));
                if (r != 0) Rt.Retain(Rt.Borrow<object>(r));
            }
        }

        static void ReleaseRefs(int addr, int desc)
        {
            int n = Mem.LoadI32(desc + ORefCount);
            for (int i = 0; i < n; i++)
            {
                int p = addr + Mem.LoadI32(desc + ORefs + 4 * i);
                int r = Mem.LoadI32(p);
                if (r != 0) { Mem.StoreI32(p, 0); Rt.Release(Rt.Borrow<object>(r)); }
            }
        }

        /// <summary>rt.univ_box: a reference type's value is its object; a Nullable without a value boxes to null and with one to its
        /// underlying type's box; any other value type a new box of its boxed id holding an owned copy. Returns an owned reference.</summary>
        public static int Box(int src, int desc)
        {
            int f = Flags(desc);
            if ((f & FRef) != 0)
            {
                int o = Mem.LoadI32(src);
                if (o != 0) Rt.Retain(Rt.Borrow<object>(o));
                return o;
            }
            if ((f & FNullable) != 0)
            {
                // (Nullable<T>: [hasValue] then the value at the underlying descriptor's alignment; the underlying descriptor is the boxed id's)
                if (Mem.LoadU8(src) == 0) return 0;
                int under = DescOfBoxed(desc);
                return Box(src + NullableValueOffset(under), under);
            }
            int boxed = Mem.LoadI32(desc + OBoxedId);
            int size = Size(desc);
            int at = TypeInfo.BoxOffset(boxed);
            int box = Rt.AllocObject(at + size, boxed);
            Copy(box + at, src, desc);
            return box;
        }

        /// <summary>rt.univ_unbox (unbox.any T): .NET's rules: null to a value type is a NullReferenceException (to a Nullable, no value);
        /// a box of another type an InvalidCastException; dst receives an owned copy.</summary>
        public static void Unbox(object? o, int dst, int desc)
        {
            int f = Flags(desc);
            if ((f & FRef) != 0)
            {
                if (o != null && !TypeInfo.IsAssignable(Mem.LoadI32(desc + OTypeId), DynTypes.ExactTypeId(o))) DynTypes.CastFailed(o, Mem.LoadI32(desc + OTypeId));
                int a = o == null ? 0 : Rt.AddressOf(o);
                if (a != 0) Rt.Retain(o!);
                Mem.StoreI32(dst, a);
                return;
            }
            if ((f & FNullable) != 0)
            {
                Mem.Fill(dst, 0, Size(desc));
                if (o == null) return;
                int under = DescOfBoxed(desc);
                Unbox(o, dst + NullableValueOffset(under), under);
                Mem.StoreU8(dst, 1);
                return;
            }
            if (o == null) throw new NullReferenceException();
            int boxed = Mem.LoadI32(desc + OBoxedId);
            int exact = DynTypes.ExactTypeId(o);
            // (an enum and its underlying primitive unbox into each other, as the CLR allows)
            if (exact != boxed && !SameUnboxShape(exact, boxed)) DynTypes.CastFailed(o, boxed);
            Copy(dst, Rt.AddressOf(o) + TypeInfo.BoxOffset(exact), desc);
        }

        static bool SameUnboxShape(int a, int b) =>
            (TypeInfo.Flags(a) & 1) != 0 && (TypeInfo.Flags(b) & 1) != 0 && TypeInfo.CorElementType(a) == TypeInfo.CorElementType(b)
            && ((TypeInfo.Flags(a) | TypeInfo.Flags(b)) & 2) != 0;

        /// <summary>A Nullable's value follows its flag at the value's alignment.</summary>
        static int NullableValueOffset(int underDesc) => Math.Max(1, Mem.LoadI32(underDesc + OAlign));

        /// <summary>The descriptor of a Nullable's underlying type (the word after the offsets).</summary>
        static int DescOfBoxed(int nullableDesc) => Mem.LoadI32(nullableDesc + ORefs + 4 * Mem.LoadI32(nullableDesc + ORefCount));
    }
}
