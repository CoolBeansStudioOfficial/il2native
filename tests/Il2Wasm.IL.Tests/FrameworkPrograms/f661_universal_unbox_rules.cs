// Universal shared code (docs/design/SHIFT-4.md 2.2): unbox.any and isinst to T, and box of T, in a universal template made over a struct, int and
// an enum. .NET's rules and messages: null to a value type is NullReferenceException, the box's type or an enum and its underlying
// primitive unbox (int and long do not), anything else is InvalidCastException naming both types.
using System;
public struct Point { public int X, Y; public string? Tag; public override string ToString() => $"({X},{Y},{Tag})"; }
public enum Color { Red, Green = 5 }
public sealed class Conv<T>
{
    public T Value = default!;
    public string Take(object? o)
    {
        try { Value = (T)o!; return "ok " + Value; }
        catch (Exception e) { return e.GetType().Name + ": " + e.Message; }
    }
    public bool Is(object? o) => o is T;
    public object? Back() => Value;
    public string Size() => System.Runtime.CompilerServices.Unsafe.SizeOf<T>().ToString();
}
static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point), typeof(int), typeof(Color), typeof(long) });
        foreach (var name in new[] { "Point", "System.Int32", "Color" })
        {
            var t = typeof(Conv<>).MakeGenericType(Type.GetType(name)!);
            var o = Activator.CreateInstance(t)!;
            var take = t.GetMethod("Take")!; var isT = t.GetMethod("Is")!;
            foreach (var v in new object?[] { null, 3, 3L, Color.Green, new Point { X = 4, Tag = "q" }, "s" })
                Console.WriteLine(name + " " + (v?.GetType().Name ?? "null") + " -> " + take.Invoke(o, new[] { v }) + " is=" + isT.Invoke(o, new[] { v }));
            var back = t.GetMethod("Back")!.Invoke(o, null);
            Console.WriteLine("back " + back + " " + back?.GetType().Name);
        }
    }
}
