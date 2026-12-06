using System;
using System.Collections.Generic;
public struct Point { public int X, Y; public string? Tag; public override string ToString() => $"({X},{Y},{Tag})"; }
public sealed class Cell<T> { public T Value = default!; public List<T> Items = new(); public void Add(T v) { Value = v; Items.Add(v); } public override string ToString() => typeof(T).Name + ":" + Value + ":" + Items.Count; }
static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point), typeof(int) });
        foreach (var name in new[] { "Point", "System.Int32", "System.Guid" })
        {
            try
            {
                var arg = Type.GetType(name)!;
                var t = typeof(Cell<>).MakeGenericType(arg);
                var o = Activator.CreateInstance(t)!;
                t.GetMethod("Add")!.Invoke(o, new[] { Activator.CreateInstance(arg)! });
                Console.WriteLine(o + " " + t.Name);
            }
            catch (Exception e) { Console.WriteLine(name + " -> " + e.GetType().Name + ": " + e.Message); }
        }
    }
}
