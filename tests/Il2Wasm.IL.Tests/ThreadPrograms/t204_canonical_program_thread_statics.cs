// live: 0
// [ThreadStatic] fields of instances the program makes itself and made ones of shared canonical code: each thread has its own value of each instance's field (an int and a reference), a thread
// that never wrote one sees the default, and two instances do not share a field.
using System;
using System.Collections.Generic;
using System.Threading;

sealed class Slot<T> where T : class
{
    [ThreadStatic] static int t_count;
    [ThreadStatic] static string? t_name;
    public int Add(int n) { t_count += n; return t_count; }
    public string Name(string s) { var old = t_name ?? "none"; t_name = s + typeof(T).Name; return old; }
    [ThreadStatic] static Box? t_box;
    public void Keep(int v) { t_box = new Box { V = v }; }
    public void Clear() { t_box = null; }
    public int Count => t_count;
    public int Hit() { Cache<T>.t_s = (Cache<T>.t_s ?? "") + "x"; return ++Cache<T>.t_n + Cache<T>.t_s.Length; }
    public string Current => t_name ?? "none";
}
sealed class Box { public int V; }
static class Cache<T> where T : class { [ThreadStatic] public static int t_n; [ThreadStatic] public static string? t_s; }
sealed class Apple { }
sealed class Pear { }

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Apple), typeof(Pear) });
        Cache<Pear>.t_n = 5; Cache<Pear>.t_s = "ab"; Cache<Apple>.t_n = 1;
        var direct = new Slot<Apple>(); direct.Add(40); direct.Keep(7);
        var objs = new List<object>();
        foreach (var name in new[] { "Apple", "Pear" })
            objs.Add(Activator.CreateInstance(typeof(Slot<>).MakeGenericType(Type.GetType(name)!))!);
        var types = new[] { objs[0].GetType(), objs[1].GetType() };
        var add = new[] { types[0].GetMethod("Add")!, types[1].GetMethod("Add")! };
        var setName = new[] { types[0].GetMethod("Name")!, types[1].GetMethod("Name")! };
        var results = new string[4];
        var threads = new List<Thread>();
        for (int i = 0; i < 4; i++)
        {
            int k = i, which = i % 2;
            var t = new Thread(() => { try
            {
                int last = 0;
                for (int j = 0; j < 100 * (k + 1); j++) last = (int)add[which].Invoke(objs[which], new object[] { 1 })!;
                types[which].GetMethod("Keep")!.Invoke(objs[which], new object[] { k });
                var before = (string)setName[which].Invoke(objs[which], new object[] { "t" + k })!;
                var cur = (string)types[which].GetProperty("Current")!.GetValue(objs[which])!;
                var other = (int)types[1 - which].GetProperty("Count")!.GetValue(objs[1 - which])!;
                var hit = (int)types[which].GetMethod("Hit")!.Invoke(objs[which], null)!;
                results[k] = k + " " + last + " " + before + " " + cur + " other=" + other + " hit=" + hit; } catch (Exception e) { results[k] = k + " " + e.GetType().Name + ": " + (e.InnerException ?? e).Message; }
            });
            threads.Add(t);
            t.Start();
            t.Join();
        }
        types[0].GetMethod("Keep")!.Invoke(objs[0], new object[] { 99 });
        foreach (var r in results) Console.WriteLine(r);
        Console.WriteLine("main " + types[0].GetProperty("Count")!.GetValue(objs[0]) + " " + types[0].GetProperty("Current")!.GetValue(objs[0]));
        direct.Clear();
        types[0].GetMethod("Clear")!.Invoke(objs[0], null);
    }
}
