// IDynamicInterfaceCastable, stage 3: a store into a covariant array asks the object (IsInterfaceImplemented false) when the element
// type is an interface it does not implement; a delegate over an interface method of such an object calls the implementation
// interface's method.
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

interface IGreeter { int Greet(int v); }
interface IOther { }

[DynamicInterfaceCastableImplementation]
interface IGreeterImpl : IGreeter { int IGreeter.Greet(int v) => ((Proxy)(object)this).Seed + v; }

sealed class Proxy : IDynamicInterfaceCastable
{
    public static List<string> Asked = new();
    public int Seed;
    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented)
    {
        Asked.Add(Type.GetTypeFromHandle(interfaceType)!.Name + " " + throwIfNotImplemented);
        return interfaceType.Equals(typeof(IGreeter).TypeHandle);
    }
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType) => interfaceType.Equals(typeof(IGreeter).TypeHandle) ? typeof(IGreeterImpl).TypeHandle : default;
}

static class Program
{
    static void Show(string what, Func<object?> f)
    {
        try { Console.WriteLine(what + ": " + f()); }
        catch (Exception e) { Console.WriteLine(what + " threw " + e.GetType().Name); }
        Console.WriteLine("  asked " + string.Join(",", Proxy.Asked));
        Proxy.Asked.Clear();
    }

    static void Main()
    {
        object proxy = new Proxy { Seed = 10 };
        IGreeter[] greeters = new IGreeter[1];
        object[] slots = greeters;
        Show("store admitted", () => { slots[0] = proxy; return greeters[0].Greet(1); });
        IOther[] others = new IOther[1];
        object[] otherSlots = others;
        Show("store declined", () => { otherSlots[0] = proxy; return 0; });
        Show("store string", () => { otherSlots[0] = "text"; return 0; });
        Show("store null", () => { otherSlots[0] = null; return 0; });
        var greeter = (IGreeter)proxy;
        Func<int, int> greet = greeter.Greet;
        Show("delegate", () => greet(3));
        Show("delegate again", () => greet(4));
    }
}
