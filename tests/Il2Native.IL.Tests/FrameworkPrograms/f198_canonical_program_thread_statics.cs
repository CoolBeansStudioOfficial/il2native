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
    public int Hit2() => ++Cache<T>.s_n;
    public string Same() => (typeof(Cache<T>) == typeof(Cache<Pear>)) + " " + (typeof(Cache<T>) != typeof(Cache<Apple>)) + " " + typeof(T).IsSealed + " " + typeof(T).IsInterface + " " + typeof(T).IsValueType + " " + (typeof(T) == typeof(Pear));
    public int Hit() { Cache<T>.t_s = (Cache<T>.t_s ?? "") + "x"; return ++Cache<T>.t_n + Cache<T>.t_s.Length; }
    public string Current => t_name ?? "none";
}
static class Cache<T> where T : class { [ThreadStatic] public static int t_n; [ThreadStatic] public static string? t_s; public static int s_n; }
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        Cache<Pear>.s_n = 50; Cache<Pear>.t_n = 5; Cache<Pear>.t_s = "ab"; Cache<Apple>.t_n = 1;
        var direct = new Slot<Apple>(); Console.WriteLine(direct.Add(40) + " " + direct.Name("d") + " " + direct.Current);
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
            Console.WriteLine(p.GetType().GetMethod("Same")!.Invoke(p, null));
            Console.WriteLine(p.GetType().GetMethod("Hit2")!.Invoke(p, null));
            Console.WriteLine(p.GetType().GetMethod("Hit")!.Invoke(p, null) + " " + p.GetType().GetMethod("Hit")!.Invoke(p, null) + " " + a.GetType().GetMethod("Hit")!.Invoke(a, null));
            Console.WriteLine(a.GetType().GetProperty("Current")!.GetValue(a));
        }
        catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + (e.InnerException ?? e).Message); }
    }
}
