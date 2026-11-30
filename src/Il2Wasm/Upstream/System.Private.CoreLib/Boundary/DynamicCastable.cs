// IDynamicInterfaceCastable: what the compiler's interface tests and casts call when the object's type implements it and the test
// fails statically (DynamicCasts.cs). Ported from NativeAOT (MIT, dotnet/runtime src/coreclr/nativeaot/Runtime.Base/src/System/Runtime/
// TypeCast.cs, IsInstanceOfInterfaceViaIDynamicInterfaceCastable).
using System.Runtime.InteropServices;

namespace Il2Wasm.Runtime
{
    public static class DynamicCastable
    {
        /// <summary>Whether the object says it implements the interface (throwing: it may throw where it declines, as a cast would).</summary>
        public static bool IsImplemented(object obj, int interfaceId, bool throwing)
            => ((IDynamicInterfaceCastable)obj).IsInterfaceImplemented(TypeInfo.Type(interfaceId).TypeHandle, throwing);

        /// <summary>The cast that the object declined (as CoreCLR words it: "Invalid cast from 'X' to 'Y'.").</summary>
        public static void ThrowInvalidCast(object obj, int interfaceId)
            => throw new System.InvalidCastException(System.SR.Format(System.SR.InvalidCast_FromTo, obj.GetType(), TypeInfo.Type(interfaceId)));
    }
}
