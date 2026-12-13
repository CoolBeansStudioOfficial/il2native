// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// il2native: Mono's internal calls are implemented over the compiler's type tables (Il2Native.Runtime.TypeInfo, by type id).

using System.Runtime.CompilerServices;

namespace System
{
    public partial class Object
    {
        [Intrinsic]
        public Type GetType() => GetType();

        // il2native: a copy of an object (the IL interpreter's copies of value-type values)
        internal static object CloneOf(object o) => o.MemberwiseClone();

                protected object MemberwiseClone()
        {
            // il2native: a new object of the same type with the same contents; the references it copies are counted
            int id = Il2Native.Runtime.Rt.TypeId(this);
            if (this is string) return this;
            // (a made type: its objects' header id is its template's; a made array copies its exact id too)
            if (Il2Native.Runtime.Rt.CanonOn() && Il2Native.Runtime.DynTypes.IsDynamic(id) && this is Array dynArr) return Il2Native.Runtime.Rt.Take<Array>(Il2Native.Runtime.DynTypes.CloneArray(dynArr));
            id = Il2Native.Runtime.Rt.CanonOn() ? Il2Native.Runtime.DynTypes.HeaderId(id) : id;
            if (this is Array arr)
            {

                int size = Il2Native.Runtime.Il2NativeArrays.ElementSize(arr);
                // (an array that is not a vector, a T[*] too, has its lengths, lower bounds and exact id before its elements: all copied)
                bool vector = Il2Native.Runtime.Il2NativeArrays.IsVector(arr);
                int from = Il2Native.Runtime.Rt.AddressOf(arr), header = Il2Native.Runtime.Il2NativeArrays.Data(arr) - from;
                int made = vector ? Il2Native.Runtime.Rt.AllocArray(arr.Length, size, id) : Il2Native.Runtime.Rt.AllocArrayWithHeader(arr.Length, size, id, header);
                if (!vector) Il2Native.Runtime.Mem.Copy(made + 16, from + 16, header - 16);
                var copy = Il2Native.Runtime.Rt.Take<Array>(made);
                Il2Native.Runtime.Il2NativeArrays.CopyElements(arr, 0, copy, 0, arr.Length, size);
                return copy;
            }
            int bytes = (Il2Native.Runtime.TypeInfo.Flags(id) & 1) != 0 ? Il2Native.Runtime.TypeInfo.BoxOffset(id) + Il2Native.Runtime.TypeInfo.Size(id) : Il2Native.Runtime.TypeInfo.Size(id);
            int o = Il2Native.Runtime.Rt.AllocObject(bytes, id);
            Il2Native.Runtime.TypeInfo.ImmortalIfMarked(o, id);
            // (threads: the fields are copied and counted with no store able to come in between)
            Il2Native.Runtime.Rt.BulkEnter();
            Il2Native.Runtime.Mem.Copy(o + 12, Il2Native.Runtime.Rt.AddressOf(this) + 12, bytes - 12);
            var r = Il2Native.Runtime.Rt.Take<object>(o);
            if ((Il2Native.Runtime.TypeInfo.Flags2(id) & 1) != 0) Il2Native.Runtime.Rt.RetainContents(r);
            Il2Native.Runtime.Rt.BulkExit();
            return r;
        }

    }
}
