// Type.MakeGenericType over Type values the flow follows (a constant definition, arguments that are typeof constants, one chosen at
// run time, one passed in as an argument) and over an argument it cannot follow (docs/design/SHIFT-6.md 6.5): the made types exist,
// Activator makes them and their members work. As .NET.
using System;
using System.Collections.Generic;

class Box<T>
{
    public T? Value;
    public override string ToString() => "Box<" + typeof(T).Name + "> " + (Value == null ? "empty" : Value.ToString());
}
class Pair<A, B> { public override string ToString() => "Pair<" + typeof(A).Name + "," + typeof(B).Name + ">"; }

static class Maker
{
    public static Type Of(Type def, Type arg) => def.MakeGenericType(arg);
}

static class Program
{
    static void Main(string[] args)
    {
        var t = typeof(Box<>).MakeGenericType(typeof(int));
        Console.WriteLine("made: " + t.Name + " " + t.GetGenericArguments()[0].Name + " " + Activator.CreateInstance(t));
        Type arg = args.Length > 0 ? typeof(string) : typeof(long);
        Console.WriteLine("chosen: " + Activator.CreateInstance(typeof(Box<>).MakeGenericType(arg)));
        Console.WriteLine("pair: " + Activator.CreateInstance(typeof(Pair<,>).MakeGenericType(typeof(byte), typeof(char))));
        Console.WriteLine("flowing: " + Activator.CreateInstance(Maker.Of(typeof(Box<>), typeof(double))));
        // (an argument the flow cannot follow: an element of a list; the instance exists because the program made it above)
        var known = new List<Type> { typeof(int) };
        var again = typeof(Box<>).MakeGenericType(known[0]);
        Console.WriteLine("unfollowed: " + (again == t) + " " + Activator.CreateInstance(again));
    }
}
