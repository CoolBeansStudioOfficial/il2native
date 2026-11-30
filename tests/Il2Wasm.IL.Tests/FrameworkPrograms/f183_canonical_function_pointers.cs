// Function pointers to a static method of a made instance (NativeAOT's fat function pointers): `&Next` made in each instance's context, called crosswise and
// interleaved by calli, equal for one instance and unequal for two.
using System;
using System.Collections.Generic;

unsafe sealed class Counter<T> where T : class
{
    static int s_made = typeof(T).Name.Length * 100;
    public static int Next() => ++s_made;
    public IntPtr Pointer() => (IntPtr)(delegate*<int>)&Next;
    public int Via() { delegate*<int> p = &Next; return p() + p(); }
}
sealed class Apple { }
sealed class Pear { }

static unsafe class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var types = new List<Type>();
        var objs = new List<object>();
        foreach (var name in new[] { "Apple", "Pear" })
        {
            var t = typeof(Counter<>).MakeGenericType(Type.GetType(name)!);
            types.Add(t);
            objs.Add(Activator.CreateInstance(t)!);
        }
        var p0 = (IntPtr)types[0].GetMethod("Pointer")!.Invoke(objs[0], null)!;
        var p1 = (IntPtr)types[1].GetMethod("Pointer")!.Invoke(objs[1], null)!;
        var p0b = (IntPtr)types[0].GetMethod("Pointer")!.Invoke(objs[0], null)!;
        var f0 = (delegate*<int>)p0;
        var f1 = (delegate*<int>)p1;
        Console.WriteLine(f0() + " " + f1() + " " + f1() + " " + f0() + " " + f0() + " " + f1());
        Console.WriteLine((p0 == p0b) + " " + (p0 == p1) + " " + (p0 != IntPtr.Zero));
        Console.WriteLine(types[0].GetMethod("Via")!.Invoke(objs[0], null) + " " + types[1].GetMethod("Via")!.Invoke(objs[1], null));
        Console.WriteLine(f0() + " " + f1());
    }
}
