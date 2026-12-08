using System;
using System.Runtime.CompilerServices;

namespace Il2Native.Runtime
{
    /// <summary>What the compiler knows of an array at run time (from its type id), for Array's runtime half.</summary>
    internal static unsafe class Il2NativeArrays
    {
        /// <summary>The array's layout code (Lower/MdArrays.cs ArrayLayoutCode): 1 for a vector (T[]), 2 rank + 1 for any other array.</summary>
        [Intrinsic] internal static extern int RankOf(Array a);
        /// <summary>The array's rank (a T[*] is 1, not a vector).</summary>
        internal static int Rank(Array a) { int code = RankOf(a); return code == 1 ? 1 : code >> 1; }
        /// <summary>Whether the array is a vector (T[]): no lengths, lower bounds or exact id word before its elements.</summary>
        internal static bool IsVector(Array a) => RankOf(a) == 1;
        [Intrinsic] internal static extern int ElementSize(Array a);
        [Intrinsic] internal static extern bool HasCountedElements(Array a);
        /// <summary>Copies elements of arrays of one element type, counting references (overlap allowed).</summary>
        [Intrinsic] internal static extern void CopyElements(Array src, int si, Array dst, int di, int length, int size);
        [Intrinsic] internal static extern void ClearElements(Array a, int index, int length, int size);
        /// <summary>Stores the struct at `src` (its bytes, the element type's) into the element at `addr` when the array's elements are
        /// slots a cycle can close through (a groups build, Lower/Groups.cs CopyAssignFn): each reference counted, linked as the store it is
        /// and the old one unlinked (MEMORY-IR 5.3), then the other bytes. False, nothing done, for any other array: a plain copy is right.</summary>
        [Intrinsic] internal static extern bool AssignElement(Array a, int addr, int src);
        /// <summary>Tells the compiler that elements are read as objects: every array's element type is boxed somewhere.</summary>
        [Intrinsic] internal static extern void BoxesElements();

        /// <summary>Array.Clear of elements that are or hold counted references: each is released, then the zeros.
        /// False when the elements hold none (the caller's zeros are all there is to do).</summary>
        internal static bool ClearCounted(Array a, int index, int length)
        {
            if (!HasCountedElements(a)) return false;
            ClearElements(a, index, length, ElementSize(a));
            return true;
        }

        /// <summary>The address of element 0: 16 in a vector, (20 + 8 rank) rounded up to 8 in any other array (lengths, lower bounds
        /// and the exact id before it), which is (16 + 4 code) rounded up to 8 for both.</summary>
        internal static int Data(Array a)
        {
            int code = RankOf(a);
            return Rt.AddressOf(a) + (code == 1 ? 16 : (16 + 4 * code + 7) / 8 * 8);
        }

        /// <summary>A dimension's length; IndexOutOfRangeException for a dimension the array does not have (.NET's GetLength).</summary>
        internal static int LengthOf(Array a, int dimension)
        {
            int code = RankOf(a);
            if (code == 1) { if (dimension != 0) NoDimension(); return a.Length; }
            if ((uint)dimension >= (uint)(code >> 1)) NoDimension();
            return Mem.LoadI32(Rt.AddressOf(a) + 16 + 4 * dimension);
        }

        /// <summary>A dimension's lower bound (0 in a vector); IndexOutOfRangeException for a dimension the array does not have.</summary>
        internal static int LowerBoundOf(Array a, int dimension)
        {
            int code = RankOf(a);
            if (code == 1) { if (dimension != 0) NoDimension(); return 0; }
            int rank = code >> 1;
            if ((uint)dimension >= (uint)rank) NoDimension();
            return Mem.LoadI32(Rt.AddressOf(a) + 16 + 4 * rank + 4 * dimension);
        }

        /// <summary>CoreCLR's error for an element Array.Copy cannot store (its cast helper's message, both types by their exact names).</summary>
        internal static InvalidCastException ElementCast(object o, int to)
        {
            ThrowHelpers.InvalidCast(o, TypeInfo.FullName(to)); // (the cast helpers' error, which names a made object by its exact type)
            return null!;
        }

        /// <summary>ArgumentOutOfRangeException.ThrowIfLessThan's error for an index below an array's lower bound (one helper for both indices).</summary>
        internal static void BelowBound(int value, int lowerBound, string name)
            => throw new ArgumentOutOfRangeException(name, value, SR.Format(SR.ArgumentOutOfRange_Generic_MustBeGreaterOrEqual, name, value, lowerBound));

        static void NoDimension() => throw new IndexOutOfRangeException(SR.IndexOutOfRange_ArrayRankIndex);

        /// <summary>CoreCLR's TypeLoadException for an array type of a rank above 32 (the element's name with the rank's commas).</summary>
        internal static Exception RankTooLarge(Type element, int rank)
            => new TypeLoadException(SR.Format(SR.ClassLoad_RankTooLarge, element.FullName + "[" + new string(',', rank - 1) + "]", element.Assembly.FullName));

        /// <summary>A primitive's element kind (CorElementType), an enum's its underlying type's; 0 for other types.</summary>
        internal static int PrimitiveKind(int id)
        {
            int flags = TypeInfo.Flags(id);
            if ((flags & 2) != 0)
            {
                int info = TypeInfo.EnumInfo(id);
                int size = Mem.LoadI32(info + 8);
                bool unsigned = Mem.LoadI32(info + 12) != 0;
                return size switch { 1 => unsigned ? 0x05 : 0x04, 2 => unsigned ? 0x07 : 0x06, 4 => unsigned ? 0x09 : 0x08, _ => unsigned ? 0x0B : 0x0A };
            }
            return (flags & 32) != 0 ? TypeInfo.CorElementType(id) : 0;
        }

        /// <summary>Element `pos` as an object: a reference as it is, a value boxed (Array.GetValue).</summary>
        internal static object? GetBoxed(Array a, int pos)
        {
            BoxesElements();
            int e = TypeInfo.ElementId(Rt.TypeId(a));
            int size = ElementSize(a);
            int addr = Data(a) + pos * size;
            return BoxAt(e, addr, size, "boxing an array element of a struct with references");
        }

        /// <summary>The value of type `e` (`size` bytes) at `addr` as an object: a reference as it is, a value boxed.
        /// `what` names the operation in the error a struct with references gets (not supported yet).</summary>
        internal static object? BoxAt(int e, int addr, int size, string what)
        {
            if ((TypeInfo.Flags(e) & 1) == 0) return Rt.Borrow<object>(Mem.LoadI32(addr));
            // (a Nullable<T> boxes as nothing or as a T)
            if (IsNullable(e))
            {
                int info = TypeInfo.NullableInfo(e);
                if (info == 0) throw TypeInfo.NotYet(what);
                if (Mem.LoadI8(addr + (info & 0xFFFF)) == 0) return null;
                int t = TypeInfo.GenericArgs(e) is int ga && Mem.LoadI32(ga) > 0 ? Mem.LoadI32(ga + 4) : throw TypeInfo.NotYet(what);
                return BoxAt(t, addr + (info >>> 16), TypeInfo.Size(t), what);
            }
            int off = TypeInfo.BoxOffset(e);
            int box = Rt.AllocObject(off + size, e);
            Mem.Copy(box + off, addr, size);
            var o = Rt.Take<object>(box);
            // (the references inside the copy are counted: the box owns them too)
            if ((TypeInfo.Flags2(e) & 1) != 0) Rt.RetainContents(o);
            return o;
        }

        /// <summary>Stores an object into element `pos` (Array.SetValue): a reference of an assignable type, or a box
        /// of the element type (or of a primitive or enum with its bits); null clears a value element.</summary>
        [RawStores("modeled")]
        internal static void SetBoxed(Array a, int pos, object? value)
        {
            int e = TypeInfo.ElementId(Rt.TypeId(a));
            int size = ElementSize(a);
            int addr = Data(a) + pos * size;
            if ((TypeInfo.Flags(e) & 1) == 0)
            {
                if (value != null && !TypeInfo.IsAssignable(e, Rt.TypeId(value))) throw new InvalidCastException(SR.InvalidCast_StoreArrayElement);
                Unsafe.AsRef<object?>((void*)addr) = value;
                return;
            }
            bool counted = (TypeInfo.Flags2(e) & 1) != 0;
            if (IsNullable(e))
            {
                int info = TypeInfo.NullableInfo(e);
                if (info == 0) throw TypeInfo.NotYet("storing into an array of nullables");
                int t = TypeInfo.GenericArgs(e) is int ga && Mem.LoadI32(ga) > 0 ? Mem.LoadI32(ga + 4) : throw TypeInfo.NotYet("storing into an array of nullables");
                if (value != null && Rt.TypeId(value) != t) throw new InvalidCastException(SR.InvalidCast_StoreArrayElement);
                // (into slots a cycle can close through: the element's new bytes made aside, then stored as one linked struct store)
                if (counted && LinkedStore(a, addr, size, value, info, t)) return;
                // (the new contents are counted first: the value may be what the element holds)
                if (value != null && counted) Rt.RetainContents(value);
                if (counted) DropElement(e, addr, size);
                new Span<byte>((void*)addr, size).Clear();
                if (value == null) return;
                Mem.Copy(addr + (info >>> 16), Rt.AddressOf(value) + TypeInfo.BoxOffset(t), TypeInfo.Size(t));
                Mem.StoreU8(addr + (info & 0xFFFF), 1);
                return;
            }
            if (value == null)
            {
                if (counted && LinkedStore(a, addr, size, null, 0, 0)) return;
                if (counted) DropElement(e, addr, size);
                new Span<byte>((void*)addr, size).Clear();
                return;
            }
            int v = Rt.TypeId(value);
            if (v != e && ((TypeInfo.Flags(e) & 2) != 0 || PrimitiveKind(v) == 0 || PrimitiveKind(v) != PrimitiveKind(e))) throw new InvalidCastException(SR.InvalidCast_StoreArrayElement); // (an enum element takes only a value of its own type)
            // (into slots a cycle can close through: the box's bytes stored as one linked struct store, AssignElement)
            if (counted && AssignElement(a, addr, Rt.AddressOf(value) + TypeInfo.BoxOffset(v))) return;
            if (counted) { Rt.RetainContents(value); DropElement(e, addr, size); }
            Mem.Copy(addr, Rt.AddressOf(value) + TypeInfo.BoxOffset(v), size);
        }

        /// <summary>SetBoxed's store of a null or of a Nullable's value (`info`, `t`: NullableInfo and the T of a value) into an element whose
        /// references a cycle can close through: the element's new bytes made in a buffer, then AssignElement. False: not such an array.</summary>
        static bool LinkedStore(Array a, int addr, int size, object? value, int info, int t)
        {
            byte* tmp = stackalloc byte[size];
            new Span<byte>(tmp, size).Clear();
            if (value != null)
            {
                Mem.Copy((int)tmp + (info >>> 16), Rt.AddressOf(value) + TypeInfo.BoxOffset(t), TypeInfo.Size(t));
                Mem.StoreU8((int)tmp + (info & 0xFFFF), 1);
            }
            return AssignElement(a, addr, (int)tmp);
        }

        /// <summary>Lets go of what a struct element holds: a box of its bytes, which releases its references when it dies.</summary>
        static void DropElement(int e, int addr, int size)
        {
            int off = TypeInfo.BoxOffset(e);
            int box = Rt.AllocObject(off + size, e);
            Mem.Copy(box + off, addr, size);
            _ = Rt.Take<object>(box);
        }

        static bool IsNullable(int id) => (TypeInfo.Flags2(id) & 4) != 0 && TypeInfo.Name(id) == "Nullable`1" && TypeInfo.Namespace(id) == "System";

        /// <summary>The object a QCall handle points at (a slot holding the reference).</summary>
        internal static T Handle<T>(ObjectHandleOnStack h) where T : class => Rt.Borrow<T>(Mem.LoadI32(Unsafe.As<ObjectHandleOnStack, int>(ref h)));
    }
}
