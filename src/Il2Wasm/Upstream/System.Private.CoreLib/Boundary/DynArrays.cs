// Arrays of made element types (shift 4 piece C, docs/design/SHIFT-4.md 2.3): the array section of DynTypes, moved here so the universal-generics
// piece and this one own disjoint files. A made array type is an interned record (definition ArrayDef, the element id); its objects use the program's
// template array's header id, and their exact id is the word after the elements. docs/SPEC.md 6.6.
using System;
using System.Runtime.CompilerServices;

namespace Il2Wasm.Runtime
{
    public static unsafe partial class DynTypes
    {
        // ---- arrays of made instances (and of reference types the program makes no arrays of): the template is the program's array of __Canon; an object's exact array type is
        // a word after its elements (16 + 4 * length), so the header id, dispatch, destroy and the element copies are the template's

        /// <summary>The reserved definition of an array record.</summary>
        const int ArrayDef = -2;

        /// <summary>The program's array of __Canon: the template every made array type shares.</summary>
        public static int CanonArrayId => TypeInfo.ArrayOf(CanonId);

        /// <summary>The id of the one-dimensional array of a type: the program's own, or (a reference type: the shared canonical array) a made one. -1: none.</summary>
        public static int ArrayFor(int elem)
        {
            int a = IsDynamic(elem) ? -1 : TypeInfo.ArrayOf(elem);
            if (a >= 0 || !Rt.CanonOn() || elem < 0) return a;
            if ((TypeInfo.Flags2(elem) & 32) != 0 || (TypeInfo.Flags(elem) & 4) != 0 && TypeInfo.Rank(elem) != 1) return -1;
            // (a value type: only a made instance of a shared generic struct, whose template has a program array: Entry<__Canon,int>[])
            if (ArrayTemplateFor(elem) < 0) return -1;
            return Intern(ArrayDef, new[] { elem }, true);
        }

        /// <summary>The program's array type every array of this element shares: __Canon[] for a reference type, the array of the struct template for a made struct (-1: none).</summary>
        static int ArrayTemplateFor(int elem)
        {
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

        /// <summary>A copy of a made array (its elements counted).</summary>
        public static int CloneArray(object source)
        {
            int exact = ExactTypeId(source);
            int len = ((Array)source).Length;
            int copy = NewDynArray(len, exact);
            Il2WasmArrays.CopyElements((Array)source, 0, Rt.Borrow<Array>(copy), 0, len, ElementSizeOf(exact));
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
