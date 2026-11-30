// Delegates and function pointers to a static generic method over a made instance's type argument (the instantiating stub and the fat pointer, with the
// instantiation's record as the context): made in each instance's context, called crosswise, equal for one instance and unequal for two.
using System;
using System.Collections.Generic;

static class Util
{
    public static string NameOf<U>() where U : class => typeof(U).Name;
}
unsafe sealed class Maker<T> where T : class
{
    public Func<string> Delegate() => Util.NameOf<T>;
    public IntPtr Pointer() => (IntPtr)(delegate*<string>)&Util.NameOf<T>;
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
            var t = typeof(Maker<>).MakeGenericType(Type.GetType(name)!);
            types.Add(t);
            objs.Add(Activator.CreateInstance(t)!);
        }
        var d0 = (Func<string>)types[0].GetMethod("Delegate")!.Invoke(objs[0], null)!;
        var d0b = (Func<string>)types[0].GetMethod("Delegate")!.Invoke(objs[0], null)!;
        var d1 = (Func<string>)types[1].GetMethod("Delegate")!.Invoke(objs[1], null)!;
        Console.WriteLine(d0() + " " + d1() + " " + d1() + " " + d0());
        Console.WriteLine((d0.Target == null) + " " + d0.Equals(d0b) + " " + d0.Equals(d1) + " " + (d0.GetHashCode() == d0b.GetHashCode()));
        var p0 = (IntPtr)types[0].GetMethod("Pointer")!.Invoke(objs[0], null)!;
        var p1 = (IntPtr)types[1].GetMethod("Pointer")!.Invoke(objs[1], null)!;
        var p0b = (IntPtr)types[0].GetMethod("Pointer")!.Invoke(objs[0], null)!;
        var f0 = (delegate*<string>)p0;
        var f1 = (delegate*<string>)p1;
        Console.WriteLine(f0() + " " + f1() + " " + f1() + " " + f0() + " " + (p0 == p0b) + " " + (p0 == p1));
    }
}
