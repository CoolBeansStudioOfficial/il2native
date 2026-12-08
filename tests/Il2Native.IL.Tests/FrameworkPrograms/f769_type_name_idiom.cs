// o.GetType().ToString() without the Type object (Lower/TypeNameIdiom.cs: TypeInfo.ObjectTypeName, the name of the object's
// exact type id): the names .NET gives, for a class, a nested class, a generic instance, an array, a boxed enum, a boxed
// nullable, a delegate and a string; the default Message of an exception of each kind; and the NullReferenceException of a null
// receiver. IL2NATIVE_NO_TYPE_NAME_IDIOM=1 goes through the RuntimeType, with the same output.
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

public class Outer { public class Inner { } }
public class Pair<A, B> { }
public enum Tint { Red }
public class MyError : Exception { }
public class Wrap<T> : Exception { }

static class Program
{
    [MethodImpl(MethodImplOptions.NoInlining)] static string Name(object o) => o.GetType().ToString();

    static void Main(string[] args)
    {
        object?[] things = [new Outer(), new Outer.Inner(), new Pair<int, string>(), new List<Outer>(), new int[2], new string[1, 1], Tint.Red,
            (int?)3, new Func<int>(() => args.Length), "text", 1.5, new Dictionary<string, List<int>>()];
        foreach (var t in things) Console.WriteLine(Name(t!));
        Console.WriteLine(new MyError().Message);
        Console.WriteLine(new Wrap<Tint>().Message);
        Console.WriteLine(new Exception().Message);
        object? none = args.Length > 5 ? "x" : null;
        try { Console.WriteLine(Name(none!)); }
        catch (NullReferenceException) { Console.WriteLine("null: NullReferenceException"); }
    }
}
