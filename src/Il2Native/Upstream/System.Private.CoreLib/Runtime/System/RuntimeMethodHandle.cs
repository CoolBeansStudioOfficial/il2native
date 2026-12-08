// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// il2native: Mono's internal calls are implemented over il2native's runtime; those it has no equivalent for yet throw
// NotSupportedException, and those the sandbox lacks are build errors (MissingCapability).

using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text;

namespace System
{
    public struct RuntimeMethodHandle : IEquatable<RuntimeMethodHandle>, ISerializable
    {
        private readonly IntPtr value;

        internal RuntimeMethodHandle(IntPtr v)
        {
            value = v;
        }

        public IntPtr Value => value;

        [Obsolete(Obsoletions.LegacyFormatterImplMessage, DiagnosticId = Obsoletions.LegacyFormatterImplDiagId, UrlFormat = Obsoletions.SharedUrlFormat)]
        [EditorBrowsable(EditorBrowsableState.Never)]
        public void GetObjectData(SerializationInfo info, StreamingContext context)
        {
            throw new PlatformNotSupportedException();
        }

                private static IntPtr GetFunctionPointer(IntPtr m) => Il2Native.Runtime.TypeInfo.MethodPointer((int)m) is var p && p != 0 ? (IntPtr)(p - 1) : throw Il2Native.Runtime.TypeInfo.NotYet("a function pointer to this method (a method of a made generic instance, a shared generic method or an abstract one)");

        public IntPtr GetFunctionPointer()
        {
            return GetFunctionPointer(value);
        }

                private static IntPtr GetNativeCode(IntPtr m) => GetFunctionPointer(m);

        internal static IntPtr GetNativeCodeInternal(IntPtr methodHandleValue)
        {
            return GetNativeCode(methodHandleValue);
        }

        public override bool Equals(object? obj)
        {
            if (obj == null || GetType() != obj.GetType())
                return false;

            return value == ((RuntimeMethodHandle)obj).Value;
        }

        public bool Equals(RuntimeMethodHandle handle)
        {
            return value == handle.Value;
        }

        public override int GetHashCode()
        {
            return value.GetHashCode();
        }

        public static RuntimeMethodHandle FromIntPtr(IntPtr value) => new RuntimeMethodHandle(value);

        public static IntPtr ToIntPtr(RuntimeMethodHandle value) => value.Value;

        public static bool operator ==(RuntimeMethodHandle left, RuntimeMethodHandle right)
        {
            return left.Equals(right);
        }

        public static bool operator !=(RuntimeMethodHandle left, RuntimeMethodHandle right)
        {
            return !left.Equals(right);
        }

        internal static string ConstructInstantiation(RuntimeMethodInfo method)
        {
            var sb = new StringBuilder();
            Type[]? gen_params = method.GetGenericArguments();
            sb.Append('[');
            for (int j = 0; j < gen_params.Length; j++)
            {
                if (j > 0)
                    sb.Append(',');
                sb.Append(gen_params[j].Name);
            }
            sb.Append(']');
            return sb.ToString();
        }

        internal bool IsNullHandle()
        {
            return value == IntPtr.Zero;
        }

                private static void ReboxFromNullable(object? src, ObjectHandleOnStack res) => Il2Native.Runtime.TypeInfo.Set(res, src); // (a boxed Nullable<T> is a boxed T or null here, as in IL)

                private static void ReboxToNullable(object? src, QCallTypeHandle destNullableType, ObjectHandleOnStack res) => Il2Native.Runtime.TypeInfo.Set(res, src);

        internal static object ReboxFromNullable(object? src)
        {
            object? res = null;
            ReboxFromNullable(src, ObjectHandleOnStack.Create(ref res));
            return res!;
        }

        internal static object ReboxToNullable(object? src, RuntimeType destNullableType)
        {
            object? res = null;
            ReboxToNullable(src, new QCallTypeHandle(ref destNullableType), ObjectHandleOnStack.Create(ref res));
            return res!;
        }
    }
}
