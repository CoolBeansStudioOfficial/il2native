// Type.GetType of names that construct a type, each name a constant at its call (what the compiler resolves, as ILLink does):
// generic arguments in brackets (each in its own brackets, assembly-qualified or not), generic arguments that are generic
// themselves, the program's own nested generic, arrays of instances, instances the program never makes otherwise (.NET makes
// them from the name), a top-level assembly-qualified name whose argument is the program's. Names that name no type are
// null; a wrong number of arguments is MakeGenericType's ArgumentException.
using System;
using System.Collections.Generic;

class Program
{
    public class Box<T> { public T Value; }

    static void Show(Func<Type> get)
    {
        Type t;
        try { t = get(); }
        catch (Exception e) { Console.WriteLine(e.GetType().Name + ": " + e.Message); return; }
        if (t == null) { Console.WriteLine("null"); return; }
        Console.Write(t.Name + " generic=" + t.IsConstructedGenericType + " array=" + t.IsArray);
        if (t.IsConstructedGenericType) foreach (var a in t.GetGenericArguments()) Console.Write(" [" + a.Name + "]");
        Console.WriteLine();
    }

    static void Main()
    {
        Show(() => Type.GetType("System.Collections.Generic.List`1[[System.Int32]]"));
        Console.WriteLine(Type.GetType("System.Collections.Generic.List`1[[System.Int32]]") == typeof(List<int>));
        Show(() => Type.GetType("System.Collections.Generic.List`1[System.Int32]"));
        Show(() => Type.GetType("System.Collections.Generic.List`1[[System.Int32, System.Private.CoreLib]]"));
        Show(() => Type.GetType("System.Collections.Generic.List`1[[System.Int32, System.Private.CoreLib, Version=11.0.0.0, Culture=neutral, PublicKeyToken=7cec85d7bea7798e]]"));
        Show(() => Type.GetType("System.Collections.Generic.Dictionary`2[[System.String],[System.Collections.Generic.List`1[[System.Int32]]]]"));
        Show(() => Type.GetType("Program+Box`1[[System.String]]"));
        Console.WriteLine(Type.GetType("Program+Box`1[[System.String]]") == typeof(Box<string>));
        Show(() => Type.GetType("System.Collections.Generic.List`1[[System.Int32]][]"));
        Show(() => Type.GetType("System.Collections.Generic.Queue`1[[System.Int64]]"));
        Show(() => Type.GetType("System.Collections.Generic.Stack`1[[Program+Box`1[[System.Double]]]], System.Collections"));
        Show(() => Type.GetType("System.Collections.Generic.List`1[[No.Such.Type]]"));
        Show(() => Type.GetType("System.Collections.Generic.List`1[[System.Int32],[System.Int32]]"));
        Show(() => Type.GetType("System.Collections.Generic.List`1[[System.Int32"));
        Show(() => Type.GetType("System.String"));
        Show(() => Type.GetType("Program+Box`1"));
    }
}
