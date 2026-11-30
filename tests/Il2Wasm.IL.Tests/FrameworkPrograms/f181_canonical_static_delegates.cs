// A delegate over a static method of shared canonical code, made in each made instance's own context, and MethodInfo.Invoke(null) on it: each runs for the
// instance it was made for (NativeAOT's instantiating stub), however the calls are crossed and interleaved.
using System;
using System.Collections.Generic;

sealed class Counter<T> where T : class
{
    static int s_made = typeof(T).Name.Length * 100;
    public static int Next() => ++s_made;
    public Func<int> MakeNext() => Next;
    public int ViaLocal() { Func<int> f = Next; return f() + f(); }
}
sealed class Apple { }
sealed class Pear { }

static class Program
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
        var fs = new List<Func<int>>();
        for (int i = 0; i < 2; i++) fs.Add((Func<int>)types[i].GetMethod("MakeNext")!.Invoke(objs[i], null)!);
        Console.WriteLine(fs[0]() + " " + fs[1]() + " " + fs[1]() + " " + fs[0]() + " " + fs[0]() + " " + fs[1]());
        Console.WriteLine(types[0].GetMethod("Next")!.Invoke(null, null) + " " + types[1].GetMethod("Next")!.Invoke(null, null) + " " + types[0].GetMethod("Next")!.Invoke(null, null) + " " + types[1].GetMethod("Next")!.Invoke(null, null));
        Console.WriteLine(types[0].GetMethod("ViaLocal")!.Invoke(objs[0], null) + " " + types[1].GetMethod("ViaLocal")!.Invoke(objs[1], null));
        Console.WriteLine(fs[0]() + " " + fs[1]());
    }
}
