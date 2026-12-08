// IDynamicInterfaceCastable, stage 1: the casts. `is` and `as` ask IsInterfaceImplemented(interface, false); a cast that would fail
// asks it with true (an exception the object throws goes out as it is; false is the InvalidCastException); an interface the object
// implements statically is not asked. (The calls through the interface are the next stage.)
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

interface IGreeter { int Greet(int v); }
interface IMarker { }
interface IOther { }

sealed class Proxy : IDynamicInterfaceCastable, IMarker
{
    public static List<string> Asked = new();
    public int Mode;
    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented)
    {
        var t = Type.GetTypeFromHandle(interfaceType)!;
        Asked.Add(t.Name + " " + throwIfNotImplemented);
        if (t == typeof(IGreeter)) return true;
        if (throwIfNotImplemented && Mode == 1) throw new NotSupportedException("declined by the proxy");
        return false;
    }
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType) => default;
}

struct ValueProxy : IDynamicInterfaceCastable
{
    public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented) => interfaceType.Equals(typeof(IGreeter).TypeHandle);
    public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType) => default;
}

static class Program
{
    static void Show(string what, Func<object?> f)
    {
        try { Console.WriteLine(what + ": " + f()); }
        catch (Exception e) { Console.WriteLine(what + " threw " + e.GetType().Name + " " + e.Message); }
        Console.WriteLine("  asked " + string.Join(",", Proxy.Asked));
        Proxy.Asked.Clear();
    }

    static void Main()
    {
        object proxy = new Proxy();
        Show("is IGreeter", () => proxy is IGreeter);
        Show("is IMarker (static)", () => proxy is IMarker);
        Show("is IOther", () => proxy is IOther);
        Show("as IOther", () => proxy as IOther is null);
        Show("as IGreeter", () => (proxy as IGreeter) != null);
        Show("cast IGreeter", () => (IGreeter)proxy != null);
        Show("cast IOther", () => (IOther)proxy);
        object declining = new Proxy { Mode = 1 };
        Show("declining is IOther", () => declining is IOther);
        Show("declining cast IOther", () => (IOther)declining);
        object boxed = new ValueProxy();
        Show("boxed is IGreeter", () => boxed is IGreeter);
        Show("boxed is IOther", () => boxed is IOther);
        Show("boxed cast IOther", () => (IOther)boxed);
        object text = "text";
        Show("string is IGreeter", () => text is IGreeter);
        Show("null is IGreeter", () => ((object?)null) is IGreeter);
    }
}
