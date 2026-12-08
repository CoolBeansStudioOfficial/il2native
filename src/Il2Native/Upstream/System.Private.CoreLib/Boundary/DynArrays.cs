// Arrays of made element types and of any rank (shift 4 piece C, docs/design/SHIFT-4.md 2.3): the array section of DynTypes, moved here so the
// universal-generics piece and this one own disjoint files. A made array type is an interned record (definition ArrayDef for a vector, MdDef(rank) for
// any other array, then the element id); its objects use the program's template array's header id. A made vector's exact id is the word after its
// elements; any other array has its exact id in its own header (Lower/MdArrays.cs: lengths, lower bounds, the exact id, then the elements), whether
// the program made its type or not. docs/SPEC.md 6.6.
using System;
using System.Runtime.CompilerServices;

namespace Il2Native.Runtime
{
    public static unsafe partial class DynTypes
    {
        // ---- arrays of made instances (and of reference types the program makes no arrays of): the template is the program's array of __Canon; an object's exact array type is
        // a word after its elements (16 + 4 * length), so the header id, dispatch, destroy and the element copies are the template's

        /// <summary>The reserved definition of a vector's record (T[]); an array of rank r that is not a vector (T[*], T[,], ...) has MdDef(r).</summary>
        const int ArrayDef = -2;

        /// <summary>The largest rank .NET allows.</summary>
        const int MaxRank = 32;

        static int MdDef(int rank) => ArrayDef - rank;

        /// <summary>Whether a record's definition is an array's.</summary>
        static bool IsArrayDef(int def) => def <= ArrayDef && def >= MdDef(MaxRank);

        /// <summary>The rank of an array record's definition: 0 for a vector.</summary>
        static int RankOfDef(int def) => ArrayDef - def;

        /// <summary>The offset of element 0 in an array of the rank that is not a vector (Lower/MdArrays.cs MdDataOffset).</summary>
        public static int MdDataOffset(int rank) => (20 + 8 * rank + 7) / 8 * 8;

        /// <summary>The id of the array type of an element and rank (rank 0: the vector T[]; 1: T[*]; ...): the program's own, or a made one over
        /// the program's array of __Canon of that rank (a reference element). -1: none.</summary>
        public static int ArrayForRank(int elem, int rank)
        {
            if (rank == 0) return ArrayFor(elem);
            if (elem < 0 || rank > MaxRank) return -1;
            if (!IsDynamic(elem)) { int own = ProgramMdArray(elem, rank); if (own >= 0) return own; }
            if (!Rt.CanonOn()) return -1;
            if (ArrayTemplateFor(MdDef(rank), elem) < 0) return -1;
            return Intern(MdDef(rank), new[] { elem }, true);
        }

        /// <summary>The program's constructed array type of the element and rank that is not a vector (-1: the program makes none; a type it only names
        /// cannot be an object's header).</summary>
        static int ProgramMdArray(int elem, int rank)
        {
            int t = TypeInfo.MdArrays(), n = Mem.LoadI32(t);
            for (int i = 0; i < n; i++)
            {
                int p = t + 4 + 12 * i;
                if (Mem.LoadI32(p) == elem && Mem.LoadI32(p + 4) == rank) return Mem.LoadI32(p + 8);
            }
            return -1;
        }

        static int[]? s_mdTemplates;

        /// <summary>The program's array of __Canon of the rank (not a vector): the template of the made arrays of that rank (-1: the program made none).</summary>
        static int CanonMdArray(int rank)
        {
            var t = s_mdTemplates ??= new int[MaxRank + 1];
            if (t[rank] == 0) t[rank] = ProgramMdArray(CanonId, rank) + 2;
            return t[rank] - 2;
        }

        /// <summary>The program's array type every array of this definition and element shares: for a vector, ArrayTemplateFor(elem); for any
        /// other array of a reference element, the program's array of __Canon of the rank (-1: none).</summary>
        static int ArrayTemplateFor(int def, int elem)
        {
            if (def == ArrayDef) return ArrayTemplateFor(elem);
            if (IsPointerType(elem)) return -1; // (an array of pointers that is not a vector: no template, DynPointers.cs)
            if (!IsDynamic(elem) && (TypeInfo.Flags2(elem) & 32) != 0) return -1;
            // (a value element: the template's own md array of the rank for a made shared struct, else the universal md template)
            if (IsDynamic(elem) ? (TypeInfo.Flags(Forward(elem)) & 1) != 0 : (TypeInfo.Flags(elem) & 1) != 0)
            {
                if (IsDynamic(elem)) { int own = ProgramMdArray(Forward(elem), RankOfDef(def)); if (own >= 0) return own; }
                return ArrayTemplateFor(elem) == UnivArrayId && UnivArrayId >= 0 ? UnivMdArray(RankOfDef(def)) : -1;
            }
            return CanonMdArray(RankOfDef(def));
        }

        /// <summary>A new array of an array type that is not a vector (the program's or a made one) with the lengths and lower bounds (null: all 0),
        /// its exact id in its header. The lengths are not negative (the caller's checks, .NET's).</summary>
        public static int NewMdArray(int arrayId, int rank, int* lengths, int* lowerBounds)
        {
            int el = TypeInfo.ElementId(arrayId);
            int es = IsDynamic(arrayId) ? ElementSizeOf(arrayId) : (TypeInfo.Flags(el) & 1) != 0 ? TypeInfo.Size(el) : 4;
            long total = 1;
            for (int d = 0; d < rank; d++)
            {
                if (lowerBounds != null && (long)lowerBounds[d] + lengths[d] > 0x80000000L) throw new ArgumentOutOfRangeException(null, SR.ArgumentOutOfRange_ArrayLBAndLength);
                total *= (uint)lengths[d];
                if (total > 0x7FFFFFFFL) ThrowHelpers.OutOfMemory();
            }
            // (one more word after the elements when the header is a template's (an array of __Canon), as the template's destroy frees)
            int header = HeaderId(arrayId);
            int a = Rt.AllocArrayWithHeader((int)total, es, header, MdDataOffset(rank) + (header != arrayId ? 4 : 0));
            for (int d = 0; d < rank; d++)
            {
                Mem.StoreI32(a + 16 + 4 * d, lengths[d]);
                Mem.StoreI32(a + 16 + 4 * rank + 4 * d, lowerBounds == null ? 0 : lowerBounds[d]);
            }
            Mem.StoreI32(a + 16 + 8 * rank, arrayId);
            return a;
        }

        /// <summary>The name of an array of the element's name: T[], T[*], T[,], ...</summary>
        static string ArraySuffix(int rank) => rank == 0 ? "[]" : rank == 1 ? "[*]" : "[" + new string(',', rank - 1) + "]";

        /// <summary>DynTypes.Entry's answers for a made array type (the compiler's kind numbers).</summary>
        static int ArrayEntry(int kind, int id, int r)
        {
            int elem = Mem.LoadI32(r + RFixed), rank = RankOfDef(Mem.LoadI32(r + RDef));
            switch (kind)
            {
                case 0: return NameOf(r, TypeInfo.FullName(elem) + ArraySuffix(rank));
                case 6: return NameOf(r + 0, TypeInfo.Name(elem) + ArraySuffix(rank), 1);
                case 7: return elem;
                case 8: return Rt.AddressOf(TypeInfo.Namespace(elem));
                case 9: return Intern(ArrayDef, new[] { id }, true);
                case 2: return ArrayInterfaces(r);
                case 1: return TypeInfo.BaseId(Forward(id));
                case 3: return Blob(new int[0]);
                case 4: return 0;
                // (a universal array's elements hold references as its element's descriptor says, not as __UniversalCanon[]'s flags do)
                case 5 when IsUnivTemplate(Forward(id)):
                    return TypeInfo.Flags2(Forward(id)) & ~1 | ((DynLayout.Flags(ElemDescOf(elem)) & (DynLayout.FRef | DynLayout.FHasRefs)) != 0 ? 1 : 0);
                default: return TypeInfo.Flags2(Forward(id));
            }
        }

        /// <summary>The program's array of __Canon: the template every made array type shares.</summary>
        public static int CanonArrayId => TypeInfo.ArrayOf(CanonId);

        /// <summary>The id of the one-dimensional array of a type: the program's own, or (a reference type: the shared canonical array) a made one. -1: none.</summary>
        public static int ArrayFor(int elem)
        {
            int a = IsDynamic(elem) ? -1 : TypeInfo.ArrayOf(elem);
            if (a >= 0 || !Rt.CanonOn() || elem < 0) return a;
            // (a vector of pointers, the program's int* or a made string*: over __Canon*[], DynPointers.cs)
            if (IsPointerType(elem)) return PointerArrayTemplate() < 0 ? -1 : Intern(ArrayDef, new[] { elem }, true);
            // (an array of any rank is an element as any reference type is: Plum[,][]; the guard on md elements predates made md arrays)
            if ((TypeInfo.Flags2(elem) & 32) != 0) return -1;
            // (a value type: only a made instance of a shared generic struct, whose template has a program array: Entry<__Canon,int>[])
            if (ArrayTemplateFor(elem) < 0) return -1;
            return Intern(ArrayDef, new[] { elem }, true);
        }

        /// <summary>The program's array type every array of this element shares: __Canon[] for a reference type, the array of the struct template for a made struct (-1: none).</summary>
        static int ArrayTemplateFor(int elem)
        {
            if (IsPointerType(elem)) return PointerArrayTemplate(); // (a vector of pointers: __Canon*[], DynPointers.cs)
            if (IsDynamic(elem))
            {
                int t = Forward(elem);
                if ((TypeInfo.Flags(t) & 1) != 0) { int pa = TypeInfo.ArrayOf(t); return pa >= 0 ? pa : UnivArrayId; }
                return CanonArrayId;
            }
            return (TypeInfo.Flags(elem) & 1) != 0 ? (HasProgramDesc(elem) ? UnivArrayId : -1) : CanonArrayId;
        }

        /// <summary>A new array of a made array type (its exact id after its elements).</summary>
        public static int NewDynArray(int length, int arrayId)
        {
            if (length < 0) ThrowHelpers.Overflow();
            int es = ElementSizeOf(arrayId);
            long total = 16L + (long)es * length + 4;
            if (total > 0x7FFF0000L) ThrowHelpers.OutOfMemory();
            int a = Rt.AllocObject((int)total, Forward(arrayId));
            Mem.StoreI32(a + 12, length);
            Mem.StoreI32(a + 16 + es * length, arrayId);
            if (Forward(arrayId) == UnivArrayId) UnivNote(a, arrayId);
            return a;
        }

        /// <summary>The size of an element of a made array type: a reference's, its struct template's, or (a universal array) its descriptor's.</summary>
        static int ElementSizeOf(int arrayId)
        {
            if (IsUnivTemplate(Forward(arrayId))) return UnivTypeElemSize(arrayId);
            int el = TypeInfo.ElementId(Forward(arrayId));
            return (TypeInfo.Flags(el) & 1) != 0 ? TypeInfo.Size(el) : 4;
        }

        /// <summary>The header id a made type's objects have: the template's.</summary>
        public static int HeaderId(int id) => IsDynamic(id) ? Forward(id) : id;

        /// <summary>A store of the object `val` into the made array `arr`: its element type is the exact one.</summary>
        public static void ArrayStore(int arr, int val)
        {
            int exact = Mem.LoadI32(arr + 16 + 4 * Mem.LoadI32(arr + 12));
            int elem = TypeInfo.ElementId(exact);
            if (!TypeInfo.IsAssignable(elem, ExactTypeId(Rt.Borrow<object>(val)))) throw new ArrayTypeMismatchException();
        }

        /// <summary>A copy of a made array (its elements counted), of its rank, lengths and lower bounds.</summary>
        public static int CloneArray(object source)
        {
            int exact = ExactTypeId(source);
            int len = ((Array)source).Length;
            int rank = RankOfDef(Mem.LoadI32(Rec(exact) + RDef));
            int es = ElementSizeOf(exact), copy;
            if (rank == 0) copy = NewDynArray(len, exact);
            else
            {
                // (an array that is not a vector: a block of the source's size (its header is a template's: the word its destroy frees
                // after the elements), then its lengths, lower bounds and exact id word as they are)
                copy = Rt.AllocArrayWithHeader(len, es, Forward(exact), MdDataOffset(rank) + 4);
                Mem.Copy(copy + 16, Rt.AddressOf(source) + 16, 8 * rank + 4);
            }
            Il2NativeArrays.CopyElements((Array)source, 0, Rt.Borrow<Array>(copy), 0, len, es);
            return copy;
        }

        /// <summary>A new array of a reference element type: the array type the program has for it.</summary>
        public static int NewRefArray(int length, int elementId)
        {
            int at = ArrayFor(elementId);
            if (at < 0) throw new PlatformNotSupportedException("shared generic code: an array of " + TypeInfo.FullName(elementId) + " is not a type the program makes (no code exists for it)");
            return IsDynamic(at) ? NewDynArray(length, at) : Rt.AllocArray(length, (TypeInfo.Flags(elementId) & 1) != 0 ? TypeInfo.Size(elementId) : 4, at);
        }

        // ---- made vectors of value types (D2 step 2, docs/design/SHIFT-4.md 2.3): a value type the program makes no array of has its made
        // vectors over the program's __UniversalCanon[] (compiled only when universal code or an array creator over an unfollowed element can
        // need it). The element's size and references are its descriptor's (DynLayout.DescOf). The exact id is the word after the elements,
        // as for any made vector, but finding that word needs the element size, which needs the exact id: so a side table maps each live
        // universal array's address to its exact id (open addressing with linear probing, in raw memory, under the DynTypes lock). NewDynArray
        // inserts the entry (a clone is made by NewDynArray too), the universal array's destroy (UnivDestroy) removes it. Internal only.

        static int s_univArray1, s_univTable, s_univCap, s_univCount;

        /// <summary>The program's __UniversalCanon[] (-1: none). Found once and kept plus 2 (0: not looked for yet, 1: none).</summary>
        public static int UnivArrayId
        {
            get
            {
                if (s_univArray1 == 0)
                {
                    int u = Mem.LoadI32(DynLayout.Info());
                    int a = u >= 0 && DynLayout.IsUniversalCanon(u) ? TypeInfo.ArrayOf(u) : -1;
                    s_univArray1 = a + 2;
                }
                return s_univArray1 - 2;
            }
        }

        // ---- made md arrays of value types (lead shift-4-arrays 001337): over the program's __UniversalCanon[*], __UniversalCanon[,], ... (the
        // universal md templates, made for the ranks the program's creators can ask for, Lower/CanonicalArrays.cs). Their layout is any made md
        // array's (NewMdArray): lengths and lower bounds at 16, the exact id at 16 + 8 rank, the elements at MdDataOffset(rank) by the element
        // descriptor's size, one word after them; the exact id is in the header, so they need no side table. The Univ* functions below take
        // either kind of universal array. IL2NATIVE_NO_UNIVERSAL_MD_ARRAYS=1 (or IL2NATIVE_NO_UNIVERSAL_ARRAYS=1): no template, the old error.

        static int s_ucId1;
        static int[]? s_univMd;

        /// <summary>The program's __UniversalCanon (-1: none).</summary>
        static int UcId
        {
            get
            {
                if (s_ucId1 == 0) { int u = Mem.LoadI32(DynLayout.Info()); s_ucId1 = (u >= 0 && DynLayout.IsUniversalCanon(u) ? u : -1) + 2; }
                return s_ucId1 - 2;
            }
        }

        /// <summary>The program's universal md template of the rank (-1: none).</summary>
        static int UnivMdArray(int rank)
        {
            if (UcId < 0 || UnivArrayId < 0) return -1;
            var t = s_univMd ??= new int[MaxRank + 1];
            if (t[rank] == 0) t[rank] = ProgramMdArray(UcId, rank) + 2;
            return t[rank] - 2;
        }

        /// <summary>Whether a program array type is a universal template (the vector or an md one).</summary>
        static bool IsUnivTemplate(int t) => t >= 0 && (t == UnivArrayId || UcId >= 0 && TypeInfo.ElementId(t) == UcId);

        /// <summary>The offset of element 0 of a universal array (16 for the vector, MdDataOffset(rank) for an md one).</summary>
        static int UnivData(int arr)
        {
            int h = Mem.LoadI32(arr + 4); // (the header's id, the template's: Rt.TypeId would ask rt.exact_tid, which asks here)
            return h == UnivArrayId ? 16 : MdDataOffset(TypeInfo.Rank(h));
        }

        /// <summary>The offset of element 0 of any array (a copy's source may be a vector or a T[*] of the other kind: Array.Copy allows it).</summary>
        static int DataOf(int arr)
        {
            int code = Il2NativeArrays.RankOf(Rt.Borrow<Array>(arr));
            return code == 1 ? 16 : MdDataOffset(code >> 1);
        }

        /// <summary>rt.array_rank's case for a universal array: the layout code (1 for the vector, 2 rank + 1 for an md one).</summary>
        public static int UnivRankCode(int arr)
        {
            int h = Mem.LoadI32(arr + 4); // (the header's id, the template's: Rt.TypeId would ask rt.exact_tid, which asks here)
            return h == UnivArrayId ? 1 : 2 * TypeInfo.Rank(h) + 1;
        }

        // (the two calls a made array of any element makes into the universal array's run time go through the compiler's stubs, so a program
        // without the universal array has none of it: rt.univ_type_elem_size and rt.univ_note call the functions below only when it has one,
        // Lower/UniversalArrays.cs)

        /// <summary>The element size of a made array type over the universal array (UnivTypeElemSizeImpl).</summary>
        [Intrinsic] static extern int UnivTypeElemSize(int arrayId);

        /// <summary>A new universal array's side-table entry (UnivNoteImpl).</summary>
        [Intrinsic] static extern void UnivNote(int arr, int arrayId);

        /// <summary>The descriptor of a value type made at run time (DynLayout.DescOf): only a universal template's instance is one an array of
        /// which is universal, so a program without universal templates has no call to make.</summary>
        [Intrinsic] static extern int UnivMadeDesc(int typeId);

        /// <summary>The descriptor of a universal array's element: the compiler's table's for the program's value types, else a made one's.</summary>
        static int ElemDescOf(int elem) => IsDynamic(elem) ? UnivMadeDesc(elem) : ProgramDesc(elem);

        public static int UnivTypeElemSizeImpl(int arrayId) => DynLayout.Size(ElemDescOf(TypeInfo.ElementId(arrayId)));

        public static void UnivNoteImpl(int arr, int arrayId) => UnivPut(arr, arrayId);

        /// <summary>Whether the program's value type has a descriptor in the compiler's table.</summary>
        static bool HasProgramDesc(int typeId) => UnivArrayId >= 0 && ProgramDesc(typeId) != 0;

        /// <summary>The descriptor of the program's value type in the compiler's table (DynLayout.Info's sorted part; 0: none).</summary>
        static int ProgramDesc(int typeId)
        {
            int info = DynLayout.Info(), lo = 0, hi = Mem.LoadI32(info + 4) - 1;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1, id = Mem.LoadI32(info + 8 + 8 * mid);
                if (id == typeId) return Mem.LoadI32(info + 12 + 8 * mid);
                if (id < typeId) lo = mid + 1; else hi = mid - 1;
            }
            return 0;
        }

        static int UnivSlot(int arr) => (int)((uint)arr * 2654435769u >> 7) & (s_univCap - 1);

        static void UnivPut(int arr, int exact)
        {
            Lock();
            try
            {
                if (2 * (s_univCount + 1) > s_univCap)
                {
                    int old = s_univTable, oldCap = s_univCap;
                    s_univCap = oldCap == 0 ? 64 : 2 * oldCap;
                    s_univTable = Rt.Alloc(8 * s_univCap);
                    Mem.Fill(s_univTable, 0, 8 * s_univCap);
                    s_univCount = 0;
                    for (int j = 0; j < oldCap; j++) if (Mem.LoadI32(old + 8 * j) != 0) UnivInsert(Mem.LoadI32(old + 8 * j), Mem.LoadI32(old + 8 * j + 4));
                    if (old != 0) Rt.Free(old, 8 * oldCap);
                }
                UnivInsert(arr, exact);
            }
            finally { Unlock(); }
        }

        static void UnivInsert(int arr, int exact)
        {
            int i = UnivSlot(arr);
            while (Mem.LoadI32(s_univTable + 8 * i) != 0) i = (i + 1) & (s_univCap - 1);
            Mem.StoreI32(s_univTable + 8 * i, arr); Mem.StoreI32(s_univTable + 8 * i + 4, exact);
            s_univCount++;
        }

        /// <summary>The slot of a live universal array's entry (the lock held).</summary>
        static int UnivFind(int arr)
        {
            if (s_univCap != 0)
                for (int i = UnivSlot(arr); ; i = (i + 1) & (s_univCap - 1))
                {
                    int k = Mem.LoadI32(s_univTable + 8 * i);
                    if (k == arr) return i;
                    if (k == 0) break;
                }
            throw new InvalidOperationException("il2native: a universal array without its exact type");
        }

        /// <summary>The exact id of a live universal array (rt.exact_tid's case for __UniversalCanon[]).</summary>
        public static int UnivExactId(int arr)
        {
            // (an array that is not a vector: its exact id is in its header, at 16 + 8 rank)
            int h = Mem.LoadI32(arr + 4); // (the header's id, the template's: Rt.TypeId would ask rt.exact_tid, which asks here)
            if (h != UnivArrayId) return Mem.LoadI32(arr + 16 + 8 * TypeInfo.Rank(h));
            Lock();
            try { return Mem.LoadI32(s_univTable + 8 * UnivFind(arr) + 4); }
            finally { Unlock(); }
        }

        /// <summary>The entry's removal (linear probing's backward shift: the entries after it in its run move up, so no search stops early).</summary>
        static void UnivRemove(int arr)
        {
            Lock();
            try
            {
                int i = UnivFind(arr), mask = s_univCap - 1;
                for (int j = (i + 1) & mask; ; j = (j + 1) & mask)
                {
                    int k = Mem.LoadI32(s_univTable + 8 * j);
                    if (k == 0) break;
                    int home = UnivSlot(k);
                    // (an entry whose home is not cyclically in (i, j] can fill the hole)
                    if (((j - home) & mask) >= ((j - i) & mask))
                    {
                        Mem.StoreI32(s_univTable + 8 * i, k); Mem.StoreI32(s_univTable + 8 * i + 4, Mem.LoadI32(s_univTable + 8 * j + 4));
                        i = j;
                    }
                }
                Mem.StoreI32(s_univTable + 8 * i, 0); Mem.StoreI32(s_univTable + 8 * i + 4, 0);
                s_univCount--;
            }
            finally { Unlock(); }
        }

        /// <summary>The descriptor of a universal array's element.</summary>
        public static int UnivElemDesc(int arr) => ElemDescOf(TypeInfo.ElementId(UnivExactId(arr)));

        /// <summary>rt.array_elem_size's case for __UniversalCanon[].</summary>
        public static int UnivElemSize(int arr) => DynLayout.Size(UnivElemDesc(arr));

        /// <summary>rt.array_counted's case for __UniversalCanon[]: whether the elements hold references.</summary>
        public static int UnivCounted(int arr) => (DynLayout.Flags(UnivElemDesc(arr)) & (DynLayout.FRef | DynLayout.FHasRefs)) != 0 ? 1 : 0;

        /// <summary>rt.array_copy's case for a destination of __UniversalCanon[] (src, si, dst, di, n). Elements with references: element by
        /// element, each a linked store of a struct (AssignOne), in the order that keeps overlapping ranges right; the elements are slots a cycle
        /// can close through (the element hub is closed, Memory/Groups.cs), so each reference is linked as Array.Copy of a program array of such
        /// structs does (rt.move_structs, MEMORY-IR 5.3). Others: the bytes moved.</summary>
        public static void UnivCopy(int src, int si, int dst, int di, int n)
        {
            int desc = UnivElemDesc(dst), size = DynLayout.Size(desc);
            int from = src + DataOf(src) + si * size, to = dst + UnivData(dst) + di * size;
            if (from == to || n <= 0) return;
            if ((DynLayout.Flags(desc) & (DynLayout.FRef | DynLayout.FHasRefs)) == 0) { Mem.Copy(to, from, n * size); return; }
            if ((uint)to <= (uint)from) for (int i = 0; i < n; i++) AssignOne(desc, size, to + i * size, from + i * size);
            else for (int i = n - 1; i >= 0; i--) AssignOne(desc, size, to + i * size, from + i * size);
        }

        /// <summary>rt.array_clear's case for __UniversalCanon[] (arr, index, n): each element's references let go as linked stores of null
        /// (ClearOne), then the zeros.</summary>
        public static void UnivClear(int arr, int index, int n)
        {
            int desc = UnivElemDesc(arr), size = DynLayout.Size(desc), at = arr + UnivData(arr) + index * size;
            if ((DynLayout.Flags(desc) & (DynLayout.FRef | DynLayout.FHasRefs)) != 0) for (int i = 0; i < n; i++) ClearOne(desc, at + i * size);
            Mem.Fill(at, 0, n * size);
        }

        /// <summary>rt.array_assign of a universal array (Array.SetValue's store of a struct, Il2NativeArrays.AssignElement): the element at
        /// `addr` takes the bytes at `src` as one linked store (AssignOne). 0, nothing done, for elements without references.</summary>
        public static int UnivAssign(int arr, int addr, int src)
        {
            int desc = UnivElemDesc(arr);
            if ((DynLayout.Flags(desc) & (DynLayout.FRef | DynLayout.FHasRefs)) == 0) return 0;
            AssignOne(desc, DynLayout.Size(desc), addr, src);
            return 1;
        }

        /// <summary>A struct of the descriptor stored over the one at `to` from `from`: each reference counted, linked as the store it is and
        /// the old one unlinked (Rt.LinkAt, Rt.UnlinkAt, as Lower/Groups.cs CopyAssignFn), then the other bytes.</summary>
        static void AssignOne(int desc, int size, int to, int from)
        {
            int refs = Mem.LoadI32(desc + DynLayout.ORefCount);
            for (int k = 0; k < refs; k++)
            {
                int off = Mem.LoadI32(desc + DynLayout.ORefs + 4 * k);
                int v = Mem.LoadI32(from + off);
                if (v != 0) Rt.Retain(Rt.Borrow<object>(v));
                v = Rt.LinkAt(v, to + off);
                int old = Mem.LoadI32(to + off);
                Mem.StoreI32(to + off, v);
                Rt.UnlinkAt(old, to + off);
            }
            // (the other bytes; the references are the same words by now)
            Mem.Copy(to, from, size);
        }

        /// <summary>The references of the struct at `at` let go as linked stores of null (as CopyAssignFn's clear, ClearLinkedFn).</summary>
        static void ClearOne(int desc, int at)
        {
            int refs = Mem.LoadI32(desc + DynLayout.ORefCount);
            for (int k = 0; k < refs; k++)
            {
                int off = Mem.LoadI32(desc + DynLayout.ORefs + 4 * k);
                int v = Rt.LinkAt(0, at + off);
                int old = Mem.LoadI32(at + off);
                Mem.StoreI32(at + off, v);
                Rt.UnlinkAt(old, at + off);
            }
        }

        /// <summary>retain_contents' case for __UniversalCanon[] (a clone copies the elements whole).</summary>
        public static void UnivRetainContents(int arr)
        {
            int desc = UnivElemDesc(arr), size = DynLayout.Size(desc), n = Mem.LoadI32(arr + 12), data = arr + UnivData(arr);
            for (int i = 0; i < n; i++) DynLayout.RetainAt(data + i * size, desc);
        }

        /// <summary>The destroy of a universal array: each element's references released, a vector's side-table entry removed. Returns its
        /// size (the header, the elements and the word after them) for the free.</summary>
        public static int UnivDestroy(int arr)
        {
            int desc = UnivElemDesc(arr), size = DynLayout.Size(desc), n = Mem.LoadI32(arr + 12), off = UnivData(arr);
            for (int i = 0; i < n; i++) DynLayout.ReleaseAt(arr + off + i * size, desc);
            if (off == 16) UnivRemove(arr);
            return off + size * n + 4;
        }

        /// <summary>arena.clear of a universal array (a member of a group that is let go): its elements' references released (one whose count is
        /// zero already, a member dying with it, let go with nothing done, as rt.release_live does), its entry removed, and its size (the
        /// elements, the header and the exact id word) left in its word at 16 (an element's, or the exact id's when it has none) for arena.free.</summary>
        public static void UnivArenaClear(int arr)
        {
            int desc = UnivElemDesc(arr), size = DynLayout.Size(desc), n = Mem.LoadI32(arr + 12), refs = Mem.LoadI32(desc + DynLayout.ORefCount), off = UnivData(arr);
            for (int i = 0; i < n; i++)
                for (int k = 0; k < refs; k++)
                {
                    int r = Mem.LoadI32(arr + off + i * size + Mem.LoadI32(desc + DynLayout.ORefs + 4 * k));
                    if (r != 0 && Mem.LoadI32(r) != 0) Rt.Release(Rt.Borrow<object>(r));
                }
            if (off == 16) UnivRemove(arr);
            Mem.StoreI32(arr + 16, off + size * n + 4);
        }

        /// <summary>arena.visit of a universal array: Rt.ArenaVisitElement on each reference of each element.</summary>
        public static void UnivArenaVisit(int arr)
        {
            int desc = UnivElemDesc(arr), size = DynLayout.Size(desc), n = Mem.LoadI32(arr + 12), refs = Mem.LoadI32(desc + DynLayout.ORefCount), data = arr + UnivData(arr);
            for (int i = 0; i < n; i++)
                for (int k = 0; k < refs; k++) Rt.ArenaVisitElement(data + i * size + Mem.LoadI32(desc + DynLayout.ORefs + 4 * k));
        }

        /// <summary>arena.is_slot of a universal array: 2 when the offset is a reference of an element, else 0.</summary>
        public static int UnivArenaIsSlot(int arr, int offset)
        {
            int desc = UnivElemDesc(arr), size = DynLayout.Size(desc), n = Mem.LoadI32(arr + 12), refs = Mem.LoadI32(desc + DynLayout.ORefCount), off = UnivData(arr);
            if (offset < off || size == 0 || offset >= off + size * n) return 0;
            int within = (offset - off) % size;
            for (int k = 0; k < refs; k++) if (Mem.LoadI32(desc + DynLayout.ORefs + 4 * k) == within) return 2;
            return 0;
        }

        /// <summary>The address of element i of a vector whose elements have the size (universal code's ldelema, ldelem and stelem over T[]),
        /// after .NET's checks: NullReferenceException, IndexOutOfRangeException.</summary>
        public static int UnivElemAddr(object? arr, int i, int size)
        {
            if (arr == null) throw new NullReferenceException();
            int a = Rt.AddressOf(arr);
            if ((uint)i >= (uint)Mem.LoadI32(a + 12)) throw new IndexOutOfRangeException();
            return a + 16 + i * size;
        }

        /// <summary>A new vector of the type argument whose descriptor is given (universal code's newarr T): the program's array of the type
        /// when it has one, else a made one (over __UniversalCanon[] for a value type, __Canon[] for a reference type).</summary>
        public static int NewUnivArray(int length, int desc)
        {
            int elem = DynLayout.TypeIdOf(desc);
            int at = ArrayFor(elem);
            if (at < 0) throw new PlatformNotSupportedException("universal code: an array of " + TypeInfo.FullName(elem) + " is not a type the program makes (no code exists for it)");
            if (IsDynamic(at)) return NewDynArray(length, at);
            if (length < 0) ThrowHelpers.Overflow();
            return Rt.AllocArray(length, DynLayout.Size(desc), at);
        }

        /// <summary>The interfaces of a made array: the template array's, those over __Canon made over the element.</summary>
        static int ArrayInterfaces(int r)
        {
            int b = Mem.LoadI32(r + RIfaces);
            if (b != 0) return b;
            int elem = Mem.LoadI32(r + RFixed), tmpl = Mem.LoadI32(r + RTemplate);
            int tb = TypeInfo.Interfaces(tmpl), n = Mem.LoadI32(tb);
            var ids = new int[n];
            int k = 0;
            for (int i = 0; i < n; i++)
            {
                int it = Mem.LoadI32(tb + 4 + 4 * i), ga = TypeInfo.GenericArgs(it);
                if (Mem.LoadI32(ga) == 1 && (Mem.LoadI32(ga + 4) == CanonId || DynLayout.IsUniversalCanon(Mem.LoadI32(ga + 4))))
                {
                    int made = Intern(DefOf(it), new[] { elem }, true);
                    if (made >= 0) ids[k++] = made;
                }
                else ids[k++] = it;
            }
            var list = new int[k];
            for (int i = 0; i < k; i++) list[i] = ids[i];
            b = Blob(list);
            Mem.StoreI32(r + RIfaces, b);
            return b;
        }
    }
}
