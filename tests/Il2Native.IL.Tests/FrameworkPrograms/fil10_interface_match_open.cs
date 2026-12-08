// An interface a generic class declares is matched by name and signature on the class's definition, as CoreCLR lays out
// every instance from it: D<int, string> implements I<int>.Method(int) with Method(U), not with Method(int), which matches
// too once U is int (MetadataVirtualMethodAlgorithm.FindOnOpenDefinition, IL2NATIVE_NO_OPEN_INTERFACE_MATCH; Roslyn's
// CodeGenImplicitImplementationTests.TestImplicitImplementationInBaseGenericType3).
using System;

interface Interface<T>
{
    void Method(T x);
    void Method();
}
class Base<T> : Interface<T>
{
    public virtual void Method() { Console.WriteLine("Base.Method()"); }
    public virtual void Method(T x) { Console.WriteLine("Base.Method(T)"); }
}
class Derived<U, V> : Base<int>, Interface<U>
{
    public override void Method() { Console.WriteLine("Derived`2.Method()"); }
    public override void Method(int x) { Console.WriteLine("Derived`2.Method(int)"); }
    public virtual void Method(U x) { Console.WriteLine("Derived`2.Method(U)"); }
    public virtual void Method(V x) { Console.WriteLine("Derived`2.Method(V)"); }
}
class Derived : Derived<int, string>, Interface<string>
{
    public override void Method() { Console.WriteLine("Derived.Method()"); }
    public override void Method(string x) { Console.WriteLine("Derived.Method(string)"); }
}
class Test
{
    public static void Main()
    {
        Interface<string> i = new Derived<string, int>();
        i.Method("");
        i.Method();
        Interface<int> j = new Derived<string, int>();
        j.Method(1);
        j.Method();
        i = new Derived();
        i.Method("");
        i.Method();
        j = new Derived();
        j.Method(1);
        j.Method();
        Interface<int> k = new Derived<int, string>();
        k.Method(2);
    }
}
