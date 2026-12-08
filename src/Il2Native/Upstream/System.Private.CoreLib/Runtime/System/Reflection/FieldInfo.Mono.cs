// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// il2native: Mono's internal calls are implemented over il2native's runtime; those it has no equivalent for yet throw
// NotSupportedException, and those the sandbox lacks are build errors (MissingCapability).

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System.Reflection
{
    public partial class FieldInfo
    {
                private static FieldInfo internal_from_handle_type(IntPtr field_handle, IntPtr type_handle)
        {
            // (the handle is the field's record entry, which the compiler keeps for each field the code takes the handle of)
            int entry = (int)field_handle;
            if (type_handle != IntPtr.Zero && Il2Native.Runtime.TypeInfo.Type((int)type_handle) is { } rt && Il2Native.Runtime.Meta.TypeAt(Il2Native.Runtime.Meta.I(entry, 4)) is var declared && rt != declared)
            {
                // (CoreCLR's RuntimeType.GetFieldInfo: the type handle must be the field's declaring type, or an instance of the same
                // generic type with the same shared (canonical) form: a type derived from it is refused too)
                if (!SameCanonical(rt, declared)) throw new ArgumentException(SR.Format(SR.Argument_ResolveFieldHandle, rt, declared));
                return new System.Reflection.RuntimeFieldInfo(entry, rt);
            }
            return Il2Native.Runtime.Meta.FieldFromEntry(entry);
        }

        /// <summary>Two instances of one generic type whose arguments are equal or both reference types (one canonical form).</summary>
        static bool SameCanonical(Type a, Type b)
        {
            if (!a.IsGenericType || !b.IsGenericType || a.IsGenericTypeDefinition || b.IsGenericTypeDefinition || a.GetGenericTypeDefinition() != b.GetGenericTypeDefinition()) return false;
            Type[] x = a.GetGenericArguments(), y = b.GetGenericArguments();
            for (int i = 0; i < x.Length; i++)
                if (x[i] != y[i] && (x[i].IsValueType || y[i].IsValueType || x[i].IsPointer || y[i].IsPointer)) return false;
            return true;
        }

        public static FieldInfo GetFieldFromHandle(RuntimeFieldHandle handle)
        {
            if (handle.IsNullHandle())
                throw new ArgumentException(SR.Argument_InvalidHandle);
            FieldInfo f = internal_from_handle_type(handle.Value, IntPtr.Zero);
            Type? declaringType = f.DeclaringType;
            if (declaringType != null && declaringType.IsGenericType)
                throw new ArgumentException(SR.Format(SR.Argument_FieldDeclaringTypeGeneric, f.Name, declaringType.GetGenericTypeDefinition()));
            return f;
        }

        public static FieldInfo GetFieldFromHandle(RuntimeFieldHandle handle, RuntimeTypeHandle declaringType)
        {
            if (handle.IsNullHandle())
                throw new ArgumentException(SR.Argument_InvalidHandle);
            FieldInfo fi = internal_from_handle_type(handle.Value, declaringType.Value);
            if (fi == null)
                throw new ArgumentException(SR.Argument_FieldPropertyEventAndTypeHandleIncompatibility);
            return fi;
        }

        internal virtual int GetFieldOffset()
        {
            throw NotImplemented.ByDesign;
        }

                private MarshalAsAttribute get_marshal_info() => null!; // (the compiler keeps no MarshalAs of a field)

        internal object[]? GetPseudoCustomAttributes()
        {
            int count = 0;

#pragma warning disable SYSLIB0050 // FieldInfo.IsNotSerialized is obsolete
            if (IsNotSerialized)
                count++;
#pragma warning restore SYSLIB0050

            if (DeclaringType!.IsExplicitLayout)
                count++;

            MarshalAsAttribute marshalAs = get_marshal_info();
            if (marshalAs != null)
                count++;

            if (count == 0)
                return null;
            object[] attrs = new object[count];
            count = 0;

#pragma warning disable SYSLIB0050 // FieldInfo.IsNotSerialized is obsolete
            if (IsNotSerialized)
                attrs[count++] = new NonSerializedAttribute();
#pragma warning restore SYSLIB0050
            if (DeclaringType.IsExplicitLayout)
                attrs[count++] = new FieldOffsetAttribute(GetFieldOffset());
            if (marshalAs != null)
                attrs[count++] = marshalAs;

            return attrs;
        }

        internal CustomAttributeData[]? GetPseudoCustomAttributesData()
        {
            int count = 0;

#pragma warning disable SYSLIB0050 // FieldInfo.IsNotSerialized is obsolete
            if (IsNotSerialized)
                count++;
#pragma warning restore SYSLIB0050

            if (DeclaringType!.IsExplicitLayout)
                count++;

            MarshalAsAttribute marshalAs = get_marshal_info();
            if (marshalAs != null)
                count++;

            if (count == 0)
                return null;
            CustomAttributeData[] attrsData = new CustomAttributeData[count];
            count = 0;

#pragma warning disable SYSLIB0050 // FieldInfo.IsNotSerialized is obsolete
            if (IsNotSerialized)
                attrsData[count++] = new RuntimeCustomAttributeData((typeof(NonSerializedAttribute)).GetConstructor(Type.EmptyTypes)!);
#pragma warning restore SYSLIB0050
            if (DeclaringType.IsExplicitLayout)
            {
                var ctorArgs = new CustomAttributeTypedArgument[] { new CustomAttributeTypedArgument(typeof(int), GetFieldOffset()) };
                attrsData[count++] = new RuntimeCustomAttributeData(
                    (typeof(FieldOffsetAttribute)).GetConstructor(new[] { typeof(int) })!,
                    ctorArgs,
                    Array.Empty<CustomAttributeNamedArgument>());
            }

            if (marshalAs != null)
            {
                var ctorArgs = new CustomAttributeTypedArgument[] { new CustomAttributeTypedArgument(typeof(UnmanagedType), marshalAs.Value) };
                attrsData[count++] = new RuntimeCustomAttributeData(
                    (typeof(MarshalAsAttribute)).GetConstructor(new[] { typeof(UnmanagedType) })!,
                    ctorArgs,
                    Array.Empty<CustomAttributeNamedArgument>());//FIXME Get named params
            }

            return attrsData;
        }
    }
}
