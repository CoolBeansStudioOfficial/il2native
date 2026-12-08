// Exact receivers (RoundFacts.ThisType, IL2NATIVE_NO_EXACT_THIS=1): an instance method's this is of the one constructed
// subtype of its class, when there is one; and the Type object folds (ProgramFacts.TypeObjectCall,
// IL2NATIVE_NO_TYPE_OBJECTS=1): GetType() of an exact type, and FullName, Name and Namespace of a plain type, are known at
// compile time. What .NET gives must stay: nested and namespace-less types, generic and array types (not folded), a
// null receiver, a class with two constructed subtypes, and a disposed handle's ObjectDisposedException message.
using System;
using System.Collections.Generic;
using Microsoft.Win32.SafeHandles;

abstract class Shape { public virtual string Describe() => GetType().FullName + "/" + GetType().Name + "/" + GetType().Namespace; }
sealed class Square : Shape { public override string Describe() => "square " + base.Describe(); }

abstract class Animal { public string Who() => GetType().Name; }
sealed class Cat : Animal { }
sealed class Dog : Animal { }

class NoNamespace { public class Inner { public string Name() => GetType().FullName + " " + GetType().Name + " " + (GetType().Namespace ?? "null"); } }

namespace Deep.Space
{
    class Holder<T> { public string Name() => GetType().FullName + " | " + GetType().Name + " | " + GetType().Namespace; }
    class Plain { public string Name() => GetType().FullName + " | " + GetType().Name + " | " + GetType().Namespace; }
}

static class Program
{
    static string NameOf(object o) => o?.GetType().FullName ?? "null";

    static void Main()
    {
        Shape s = new Square();
        Console.WriteLine(s.Describe());
        Animal a = new Cat(), b = new Dog();
        Console.WriteLine(a.Who() + " " + b.Who());
        Console.WriteLine(new NoNamespace.Inner().Name());
        Console.WriteLine(new Deep.Space.Holder<int>().Name());
        Console.WriteLine(new Deep.Space.Plain().Name());
        Console.WriteLine(NameOf(null) + " " + NameOf(new int[2]) + " " + NameOf(new List<string>()) + " " + NameOf("text"));
        var h = new SafeFileHandle((IntPtr)1, false);
        h.Dispose();
        try { bool added = false; h.DangerousAddRef(ref added); Console.WriteLine("no throw"); }
        catch (ObjectDisposedException e) { Console.WriteLine(e.Message.Replace("\r\n", "\n") + " | " + e.ObjectName); }
        Console.WriteLine(typeof(Square).FullName + " " + typeof(Deep.Space.Plain).Namespace + " " + typeof(NoNamespace.Inner).FullName);
    }
}
