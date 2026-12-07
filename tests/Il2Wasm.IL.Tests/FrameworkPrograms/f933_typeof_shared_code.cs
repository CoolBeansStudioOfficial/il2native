// E4b: typeof of a type argument in shared code stays a call of Type.FromId (Lower/CanonicalLookups.cs: the id is known at run time
// only), and must give the same object as typeof of the type in the program's own code, which is preallocated data.
// typeof-no-call: Program.Main
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

class Item { }
class Other { }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type Of<T>() => typeof(T);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type ListOf<T>() => typeof(List<T>);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static Type ArrayOf<T>() => typeof(T[]);
    [MethodImpl(MethodImplOptions.NoInlining)]
    static bool Is<T>(object o) => o.GetType() == typeof(T);

    sealed class Box<T> { public Type Arg => typeof(T); public Type Self => GetType(); }

    static void Main()
    {
        Console.WriteLine("ref arg: " + ReferenceEquals(Of<Item>(), typeof(Item)) + " " + ReferenceEquals(Of<string>(), typeof(string)) + " " + ReferenceEquals(Of<Other>(), typeof(Item)));
        Console.WriteLine("value arg: " + ReferenceEquals(Of<int>(), typeof(int)) + " " + ReferenceEquals(Of<long>(), typeof(long)));
        Console.WriteLine("list: " + ReferenceEquals(ListOf<Item>(), typeof(List<Item>)) + " " + ReferenceEquals(ListOf<int>(), typeof(List<int>)));
        Console.WriteLine("array: " + ReferenceEquals(ArrayOf<Item>(), typeof(Item[])) + " " + ReferenceEquals(ArrayOf<string>(), typeof(string[])));
        Console.WriteLine("is: " + Is<Item>(new Item()) + " " + Is<Item>(new Other()) + " " + Is<int>(3));
        var b = new Box<Item>();
        Console.WriteLine("box: " + ReferenceEquals(b.Arg, typeof(Item)) + " " + ReferenceEquals(b.Self, typeof(Box<Item>)) + " " + ReferenceEquals(new Box<int>().Arg, typeof(int)));
    }
}
