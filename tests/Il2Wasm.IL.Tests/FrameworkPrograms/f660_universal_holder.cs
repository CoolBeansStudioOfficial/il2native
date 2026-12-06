// Universal shared code (docs/design/SHIFT-4.md 2.2): Holder<T> made at run time over value types the program never instantiates it
// with (a struct with a counted reference, a primitive, an enum) runs one universal template's code; its fields lay out at run time
// (Boundary/DynLayout.cs), Box/Unbox and typeof(T) read the argument's descriptor, and reflection invokes its methods. A reference type
// argument stays on the __Canon template. The leak check covers the struct's counted string inside the made object.
using System;

public struct Point { public int X, Y; public string? Tag; public override string ToString() => $"({X},{Y},{Tag})"; }
public enum Color { Red, Green = 5 }
public sealed class Holder<T>
{
    public T Value = default!;
    public int Sets;
    public void Set(T v) { Value = v; Sets++; }
    public T Get() => Value;
    public object? Boxed() => Value;
    public override string ToString() => typeof(T).Name + ":" + Value + ":" + Sets;
}

static class Program
{
    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(Point), typeof(int), typeof(Color), typeof(string) });
        foreach (var name in new[] { "Point", "System.Int32", "Color", "System.String" })
        {
            var arg = Type.GetType(name)!;
            var t = typeof(Holder<>).MakeGenericType(arg);
            var o = Activator.CreateInstance(t)!;
            Console.WriteLine(o + " " + t.Name + " " + o.GetType().GenericTypeArguments[0].Name);
            object v = name switch { "Point" => new Point { X = 1, Y = 2, Tag = "p" + name.Length }, "System.Int32" => 42, "Color" => Color.Green, _ => "s" + name.Length };
            t.GetMethod("Set")!.Invoke(o, new[] { v });
            t.GetMethod("Set")!.Invoke(o, new[] { v });
            object? got = t.GetMethod("Get")!.Invoke(o, null);
            object? boxed = t.GetMethod("Boxed")!.Invoke(o, null);
            Console.WriteLine(o + " " + got + " " + (got?.GetType().Name) + " " + Equals(got, v) + " " + Equals(boxed, got));
            Console.WriteLine(t.GetField("Value")!.GetValue(o) + " " + t.GetField("Sets")!.GetValue(o));
        }
    }
}
