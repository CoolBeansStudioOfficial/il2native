// Static constructors that leave typeof constants (IL2NATIVE_NO_PREINIT_TYPEOF): `static readonly Type s_t = typeof(X)`
// and a Type[] of typeofs are preinitialized, the static holding typeof(X)'s preallocated object. The identity, hash, name and a
// virtual call answer as .NET's, for a class, a generic instance X<int> and the array's elements.
// IL2NATIVE_PREINIT_TYPEOF_BREAK=1 (the static left holding another type's object) answers string's identity and name.
using System;

public sealed class X { }
public sealed class G<T> { }
public struct S { }

static class Holder
{
    public static readonly Type s_t = typeof(X);
    public static readonly Type s_g = typeof(G<int>);
    public static readonly Type[] s_all = { typeof(X), typeof(S), typeof(G<int>), typeof(string) };
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static void Main()
    {
        Console.WriteLine("same " + ReferenceEquals(Holder.s_t, typeof(X)) + " " + ReferenceEquals(Holder.s_t, new X().GetType()) + " " + ReferenceEquals(Holder.s_t, Type.GetType(Name("X"))));
        Console.WriteLine("hash " + (Holder.s_t.GetHashCode() == typeof(X).GetHashCode()) + " name " + Holder.s_t.Name + " " + Holder.s_t.ToString() + " " + Holder.s_t.IsClass);
        Console.WriteLine("generic " + ReferenceEquals(Holder.s_g, typeof(G<int>)) + " " + Holder.s_g.Name + " " + Holder.s_g.GetGenericArguments()[0].Name);
        foreach (var t in Holder.s_all) Console.Write(t.Name + ":" + t.IsValueType + " ");
        Console.WriteLine(ReferenceEquals(Holder.s_all[1], typeof(S)));
    }
}
