// Type.GetType of constant names whose result is only printed or compared (the compiler names the type whatever the result
// is used for, as ILLink marks it): a generic instance in an assembly the program references nowhere else, named with its
// assembly; a generic definition the program never uses otherwise; the case-insensitive overload over a generic name; a
// name that names no type, with throwOnError (the exception's type: its message names the requesting assembly in .NET);
// a by-ref's name.
using System;

class Program
{
    public class Box<T> { }
    public class Outer<T> { public class In { } }

    static void Main()
    {
        Console.WriteLine(Type.GetType("System.Collections.Generic.Stack`1[[System.Int32]], System.Collections"));
        Console.WriteLine(Type.GetType("Program+Box`1"));
        Console.WriteLine(Type.GetType("Program+Box`1").IsGenericTypeDefinition);
        Console.WriteLine(Type.GetType("Program+Outer`1+In[[System.String]]"));
        Console.WriteLine(Type.GetType("system.collections.generic.list`1[[system.int64]]", false, true));
        try { Type.GetType("System.Collections.Generic.List`1[[No.Such]]", true); Console.WriteLine("no exception"); }
        catch (Exception e) { Console.WriteLine(e.GetType().FullName); }
        Console.WriteLine(Type.GetType("System.Int32&"));
    }
}
