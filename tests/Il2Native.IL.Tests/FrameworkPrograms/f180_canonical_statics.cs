// The statics of shared canonical code: each made instance has statics of its own (a static field, its initializer and a static constructor
// that look at the type argument, static methods called from instance code), as NativeAOT's generic dictionaries give each instantiation a static base.
using System;

sealed class Counter<T> where T : class
{
    static int s_made = Seed();
    static string s_name;
    static Counter() { s_name = typeof(T).Name + "!"; }
    static int Seed() => typeof(T).Name.Length;
    public static int Next() => ++s_made;
    public int Bump() => Next() * 10;
    public string Who() => s_name + s_made;
}
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var apple = Activator.CreateInstance(typeof(Counter<>).MakeGenericType(Type.GetType("Apple")!))!;
        var pear = Activator.CreateInstance(typeof(Counter<>).MakeGenericType(Type.GetType("Pear")!))!;
        foreach (var c in new[] { apple, pear, apple })
        {
            var t = c.GetType();
            Console.WriteLine(t.GetMethod("Bump")!.Invoke(c, null) + " " + t.GetMethod("Who")!.Invoke(c, null));
        }
    }
}
