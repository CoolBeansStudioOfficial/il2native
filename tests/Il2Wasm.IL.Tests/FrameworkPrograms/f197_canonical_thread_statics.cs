// [ThreadStatic] fields of made instances of shared canonical code (one thread; the threads are in t202): each instance has its own, an int and a reference,
// the default before a write.
using System;

sealed class Slot<T> where T : class
{
    [ThreadStatic] static int t_count;
    [ThreadStatic] static string? t_name;
    public int Add(int n) { t_count += n; return t_count; }
    public string Name(string s) { var old = t_name ?? "none"; t_name = s + typeof(T).Name; return old; }
    public int Count => t_count;
    public string Current => t_name ?? "none";
}
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        var made = new System.Collections.Generic.List<object>();
        foreach (var n in new[] { "Apple", "Pear" }) made.Add(Activator.CreateInstance(typeof(Slot<>).MakeGenericType(Type.GetType(n)!))!);
        var a = made[0];
        var p = made[1];
        try
        {
            Console.WriteLine(a.GetType().GetProperty("Count")!.GetValue(a));
            Console.WriteLine(a.GetType().GetMethod("Add")!.Invoke(a, new object[] { 5 }));
            Console.WriteLine(a.GetType().GetMethod("Add")!.Invoke(a, new object[] { 2 }));
            Console.WriteLine(p.GetType().GetProperty("Count")!.GetValue(p));
            Console.WriteLine(a.GetType().GetMethod("Name")!.Invoke(a, new object[] { "x" }));
            Console.WriteLine(a.GetType().GetMethod("Name")!.Invoke(a, new object[] { "y" }));
            Console.WriteLine(p.GetType().GetProperty("Current")!.GetValue(p));
            Console.WriteLine(a.GetType().GetProperty("Current")!.GetValue(a));
        }
        catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + (e.InnerException ?? e).Message); }
    }
}
