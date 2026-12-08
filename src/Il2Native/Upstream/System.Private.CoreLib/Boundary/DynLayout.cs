using System;

namespace Il2Native.Runtime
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
        public static int Align(int desc) => Mem.LoadI32(desc + OAlign);
        public static int TypeIdOf(int desc) => Mem.LoadI32(desc + OTypeId);

        // ---- the compiler's table (Lower/UniversalAdapters.cs FillUnivInfo), reached only from universal code:
        //   [0] __UniversalCanon's id, [4] descriptor count n, then n (type id, descriptor address) ascending by id,
        //   then the universal definitions' count m, then m (definition id, fixed base, field count, field blob address, flags 1 value type),
        //   a field blob being, per instance field in metadata order, its type as a spec expression (DynTypes' language) then its
        //   field flags (1 the field is a reference whatever its type).
        [Intrinsic] public static extern int Info();

        static int s_lock, s_cache, s_cacheCap, s_cacheCount, s_universalId1;

        /// <summary>Whether the id is __UniversalCanon's (found by name once: an argument of a universal template names it; kept plus one, 0: not yet).</summary>
        public static bool IsUniversalCanon(int id)
        {
            if (s_universalId1 != 0) return id == s_universalId1 - 1;
            if (id < 0 || DynTypes.IsDynamic(id) || TypeInfo.FullName(id) != "System.__UniversalCanon") return false;
            s_universalId1 = id + 1;
            return true;
        }

        static void Lock() { while (Atomic.CompareExchange32(ref s_lock, 0, 1) != 0) { } }
        static void Unlock() { Atomic.Store32(ref s_lock, 0); }

        /// <summary>The descriptor of a type that can be a universal argument or element: the compiler's for the program's value types
        /// and primitives; one made here (once, immortal) for a reference type and for a value type made at run time.</summary>
        public static int DescOf(int typeId)
        {
            int info = Info(), n = Mem.LoadI32(info + 4), lo = 0, hi = n - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1, id = Mem.LoadI32(info + 8 + 8 * mid);
                if (id == typeId) return Mem.LoadI32(info + 12 + 8 * mid);
                if (id < typeId) lo = mid + 1; else hi = mid - 1;
            }
            Lock();
            int known = CacheGet(typeId);
            Unlock();
            if (known != 0) return known;
            int d;
            if ((TypeInfo.Flags(typeId) & 1) == 0) d = Make(4, 4, FRef, typeId, typeId, new int[] { 0 });
            else
            {
                // (a value type made at run time: its layout's descriptor)
                var lay = LayoutOf(typeId);
                if (lay == 0) throw new TypeLoadException("il2native: the layout of " + TypeInfo.FullName(typeId) + " is not known");
                d = Mem.LoadI32(lay + LDesc);
            }
            Lock();
            try
            {
                int prev = CacheGet(typeId);
                if (prev != 0) return prev;
                CachePut(typeId, d);
                return d;
            }
            finally { Unlock(); }
        }

        static int CacheGet(int key)
        {
            if (s_cacheCap == 0) return 0;
            int i = (int)((uint)key * 2654435769u % (uint)s_cacheCap);
            for (; ; i = (i + 1) % s_cacheCap)
            {
                int k = Mem.LoadI32(s_cache + 8 * i);
                if (k == key) return Mem.LoadI32(s_cache + 8 * i + 4);
                if (k == -1) return 0;
            }
        }

        static void CachePut(int key, int value)
        {
            if (2 * (s_cacheCount + 1) > s_cacheCap)
            {
                int old = s_cache, oldCap = s_cacheCap;
                s_cacheCap = oldCap == 0 ? 32 : oldCap * 2;
                s_cache = Rt.Alloc(8 * s_cacheCap);
                Mem.Fill(s_cache, 0xff, 8 * s_cacheCap);
                s_cacheCount = 0;
                for (int j = 0; j < oldCap; j++) if (Mem.LoadI32(old + 8 * j) != -1) Insert(Mem.LoadI32(old + 8 * j), Mem.LoadI32(old + 8 * j + 4));
            }
            Insert(key, value);
        }

        static void Insert(int key, int value)
        {
            int i = (int)((uint)key * 2654435769u % (uint)s_cacheCap);
            while (Mem.LoadI32(s_cache + 8 * i) != -1) i = (i + 1) % s_cacheCap;
            Mem.StoreI32(s_cache + 8 * i, key); Mem.StoreI32(s_cache + 8 * i + 4, value);
            s_cacheCount++;
        }

        // ---- made layouts (CoreRT TypeLoader's NativeLayoutFieldAlgorithm over the metadata auto layout, MIT): an instance made at
        // run time of a universal definition has its fields laid out here, once; universal code reads every offset of its own type's
        // fields from this record (a FieldOffset slot), and so do reflection and the destroy of a universal template.
        //   [0] size (a class: the bytes of an object, header included; a value type: of a value), [4] alignment, [8] descriptor
        //   (a value type's; a class's: the references of its fields, for its destroy), [12] field count k, [16..] k offsets,
        //   then k field descriptors (0: a reference), then the type arguments' count and descriptors.
        public const int LSize = 0, LAlign = 4, LDesc = 8, LCount = 12, LOffsets = 16;

        /// <summary>The definition's entry in the compiler's table (0: not a universal definition).</summary>
        static int DefEntry(int def)
        {
            int info = Info(), n = Mem.LoadI32(info + 4);
            int p = info + 8 + 8 * n, m = Mem.LoadI32(p);
            p += 4;
            for (int i = 0; i < m; i++, p += 28) if (Mem.LoadI32(p) == def) return p;
            return 0;
        }

        /// <summary>The layout of a made instance (0: the id is not a made instance of a universal definition).</summary>
        public static int LayoutOf(int exactId)
        {
            if (!DynTypes.IsDynamic(exactId)) return 0;
            // (made once per instance, kept in the descriptor cache under the key -2 - id)
            Lock();
            int have = CacheGet(-2 - exactId);
            Unlock();
            if (have != 0) return have;
            int def = DynTypes.DefinitionOf(exactId), e = DefEntry(def);
            if (e == 0) return 0;
            int[] args = DynTypes.ArgumentsOf(exactId);
            int fixedBase = Mem.LoadI32(e + 4), k = Mem.LoadI32(e + 8), blob = Mem.LoadI32(e + 12);
            bool value = (Mem.LoadI32(e + 16) & 1) != 0;
            // (a class whose base is made too: its fields first, the base's layout as its own)
            int start = fixedBase;
            int baseId = value ? -1 : TypeInfo.BaseId(exactId);
            int baseLay = baseId >= 0 ? LayoutOf(baseId) : 0;
            if (baseLay != 0) start = Mem.LoadI32(baseLay + LSize);
            var types = new int[k];
            var forceRef = new bool[k];
            int p = blob;
            for (int i = 0; i < k; i++)
            {
                types[i] = DynTypes.EvalExpr(ref p, args);
                forceRef[i] = (Mem.LoadI32(p) & 1) != 0;
                p += 4;
                // (a field type the program has no code for, P[] behind List<P>: as for the instance itself, today's NotSupported)
                if (types[i] < 0) throw new PlatformNotSupportedException("il2native: a field type of " + TypeInfo.FullName(exactId) + " is not a type the program makes (no code exists for it)");
            }
            var offsets = new int[k];
            int cursor = start, maxAlign = value ? 1 : 4;
            // (references first, then by alignment class: 8, 4, 2, 1; declaration order within a class, as the auto layout keeps it)
            for (int pass = 0; pass < 5; pass++)
                for (int i = 0; i < k; i++)
                {
                    bool isRef = forceRef[i] || (TypeInfo.Flags(types[i]) & 1) == 0;
                    int fd = isRef ? 0 : DescOf(types[i]);
                    int size = isRef ? 4 : Size(fd), align = isRef ? 4 : Math.Max(1, Align(fd));
                    int cls = isRef ? 0 : align >= 8 ? 1 : align == 4 ? 2 : align == 2 ? 3 : 4;
                    if (cls != pass) continue;
                    cursor = (cursor + align - 1) & -align;
                    offsets[i] = cursor;
                    cursor += size;
                    if (align > maxAlign) maxAlign = align;
                }
            int total = value ? Math.Max(1, (cursor + maxAlign - 1) & -maxAlign) : (cursor + 3) & ~3;
            // (the references of the value, the fields' own flattened, for the descriptor)
            var refs = new System.Collections.Generic.List<int>();
            if (baseLay != 0)
            {
                int bd = Mem.LoadI32(baseLay + LDesc), bn = Mem.LoadI32(bd + ORefCount);
                for (int j = 0; j < bn; j++) refs.Add(Mem.LoadI32(bd + ORefs + 4 * j));
            }
            for (int i = 0; i < k; i++)
            {
                if (forceRef[i] || (TypeInfo.Flags(types[i]) & 1) == 0) { refs.Add(offsets[i]); continue; }
                int fd = DescOf(types[i]), fn = Mem.LoadI32(fd + ORefCount);
                for (int j = 0; j < fn; j++) refs.Add(offsets[i] + Mem.LoadI32(fd + ORefs + 4 * j));
            }
            int flags = value ? 0 : FRef;
            int boxed = exactId;
            // (then the type arguments' descriptors: a universal method's entry reads its argument's from here, LayoutArgDescs)
            int lay = Rt.Alloc(LOffsets + 8 * k + 4 + 4 * args.Length);
            Mem.StoreI32(lay + LSize, total); Mem.StoreI32(lay + LAlign, maxAlign); Mem.StoreI32(lay + LCount, k);
            for (int i = 0; i < k; i++)
            {
                Mem.StoreI32(lay + LOffsets + 4 * i, offsets[i]);
                Mem.StoreI32(lay + LOffsets + 4 * k + 4 * i, forceRef[i] || (TypeInfo.Flags(types[i]) & 1) == 0 ? 0 : DescOf(types[i]));
            }
            Mem.StoreI32(lay + LOffsets + 8 * k, args.Length);
            for (int i = 0; i < args.Length; i++) Mem.StoreI32(lay + LOffsets + 8 * k + 4 + 4 * i, DescOf(args[i]));
            Mem.StoreI32(lay + LDesc, Make(value ? total : 4, value ? maxAlign : 4, flags, exactId, boxed, refs.ToArray()));
            // (another thread may have made it meanwhile: the first one stays, both are equal)
            Lock();
            try
            {
                int prev = CacheGet(-2 - exactId);
                if (prev != 0) return prev;
                CachePut(-2 - exactId, lay);
                return lay;
            }
            finally { Unlock(); }
        }

        /// <summary>The address of a static of a made instance of a universal definition (its index among the definition's laid-out statics,
        /// Lower/UniversalLowering.cs UnivStatics): the instance's statics are laid out and zeroed once, after its static constructor's turn
        /// (DynTypes.EnsureStatics), in one block kept with its layout. A static that is a reference or holds one is a root as any static is
        /// (the block is the program's for its whole run).</summary>
        public static int StaticAddress(int exactId, int index)
        {
            int lay = StaticsOf(exactId);
            DynTypes.EnsureStatics(exactId);
            return Mem.LoadI32(lay) + Mem.LoadI32(lay + 8 + 4 * index);
        }

        /// <summary>The reflection thunk of a universal template's static (Lower/ReflectionThunk.cs): its address in the instance the context names.</summary>
        public static int StaticFieldAddress(object? context, int index)
        {
            if (context is not DynContext c) throw new PlatformNotSupportedException("shared generic code: a static field of a generic type read without the instance it belongs to");
            return StaticAddress(c.Tid, index);
        }

        /// <summary>A made instance's statics: [block, count k, k offsets], made once (cache key -(1 &lt;&lt; 30) - id).</summary>
        static int StaticsOf(int exactId)
        {
            int key = -(1 << 30) - exactId;
            Lock();
            int have = CacheGet(key);
            Unlock();
            if (have != 0) return have;
            int def = DynTypes.DefinitionOf(exactId), e = DefEntry(def);
            if (e == 0) throw new TypeLoadException("il2native: the statics of " + TypeInfo.FullName(exactId) + " have no layout");
            int[] args = DynTypes.ArgumentsOf(exactId);
            int k = Mem.LoadI32(e + 20), p = Mem.LoadI32(e + 24);
            var offsets = new int[k];
            int cursor = 0;
            for (int i = 0; i < k; i++)
            {
                int t = DynTypes.EvalExpr(ref p, args);
                bool forceRef = (Mem.LoadI32(p) & 1) != 0;
                p += 4;
                if (t < 0) throw new PlatformNotSupportedException("il2native: a static field type of " + TypeInfo.FullName(exactId) + " is not a type the program makes (no code exists for it)");
                bool isRef = forceRef || (TypeInfo.Flags(t) & 1) == 0;
                int size = isRef ? 4 : Size(DescOf(t)), align = isRef ? 4 : Math.Max(1, Align(DescOf(t)));
                if (align > 8) align = 8;
                cursor = (cursor + align - 1) & -align;
                offsets[i] = cursor;
                cursor += size;
            }
            int bytes = Math.Max(8, (cursor + 7) & ~7);
            int block = Rt.Alloc(bytes);
            Mem.Fill(block, 0, bytes);
            int lay = Rt.Alloc(8 + 4 * k);
            Mem.StoreI32(lay, block); Mem.StoreI32(lay + 4, k);
            for (int i = 0; i < k; i++) Mem.StoreI32(lay + 8 + 4 * i, offsets[i]);
            Lock();
            try
            {
                int prev = CacheGet(key);
                if (prev != 0) return prev;
                CachePut(key, lay);
                return lay;
            }
            finally { Unlock(); }
        }

        /// <summary>The offset of an instance field (its index among the definition's instance fields) in a made instance.</summary>
        public static int FieldOffset(int exactId, int field) => Mem.LoadI32(LayoutOf(exactId) + LOffsets + 4 * field);

        /// <summary>The bytes an object of a made universal class takes (header and hidden word included).</summary>
        public static int InstanceSize(int exactId) => Mem.LoadI32(LayoutOf(exactId) + LSize);

        /// <summary>The destroy of an object of a universal template: the references of its fields released (the made type's layout says
        /// where), as an exact type's destroy does by its static offsets.</summary>
        public static void ReleaseFields(int obj, int exactId)
        {
            int lay = LayoutOf(exactId);
            if (lay != 0) ReleaseRefs(obj, Mem.LoadI32(lay + LDesc));
        }

        // ---- the cycle groups' arena functions for a universal template's objects (Lower/Groups.cs, through UniversalLowering's
        // TryUniversalArena): the made layout says where each field's references are; the compiler's mask says which of a level's
        // fields are Inside slots (IGroupFacts.IsInsideField of the template's field), so the answers agree with the stores' links.

        /// <summary>The layout of the made level depth classes up from the exact type (0: the object's own, 1: its made base, ...).</summary>
        static int LevelLayout(int exact, int depth)
        {
            for (int d = 0; d < depth; d++) exact = TypeInfo.BaseId(exact);
            return LayoutOf(exact);
        }

        /// <summary>arena.visit: Rt.ArenaVisit on each reference of the level's Inside fields.</summary>
        public static void ArenaVisitFields(int obj, int exact, int depth, long mask)
        {
            int lay = LevelLayout(exact, depth);
            if (lay == 0) return;
            int k = Mem.LoadI32(lay + LCount);
            for (int i = 0; i < k && i < 64; i++)
            {
                if (((mask >> i) & 1) == 0) continue;
                int off = Mem.LoadI32(lay + LOffsets + 4 * i), fd = Mem.LoadI32(lay + LOffsets + 4 * k + 4 * i);
                if (fd == 0) { Rt.ArenaVisit(obj + off); continue; }
                int n = Mem.LoadI32(fd + ORefCount);
                for (int j = 0; j < n; j++) Rt.ArenaVisit(obj + off + Mem.LoadI32(fd + ORefs + 4 * j));
            }
        }

        /// <summary>arena.is_slot: 1 when the offset is a reference of one of the level's Inside fields, else 0.</summary>
        public static int ArenaIsSlotField(int obj, int exact, int depth, long mask, int offset)
        {
            int lay = LevelLayout(exact, depth);
            if (lay == 0) return 0;
            int k = Mem.LoadI32(lay + LCount);
            for (int i = 0; i < k && i < 64; i++)
            {
                if (((mask >> i) & 1) == 0) continue;
                int off = Mem.LoadI32(lay + LOffsets + 4 * i), fd = Mem.LoadI32(lay + LOffsets + 4 * k + 4 * i);
                if (fd == 0) { if (offset == off) return 1; continue; }
                if (offset < off || offset >= off + Size(fd)) continue;
                int n = Mem.LoadI32(fd + ORefCount);
                for (int j = 0; j < n; j++) if (offset == off + Mem.LoadI32(fd + ORefs + 4 * j)) return 1;
                return 0;
            }
            return 0;
        }

        /// <summary>arena.clear: every reference of the made fields released (the Inside ones were taken out by the visit); live: the checked
        /// build's, a reference whose count is zero already (a member dying with this one) let go without a release.</summary>
        public static void ArenaClearFields(int obj, int exact, int live)
        {
            int lay = LayoutOf(exact);
            if (lay == 0) return;
            int desc = Mem.LoadI32(lay + LDesc), n = Mem.LoadI32(desc + ORefCount);
            for (int i = 0; i < n; i++)
            {
                int p = obj + Mem.LoadI32(desc + ORefs + 4 * i), r = Mem.LoadI32(p);
                if (r == 0) continue;
                Mem.StoreI32(p, 0);
                if (live == 0 || Mem.LoadI32(r) != 0) Rt.Release(Rt.Borrow<object>(r));
            }
        }

        // ---- the entry points universal lowering calls (Lower/UniversalLowering.cs)

        /// <summary>The references of the value at the address retained (rt.retain_struct's counts, by descriptor).</summary>
        public static void RetainAt(int addr, int desc) { if ((Flags(desc) & (FRef | FHasRefs)) != 0) RetainRefs(addr, desc); }

        /// <summary>The references of the value at the address released and their words zeroed (rt.release_struct's counts, by descriptor).</summary>
        public static void ReleaseAt(int addr, int desc) { if ((Flags(desc) & (FRef | FHasRefs)) != 0) ReleaseRefs(addr, desc); }

        /// <summary>The instance of the definition the exact type is (it, or the base of it that is one).</summary>
        static int InstanceOf(int exact, int ownerDef)
        {
            for (int x = exact; x >= 0; x = TypeInfo.BaseId(x))
                if (DynTypes.DefinitionOf(x) == ownerDef || !DynTypes.IsDynamic(x) && DefOfProgram(x) == ownerDef) return x;
            throw new PlatformNotSupportedException("universal code: " + TypeInfo.FullName(exact) + " is no instance of " + TypeInfo.FullName(ownerDef));
        }

        static int DefOfProgram(int id)
        {
            int t = TypeInfo.Instances(), n = Mem.LoadI32(t), p = t + 4;
            for (int i = 0; i < n; i++)
            {
                if (Mem.LoadI32(p + 4) == id) return Mem.LoadI32(p);
                p += 12 + 4 * Mem.LoadI32(p + 8);
            }
            return -1;
        }

        /// <summary>The descriptor of type argument k of the instance of ownerDef an exact type is (a universal method's entry).</summary>
        public static int ArgDescOfId(int exact, int ownerDef, int k)
        {
            int x = InstanceOf(exact, ownerDef), ga = TypeInfo.GenericArgs(x);
            return DescOf(Mem.LoadI32(ga + 4 + 4 * k));
        }

        /// <summary>A universal method's context (its entry, when the exact type is not the one its thread saw last): the made layout of the
        /// instance of ownerDef the exact type is, which holds its fields' offsets and its type arguments' descriptors.</summary>
        public static int CtxLayout(int exact, int ownerDef)
        {
            int x = InstanceOf(exact, ownerDef), lay = LayoutOf(x);
            if (lay == 0) throw new PlatformNotSupportedException("universal code: " + TypeInfo.FullName(x) + " has no made layout");
            return lay;
        }

        /// <summary>ArgDescOfId over an object's exact type.</summary>
        public static int ArgDescOf(object o, int ownerDef, int k)
        {
            int a = Rt.AddressOf(o);
            return ArgDescOfId(DynTypes.ExactTypeId(o), ownerDef, k);
        }

        /// <summary>The address of instance field `field` of ownerDef's instance in the object (its made layout's offset).</summary>
        public static int FieldAddress(object o, int ownerDef, int field)
        {
            int x = InstanceOf(DynTypes.ExactTypeId(o), ownerDef);
            int lay = LayoutOf(x);
            if (lay == 0) throw new PlatformNotSupportedException("universal code: " + TypeInfo.FullName(x) + " has no made layout");
            return Rt.AddressOf(o) + Mem.LoadI32(lay + LOffsets + 4 * field);
        }

        /// <summary>Generics.New&lt;T&gt; over a universal T (Lower/UniversalLowering.cs, UniversalGenericsNew): the made instance of the definition over
        /// T's exact type (nullableArg: over the underlying type of T, a Nullable), whose code is the definition's universal template. The program's
        /// own instance of it, or none, throws PlatformNotSupportedException (as today: the template's constructor is not its code).</summary>
        public static int MadeInstanceFor(int def, int desc, int nullableArg)
        {
            int arg = TypeIdOf(desc);
            if (nullableArg != 0)
            {
                if ((Flags(desc) & FNullable) == 0) throw new PlatformNotSupportedException("universal code: " + TypeInfo.FullName(arg) + " is not a Nullable");
                arg = TypeIdOf(DescOfBoxed(desc));
            }
            int id = DynTypes.MakeGeneric(def, new[] { arg });
            if (id < 0 || !DynTypes.IsUniversalInstance(id))
                throw new PlatformNotSupportedException("universal code: " + TypeInfo.FullName(def) + " over " + TypeInfo.FullName(arg) + " has no made instance of its universal template");
            return id;
        }

        /// <summary>rt.univ_box: counts != 0, the box's references are counted anew; 0, the value's own move into it (the caller zeroes the value).</summary>
        public static int BoxValue(int src, int desc, int counts)
        {
            int f = Flags(desc);
            if ((f & FRef) != 0)
            {
                int o = Mem.LoadI32(src);
                if (o != 0 && counts != 0) Rt.Retain(Rt.Borrow<object>(o));
                return o;
            }
            if ((f & FNullable) != 0)
            {
                if (Mem.LoadU8(src) == 0) { if (counts == 0) ReleaseAt(src, desc); return 0; }
                int under = DescOfBoxed(desc);
                return BoxValue(src + NullableValueOffset(under), under, counts);
            }
            int boxed = Mem.LoadI32(desc + OBoxedId);
            int at = TypeInfo.BoxOffset(boxed);
            int box = Rt.AllocObject(at + Math.Max(4, Size(desc)), boxed);
            Mem.Copy(box + at, src, Size(desc));
            if (counts != 0) RetainAt(box + at, desc);
            return box;
        }

        /// <summary>rt.univ_unbox (unbox.any T): .NET's checks and exceptions; the copy's references are retained when counts != 0.</summary>
        public static void UnboxValue(object? o, int dst, int desc, int counts)
        {
            int f = Flags(desc);
            if ((f & FRef) != 0)
            {
                if (o != null && !TypeInfo.IsAssignable(Mem.LoadI32(desc + OTypeId), DynTypes.ExactTypeId(o))) DynTypes.CastFailed(o, Mem.LoadI32(desc + OTypeId));
                int a = o == null ? 0 : Rt.AddressOf(o);
                if (a != 0 && counts != 0) Rt.Retain(o!);
                Mem.StoreI32(dst, a);
                return;
            }
            if ((f & FNullable) != 0)
            {
                Mem.Fill(dst, 0, Size(desc));
                if (o == null) return;
                int under = DescOfBoxed(desc);
                UnboxValue(o, dst + NullableValueOffset(under), under, counts);
                Mem.StoreU8(dst, 1);
                return;
            }
            if (o == null) throw new NullReferenceException();
            int boxed = Mem.LoadI32(desc + OBoxedId);
            int exact = DynTypes.ExactTypeId(o);
            if (exact != boxed && !SameUnboxShape(exact, boxed)) DynTypes.CastFailed(o, boxed);
            Mem.Copy(dst, Rt.AddressOf(o) + TypeInfo.BoxOffset(exact), Size(desc));
            if (counts != 0) RetainAt(dst, desc);
        }

        /// <summary>The references of a universal template's object's fields retained (a clone's counts).</summary>
        public static void RetainFields(int obj, int exactId)
        {
            int lay = LayoutOf(exactId);
            if (lay != 0) RetainRefs(obj, Mem.LoadI32(lay + LDesc));
        }

        /// <summary>A universal value zeroed (initobj, default(T)).</summary>
        public static void Zero(int addr, int desc) => Mem.Fill(addr, 0, Size(desc));

        public static int Flags(int desc) => Mem.LoadI32(desc + OFlags);

        /// <summary>A descriptor made in raw memory (the compiler's table holds the program's; made value types get theirs here).</summary>
        public static int Make(int size, int align, int flags, int typeId, int boxedId, int[] refOffsets, int underlying = 0)
        {
            int n = refOffsets.Length;
            // (ascending: the threaded build's locked stores copy the bytes between the references)
            for (int i = 1; i < n; i++) { int v = refOffsets[i], j = i - 1; while (j >= 0 && refOffsets[j] > v) { refOffsets[j + 1] = refOffsets[j]; j--; } refOffsets[j + 1] = v; }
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

        // (.NET's unbox: the box's type, or an enum and its underlying primitive, or two enums of one underlying type; int and uint differ)
        static bool SameUnboxShape(int a, int b)
        {
            int ka = UnboxKey(a), kb = UnboxKey(b);
            return ka >= 0 && ka == kb;
        }

        /// <summary>The element type an unbox compares (ECMA I.8.2.4's underlying type: an enum's, a primitive's own); -1 for other types.</summary>
        static int UnboxKey(int id)
        {
            int f = TypeInfo.Flags(id);
            if ((f & 2) != 0)
            {
                int info = TypeInfo.EnumInfo(id), size = Mem.LoadI32(info + 8);
                bool uns = Mem.LoadI32(info + 12) != 0;
                return size switch { 1 => uns ? 5 : 4, 2 => uns ? 7 : 6, 4 => uns ? 9 : 8, 8 => uns ? 11 : 10, _ => -1 };
            }
            return (f & 32) != 0 ? TypeInfo.CorElementType(id) : -1;
        }

        /// <summary>A Nullable's value follows its flag at the value's alignment.</summary>
        static int NullableValueOffset(int underDesc) => Math.Max(1, Mem.LoadI32(underDesc + OAlign));

        /// <summary>The descriptor of a Nullable's underlying type (the word after the offsets).</summary>
        static int DescOfBoxed(int nullableDesc) => Mem.LoadI32(nullableDesc + ORefs + 4 * Mem.LoadI32(nullableDesc + ORefCount));
    }
}
