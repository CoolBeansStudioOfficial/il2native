// IDynamicInterfaceCastable: what the compiler's interface tests and casts call when the object's type implements it and the test
// fails statically (DynamicCasts.cs). Ported from NativeAOT (MIT, dotnet/runtime src/coreclr/nativeaot/Runtime.Base/src/System/Runtime/
// TypeCast.cs, IsInstanceOfInterfaceViaIDynamicInterfaceCastable).
using System;
using System.Runtime.InteropServices;

namespace Il2Native.Runtime
{
    public static class DynamicCastable
    {
        /// <summary>Whether the object says it implements the interface (throwing: it may throw where it declines, as a cast would).</summary>
        public static bool IsImplemented(object obj, int interfaceId, bool throwing)
            => ((IDynamicInterfaceCastable)obj).IsInterfaceImplemented(TypeInfo.Type(interfaceId).TypeHandle, throwing);

        /// <summary>A store of val into the array arr (raw addresses, Rt.StoreCheck's) that the element type admits only if the object says
        /// it implements it: the check as it was first, then IsInterfaceImplemented(element, false) for an interface element type.</summary>
        public static bool StoreFits(int arr, int val)
        {
            int e = TypeInfo.ElementId(Mem.LoadI32(arr + 4));
            if (e < 0 || (TypeInfo.Flags(e) & 8) == 0) return false;
            if (Rt.ElementFits(e, Mem.LoadI32(val + 4))) return true;
            return ((IDynamicInterfaceCastable)Rt.Borrow<object>(val)).IsInterfaceImplemented(TypeInfo.Type(e).TypeHandle, false);
        }

        /// <summary>The implementation interface an object answers for an interface call it has no method for: GetInterfaceImplementation's
        /// answer, checked as NativeAOT does (src/coreclr/nativeaot/System.Private.CoreLib/src/System/Runtime/InteropServices/
        /// IDynamicInterfaceCastable.cs): an interface, marked [DynamicInterfaceCastableImplementation] (its id among `marked`), that
        /// implements the interface called. Its id; the caller finds the method.</summary>
        public static unsafe int GetImplementation(object obj, int interfaceId, int marked)
        {
            var castable = (IDynamicInterfaceCastable)obj;
            RuntimeTypeHandle handle = castable.GetInterfaceImplementation(TypeInfo.Type(interfaceId).TypeHandle);
            var implType = Type.GetTypeFromHandle(handle) as RuntimeType;
            if (implType == null) ThrowInvalidCast(obj, interfaceId);
            if (!implType!.IsInterface) throw new InvalidOperationException(System.SR.Format(System.SR.IDynamicInterfaceCastable_NotInterface, implType));
            int implId = implType.TypeId;
            bool isMarked = false;
            int n = Mem.LoadI32(marked);
            for (int i = 0; i < n; i++) if (Mem.LoadI32(marked + 4 + 4 * i) == implId) { isMarked = true; break; }
            if (!isMarked) throw new InvalidOperationException(System.SR.Format(System.SR.IDynamicInterfaceCastable_MissingImplementationAttribute, implType, nameof(DynamicInterfaceCastableImplementationAttribute)));
            if (!TypeInfo.IsAssignable(interfaceId, implId)) throw new InvalidOperationException(System.SR.Format(System.SR.IDynamicInterfaceCastable_DoesNotImplementRequested, implType, TypeInfo.Type(interfaceId)));
            return implId;
        }

        /// <summary>The implementation interface has no method for the call.</summary>
        public static void ThrowEntryPointNotFound() => throw new EntryPointNotFoundException();

        /// <summary>The cast that the object declined (as CoreCLR words it: "Invalid cast from 'X' to 'Y'.").</summary>
        public static void ThrowInvalidCast(object obj, int interfaceId)
            => throw new System.InvalidCastException(System.SR.Format(System.SR.InvalidCast_FromTo, obj.GetType(), TypeInfo.Type(interfaceId)));
    }
}
