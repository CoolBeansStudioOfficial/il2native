// IDynamicInterfaceCastable, stage 2: calls through an interface the object does not implement. The object names an implementation
// interface ([DynamicInterfaceCastableImplementation]) and its default method for the slot is called with the object; the answers that
// are not valid fail as .NET fails them (the exception and its message).
using System;
using System.Runtime.InteropServices;

interface IGreeter { int Greet(int v); int Twice(int v); }
interface IUnimplemented { int Missing(); }
interface IOther { int Other(); }

[DynamicInterfaceCastableImplementation]
interface IGreeterImpl : IGreeter
{
    int IGreeter.Greet(int v) => ((Proxy)(object)this).Seed + v;
    // another call on this goes through the object again
    int IGreeter.Twice(int v) => ((IGreeter)this).Greet(v) * 2;
}
[DynamicInterfaceCastableImplementation]
interface IUnimplementedImpl : IUnimplemented { }
interface INotMarked : IOther { int IOther.Other() => 5; }

sealed class Proxy : IDynamicInterfaceCastable
{
    public int Seed;
    public int Mode;
    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented) => true;
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType)
    {
        if (interfaceType.Equals(typeof(IGreeter).TypeHandle)) return typeof(IGreeterImpl).TypeHandle;
        if (interfaceType.Equals(typeof(IUnimplemented).TypeHandle)) return typeof(IUnimplementedImpl).TypeHandle;
        return Mode switch
        {
            0 => default,
            1 => typeof(Proxy).TypeHandle,
            2 => typeof(INotMarked).TypeHandle,
            _ => typeof(IGreeterImpl).TypeHandle,
        };
    }
}

sealed class Real : IGreeter
{
    public int Greet(int v) => v * 3;
    public int Twice(int v) => v * 4;
}

static class Program
{
    static void Show(string what, Func<object?> f)
    {
        try { Console.WriteLine(what + ": " + f()); }
        catch (Exception e) { Console.WriteLine(what + " threw " + e.GetType().Name + " " + e.Message); }
    }

    static void Main()
    {
        var proxy = new Proxy { Seed = 10 };
        var greeter = (IGreeter)(object)proxy;
        Show("greet", () => greeter.Greet(3));
        Show("twice", () => greeter.Twice(4));
        Show("missing", () => ((IUnimplemented)(object)proxy).Missing());
        for (int mode = 0; mode < 4; mode++)
        {
            int m = mode;
            Show("other mode " + m, () => ((IOther)(object)new Proxy { Mode = m }).Other());
        }
        IGreeter real = new Real();
        Show("real", () => real.Greet(2) + real.Twice(2));
        Show("string", () => ((IGreeter)(object)"text").Greet(1));
    }
}
