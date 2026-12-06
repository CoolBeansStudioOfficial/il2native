// Arrays of made element types and of any rank (shift 4 piece C, docs/design/SHIFT-4.md 2.3): the array section of DynTypes, moved here so the
// universal-generics piece and this one own disjoint files. A made array type is an interned record (definition ArrayDef for a vector, MdDef(rank) for
// any other array, then the element id); its objects use the program's template array's header id. A made vector's exact id is the word after its
// elements; any other array has its exact id in its own header (Lower/MdArrays.cs: lengths, lower bounds, the exact id, then the elements), whether
// the program made its type or not. docs/SPEC.md 6.6.
using System;
using System.Runtime.CompilerServices;

namespace Il2Wasm.Runtime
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
            if (IsDynamic(elem) ? (TypeInfo.Flags(Forward(elem)) & 1) != 0 : (TypeInfo.Flags(elem) & 1) != 0 || (TypeInfo.Flags2(elem) & 32) != 0) return -1;
            return CanonMdArray(RankOfDef(def));
        }

        /// <summary>A new array of an array type that is not a vector (the program's or a made one) with the lengths and lower bounds (null: all 0),
        /// its exact id in its header. The lengths are not negative (the caller's checks, .NET's).</summary>
        public static int NewMdArray(int arrayId, int rank, int* lengths, int* lowerBounds)
        {
            int el = TypeInfo.ElementId(arrayId);
            int es = (TypeInfo.Flags(IsDynamic(el) ? Forward(el) : el) & 1) != 0 ? TypeInfo.Size(el) : 4;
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
                if ((TypeInfo.Flags(t) & 1) != 0) return TypeInfo.ArrayOf(t);
                return CanonArrayId;
            }
            return (TypeInfo.Flags(elem) & 1) != 0 ? -1 : CanonArrayId;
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
            return a;
        }

        /// <summary>The size of an element of a made array type: a reference's, or its struct template's.</summary>
        static int ElementSizeOf(int arrayId)
        {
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
            Il2WasmArrays.CopyElements((Array)source, 0, Rt.Borrow<Array>(copy), 0, len, es);
            return copy;
        }

        /// <summary>A new array of a reference element type: the array type the program has for it.</summary>
        public static int NewRefArray(int length, int elementId)
        {
            int at = ArrayFor(elementId);
            if (at < 0) throw new PlatformNotSupportedException("shared generic code: an array of " + TypeInfo.FullName(elementId) + " is not a type the program makes (no code exists for it)");
            return IsDynamic(at) ? NewDynArray(length, at) : Rt.AllocArray(length, (TypeInfo.Flags(elementId) & 1) != 0 ? TypeInfo.Size(elementId) : 4, at);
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
                if (Mem.LoadI32(ga) == 1 && Mem.LoadI32(ga + 4) == CanonId)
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
