// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Runtime.CompilerServices;
using System.Threading;

namespace System.Collections.Generic
{
    public partial class EqualityComparer<T>
    {
        // il2native: set by the static constructor, which the compiler runs at compile time where it can (Preinit), so
        // the comparer is data of one exact type and its calls go straight to that type's methods (CoreCLR's intrinsic)
        public static EqualityComparer<T> Default { get; } = CreateComparer();

        // il2native: the comparer type is chosen when T is known (each instantiation is compiled on its own)
        private static EqualityComparer<T> CreateComparer()
        {
            if (typeof(T) == typeof(string))
                return (EqualityComparer<T>)(object)new StringEqualityComparer();
            if (Il2Native.Runtime.Generics.Implements<T>("System.IEquatable`1"))
                return (EqualityComparer<T>)Il2Native.Runtime.Generics.New<T>("System.Collections.Generic.GenericEqualityComparer`1");
            if (Il2Native.Runtime.Generics.IsNullable<T>())
                return (EqualityComparer<T>)Il2Native.Runtime.Generics.NewOfNullableArg<T>("System.Collections.Generic.NullableEqualityComparer`1");
            if (Il2Native.Runtime.Generics.IsEnum<T>())
                return (EqualityComparer<T>)Il2Native.Runtime.Generics.New<T>("System.Collections.Generic.EnumEqualityComparer`1");
            return new ObjectEqualityComparer<T>();
        }
    }

    public partial class EnumEqualityComparer<T>
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public override bool Equals(T x, T y) => JitHelpers.EnumEquals(x, y);
    }
}
