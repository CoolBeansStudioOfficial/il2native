// Pointer types made at run time (shift 4 D4, Type.MakePointerType): the pointer section of DynTypes, in its own file beside DynArrays.cs. A pointer type
// the program names (int*) is its own type, found through the compiler's table TypeInfo.PointerOf; any other (string*, int**, a pointer to a made
// instance) is an interned record of definition PointerDef over the element id, reflection-only: it has no objects. The kinds its record doesn't answer
// (the element kind PTR, the size, the flags and attributes) are its template's, the program's __Canon*, which no program can name; an array of
// pointers (T*[]) is a made array over the program's __Canon*[], a vector of 4-byte elements that hold no reference.
using System;
using System.Runtime.CompilerServices;

namespace Il2Native.Runtime
{
    public static unsafe partial class DynTypes
    {
        /// <summary>The reserved definition of a made pointer type's record (below every array definition, DynArrays.cs).</summary>
        const int PointerDef = ArrayDef - MaxRank - 1;

        /// <summary>Whether a record's definition is a pointer's.</summary>
        static bool IsPointerDef(int def) => def == PointerDef;

        /// <summary>The table's answer when IL2NATIVE_NO_MADE_POINTERS=1 is set: no made pointer types.</summary>
        const int PointersOff = -2;

        static int s_pointerTemplate = -3;

        /// <summary>The program's __Canon* (-1: none, no canonical machinery; PointersOff: switched off).</summary>
        static int PointerTemplate()
        {
            if (s_pointerTemplate == -3) s_pointerTemplate = Rt.CanonOn() ? TypeInfo.PointerOf(CanonId) : -1;
            return s_pointerTemplate;
        }

        /// <summary>Whether the type (the program's or a made one) is a pointer type: its element kind is PTR.</summary>
        static bool IsPointerType(int id) => id >= 0 && TypeInfo.CorElementType(id) == 0x0F;

        /// <summary>The program's array of __Canon*: the template of every array of pointers made at run time (-1: none).</summary>
        static int PointerArrayTemplate() => PointerTemplate() is int t && t >= 0 ? TypeInfo.ArrayOf(t) : -1;

        /// <summary>The id of the pointer type of an element: the program's own when it names one, else a made one. -1: none (no canonical machinery).</summary>
        public static int PointerFor(int elem)
        {
            int own = IsDynamic(elem) ? -1 : TypeInfo.PointerOf(elem);
            if (own == PointersOff) throw TypeInfo.NotYet("Type.MakePointerType");
            if (own >= 0) return own;
            int t = PointerTemplate();
            if (t == PointersOff) throw TypeInfo.NotYet("Type.MakePointerType");
            if (t < 0) return -1;
            return Intern(PointerDef, new[] { elem }, true, metadataOnly: true);
        }

        /// <summary>DynTypes.Entry's answers for a made pointer type (the compiler's kind numbers).</summary>
        static int PointerEntry(int kind, int id, int r)
        {
            int elem = Mem.LoadI32(r + RFixed);
            switch (kind)
            {
                case 0: return NameOf(r, TypeInfo.FullName(elem) + "*");
                case 6: return NameOf(r + 0, TypeInfo.Name(elem) + "*", 1);
                case 7: return elem;
                case 8: return Rt.AddressOf(TypeInfo.Namespace(elem));
                case 9: return ArrayFor(id);
                case 1: return -1;
                case 2: case 3: return Blob(new int[0]);
                case 4: return 0;
                case 10: return -1;
                case 11: return TypeInfo.AssemblyOf(elem);
                default: return TypeInfo.Flags2(Forward(id));
            }
        }
    }
}
