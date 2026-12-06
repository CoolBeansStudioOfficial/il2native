// A universal T holding a reference with a finalizer (design-lead-4, 00:21): __UniversalCanon is an empty struct to the type system, so a
// type test or a destroy must never take it for "no references". A made Cell<S> (S holds a Res, whose finalizer writes) is filled from a
// box, its value boxed back and cast through object (`o is T`, `(T)o` in the shared body), then dropped: the finalizer runs once, when the
// last reference goes (in .NET at the collection the program asks for, before "after"). Also `o is T` over a boxed enum and int, and a
// made instance over a reference type (shared __Canon code).
using System;
using System.Runtime.CompilerServices;

public sealed class Res { public int Id; ~Res() { Console.WriteLine("finalized " + Id); } }
public struct S { public Res? R; public int N; }
public enum Color { Red, Green, Blue }
public interface ICell { void SetFrom(object o); object Boxed(); bool Is(object? o); object CastBack(object o); }
public sealed class Cell<T> : ICell
{
    public T Value = default!;
    public void SetFrom(object o) { Value = (T)o; }
    public object Boxed() => Value!;
    public bool Is(object? o) => o is T;
    public object CastBack(object o) { T t = (T)o; return t!; }
}

static class Program
{
    static string Name(string s) => new string(s.ToCharArray());
    static ICell Make(string arg) => (ICell)Activator.CreateInstance(typeof(Cell<>).MakeGenericType(Type.GetType(Name(arg))!))!;

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void Use()
    {
        var c = Make("S");
        c.SetFrom(new S { R = new Res { Id = 1 }, N = 7 });
        object o = c.Boxed();
        Console.WriteLine(c.Is(o) + " " + c.Is(Name("s")) + " " + c.Is(null) + " " + ((S)c.CastBack(o)).N + " " + ((S)o).R!.Id);
        try { c.CastBack(5); } catch (InvalidCastException) { Console.WriteLine("InvalidCastException"); }
    }

    static void Main()
    {
        GC.KeepAlive(new Type[] { typeof(S), typeof(Color), typeof(string) });
        Use();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        Console.WriteLine("after");
        var e = Make("Color");
        e.SetFrom(Color.Blue);
        Console.WriteLine(e.Is(Color.Green) + " " + e.Is(2) + " " + e.Boxed() + " " + e.CastBack(Color.Red));
        var r = Make("System.String");
        r.SetFrom(Name("text"));
        Console.WriteLine(r.Is("x") + " " + r.Is(3) + " " + r.Is(null) + " " + r.Boxed());
    }
}
