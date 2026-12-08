// MethodHandle.GetFunctionPointer (Lower/MethodPointers.cs): a reflected method reached only through its handle's function pointer
// and a calli (no MethodInfo.Invoke anywhere), static and instance, a value type's method (a managed `this`), a string-returning one
// (references through the pointer), the same pointer twice, and a
// generic method's instance. (The pointer's value is not compared: CoreCLR gives a new stub per lookup.)
using System;
using System.Reflection;

public sealed class Counter
{
    public int Step, Total;
    public int Add(int x) => Total += x * Step;
}

public struct Pt
{
    public int X, Y;
    public int Sum() => X + Y;
}

public static class Target
{
    public static int Twice(int x) => x * 2;
    public static string Greet(string s) => "hi " + s;
    public static T Echo<T>(T x) => x;
}

static unsafe class Program
{
    static string Name(string s) => new string(s.ToCharArray());

    static void Main()
    {
        var t = typeof(Target);
        var twice = (delegate*<int, int>)t.GetMethod(Name("Twice"))!.MethodHandle.GetFunctionPointer();
        Console.WriteLine("static " + twice(21) + " " + twice(5));
        var greet = (delegate*<string, string>)t.GetMethod(Name("Greet"))!.MethodHandle.GetFunctionPointer();
        Console.WriteLine("string " + greet("there"));
        var add = (delegate*<Counter, int, int>)typeof(Counter).GetMethod(Name("Add"))!.MethodHandle.GetFunctionPointer();
        var c = new Counter { Step = 3 };
        Console.WriteLine("instance " + add(c, 4) + " " + add(c, 4) + " " + c.Total);
        var sum = (delegate*<ref Pt, int>)typeof(Pt).GetMethod(Name("Sum"))!.MethodHandle.GetFunctionPointer();
        var p = new Pt { X = 2, Y = 40 };
        Console.WriteLine("struct " + sum(ref p));
        var echo = (delegate*<int, int>)t.GetMethod(Name("Echo"))!.MakeGenericMethod(typeof(int)).MethodHandle.GetFunctionPointer();
        Console.WriteLine("generic " + echo(7));
    }
}
