// Reflection on the statics of made instances (GetField/SetValue use the instance's own block of statics, made and initialized as the first access would), and the
// observable identity of delegates over their static methods (Target is null, equal for one instance, unequal for two).
using System;
using System.Collections.Generic;

sealed class Counter<T> where T : class
{
    public static int s_made = typeof(T).Name.Length * 100;
    public static string s_name = typeof(T).Name + "!";
    public static int Next() => ++s_made;
    public Func<int> MakeNext() => Next;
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
        Console.WriteLine(types[0].GetField("s_made")!.GetValue(null) + " " + types[1].GetField("s_made")!.GetValue(null) + " " + types[0].GetField("s_name")!.GetValue(null) + " " + types[1].GetField("s_name")!.GetValue(null));
        types[1].GetField("s_made")!.SetValue(null, 70);
        types[0].GetField("s_name")!.SetValue(null, "changed");
        Console.WriteLine(types[0].GetMethod("Next")!.Invoke(null, null) + " " + types[1].GetMethod("Next")!.Invoke(null, null));
        Console.WriteLine(types[0].GetField("s_made")!.GetValue(null) + " " + types[1].GetField("s_made")!.GetValue(null) + " " + types[0].GetField("s_name")!.GetValue(null) + " " + types[1].GetField("s_name")!.GetValue(null));
        var make = new[] { types[0].GetMethod("MakeNext")!, types[1].GetMethod("MakeNext")! };
        var a1 = (Func<int>)make[0].Invoke(objs[0], null)!;
        var a2 = (Func<int>)make[0].Invoke(objs[0], null)!;
        var b1 = (Func<int>)make[1].Invoke(objs[1], null)!;
        Console.WriteLine((a1.Target == null) + " " + (b1.Target == null) + " " + a1.Equals(a2) + " " + a1.Equals(b1) + " " + (a1 == a2) + " " + (a1 == b1) + " " + (a1.GetHashCode() == a2.GetHashCode()) + " " + (a1.Method.Name));
        Console.WriteLine(a1() + " " + b1() + " " + a2());
    }
}
